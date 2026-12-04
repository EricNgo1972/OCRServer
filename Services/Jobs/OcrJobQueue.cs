using System.Collections.Concurrent;
using System.Threading.Channels;

namespace OCRServer.Services.Jobs;

/// <summary>Settings from the <c>Jobs</c> configuration section.</summary>
public sealed class OcrJobOptions
{
    /// <summary>Where job files go. Default: a folder under the system temp directory.</summary>
    public string Directory { get; init; } = "";

    /// <summary>Jobs that run at the same time.</summary>
    public int MaxConcurrentJobs { get; init; } = 1;

    /// <summary>Pages of one job processed at once. 0 = one less than the CPU count (one core left for /api/Ocr).</summary>
    public int ParallelPages { get; init; }

    /// <summary>Jobs waiting or running, over all clients. More → 503.</summary>
    public int MaxQueuedJobs { get; init; } = 20;

    /// <summary>Jobs waiting or running for one API key. More → 429.</summary>
    public int MaxActiveJobsPerClient { get; init; } = 5;

    /// <summary>Finished jobs and their results are deleted this long after they finish.</summary>
    public double RetentionHours { get; init; } = 24;

    public int EffectiveParallelPages =>
        Math.Clamp(ParallelPages > 0 ? ParallelPages : Environment.ProcessorCount - 1, 1, Environment.ProcessorCount);
}

public enum EnqueueOutcome { Accepted, ClientLimit, QueueFull }

/// <summary>
/// Holds the jobs (in memory) and the queue the workers take them from.
/// </summary>
public sealed class OcrJobQueue
{
    private readonly ConcurrentDictionary<string, OcrJob> _jobs = new(StringComparer.Ordinal);
    private readonly Channel<OcrJob> _channel = Channel.CreateUnbounded<OcrJob>();
    private readonly object _admission = new();
    private readonly ILogger<OcrJobQueue> _logger;

    public OcrJobOptions Options { get; }
    public string RootDirectory { get; }

    public OcrJobQueue(IConfiguration configuration, ILogger<OcrJobQueue> logger)
    {
        _logger = logger;
        Options = configuration.GetSection("Jobs").Get<OcrJobOptions>() ?? new OcrJobOptions();
        RootDirectory = string.IsNullOrWhiteSpace(Options.Directory)
            ? Path.Combine(Path.GetTempPath(), "ocrserver-jobs")
            : Options.Directory;

        // Jobs are not kept across restarts: anything left on disk is from a previous run.
        if (System.IO.Directory.Exists(RootDirectory))
        {
            foreach (var dir in System.IO.Directory.EnumerateDirectories(RootDirectory))
                OcrServiceHelpers.TryDeleteDirectory(dir);
        }
        System.IO.Directory.CreateDirectory(RootDirectory);
    }

    public ChannelReader<OcrJob> Reader => _channel.Reader;

    public IEnumerable<OcrJob> Jobs => _jobs.Values;

    public static string NewJobId() => Guid.NewGuid().ToString("N");

    public string JobDirectory(string jobId) => Path.Combine(RootDirectory, jobId);

    /// <summary>Adds the job to the queue unless the client or the server is at its limit.</summary>
    public EnqueueOutcome TryEnqueue(OcrJob job)
    {
        lock (_admission)
        {
            var active = _jobs.Values.Where(j => !j.IsFinished).ToList();
            if (active.Count(j => j.ClientName == job.ClientName) >= Math.Max(1, Options.MaxActiveJobsPerClient))
                return EnqueueOutcome.ClientLimit;
            if (active.Count >= Math.Max(1, Options.MaxQueuedJobs))
                return EnqueueOutcome.QueueFull;

            _jobs[job.Id] = job;
            if (!_channel.Writer.TryWrite(job))
            {
                _jobs.TryRemove(job.Id, out _);
                return EnqueueOutcome.QueueFull;
            }
        }

        _logger.LogInformation(
            "Job {JobId} queued: client={Client}, pages={Pages}, output={Output}", job.Id, job.ClientName, job.PageCount, job.Output);
        return EnqueueOutcome.Accepted;
    }

    /// <summary>Finds a job of this client. Another client's job is reported as not found.</summary>
    public bool TryGet(string jobId, string clientName, out OcrJob job)
    {
        if (_jobs.TryGetValue(jobId, out job!) && job.ClientName == clientName)
            return true;
        job = null!;
        return false;
    }

    /// <summary>Position in the queue (1 = next to start), or null when not waiting.</summary>
    public int? QueuePosition(OcrJob job)
    {
        if (job.Status != OcrJobStatus.Queued)
            return null;
        return _jobs.Values.Count(j => j.Status == OcrJobStatus.Queued && j.CreatedAt < job.CreatedAt) + 1;
    }

    /// <summary>Stops the job if it is still going and deletes it with its files.</summary>
    public void Remove(OcrJob job)
    {
        job.Cancel();
        _jobs.TryRemove(job.Id, out _);
        // If a worker is still writing here, it deletes the folder again once it has stopped (see IsRemoved).
        OcrServiceHelpers.TryDeleteDirectory(job.Directory);
    }

    /// <summary>True once the job has been deleted (DELETE or expiry).</summary>
    public bool IsRemoved(OcrJob job) => !_jobs.ContainsKey(job.Id);

    /// <summary>Deletes finished jobs older than the retention period.</summary>
    public int RemoveExpired()
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromHours(Math.Max(0.01, Options.RetentionHours));
        int removed = 0;
        foreach (var job in _jobs.Values)
        {
            if (job.IsFinished && job.CompletedAt < cutoff && _jobs.TryRemove(job.Id, out _))
            {
                OcrServiceHelpers.TryDeleteDirectory(job.Directory);
                job.Cancellation.Dispose();
                removed++;
            }
        }
        return removed;
    }
}
