using System.Text.Json;

namespace OCRServer.Services.Jobs;

/// <summary>
/// Runs queued OCR jobs in the background (<c>Jobs:MaxConcurrentJobs</c> at a time) and deletes expired ones.
/// </summary>
public sealed class OcrJobWorker : BackgroundService
{
    private static readonly JsonSerializerOptions ResultJson = new(JsonSerializerDefaults.Web);

    private readonly OcrJobQueue _queue;
    private readonly IOcrService _ocrService;
    private readonly ISearchablePdfService _searchablePdfService;
    private readonly ILogger<OcrJobWorker> _logger;

    public OcrJobWorker(
        OcrJobQueue queue,
        IOcrService ocrService,
        ISearchablePdfService searchablePdfService,
        ILogger<OcrJobWorker> logger)
    {
        _queue = queue;
        _ocrService = ocrService;
        _searchablePdfService = searchablePdfService;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int workers = Math.Max(1, _queue.Options.MaxConcurrentJobs);
        _logger.LogInformation(
            "OCR jobs: {Workers} at a time, {Parallel} page(s) at once per job, files in {Directory}",
            workers, _queue.Options.EffectiveParallelPages, _queue.RootDirectory);

        var tasks = Enumerable.Range(0, workers).Select(_ => RunWorkerAsync(stoppingToken)).ToList();
        tasks.Add(RunCleanupAsync(stoppingToken));
        return Task.WhenAll(tasks);
    }

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                if (!job.TryStart())
                    continue; // cancelled while waiting

                await RunJobAsync(job, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    private async Task RunJobAsync(OcrJob job, CancellationToken stoppingToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogInformation("Job {JobId} started: {Pages} page(s), output={Output}", job.Id, job.PageCount, job.Output);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.Cancellation.Token);
        var options = new PdfRunOptions(
            _queue.Options.EffectiveParallelPages,
            job.PageCount,
            new ImmediateProgress<int>(job.ReportPagesDone));

        try
        {
            IReadOnlyList<int> failedPages;
            if (job.Output == OcrJobOutput.Json)
            {
                var response = await _ocrService.ProcessPdfFileAsync(job.InputPath, job.Language, job.Profile, options, linked.Token);
                await using (var output = File.Create(job.ResultPath))
                    await JsonSerializer.SerializeAsync(output, response, ResultJson, linked.Token);
                failedPages = response.Pages.Where(p => p.Error != null).Select(p => p.Page).ToList();
            }
            else
            {
                var result = await _searchablePdfService.CreateFileAsync(job.InputPath, job.ResultPath, job.Language, options, linked.Token);
                failedPages = result.FailedPages;
            }

            // The upload is no longer needed; only the result is kept.
            try { File.Delete(job.InputPath); } catch { }

            job.Succeed(failedPages);
            _logger.LogInformation(
                "Job {JobId} done: {Pages} page(s) in {Seconds:F0}s, {Failed} page(s) failed",
                job.Id, job.PageCount, stopwatch.Elapsed.TotalSeconds, failedPages.Count);
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
            _logger.LogInformation("Job {JobId} canceled after {Pages} page(s)", job.Id, job.PagesDone);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            job.Fail("The server stopped before the job finished. Submit it again.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job {JobId} failed", job.Id);
            job.Fail(ex is ArgumentException or InvalidOperationException or TimeoutException
                ? ex.Message
                : "OCR processing failed. Please check the server logs for details.");
        }
        finally
        {
            if (job.Status != OcrJobStatus.Succeeded)
            {
                try { File.Delete(job.ResultPath); } catch { }
                try { File.Delete(job.InputPath); } catch { }
            }
            if (_queue.IsRemoved(job))
                OcrServiceHelpers.TryDeleteDirectory(job.Directory);
        }
    }

    private async Task RunCleanupAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var removed = _queue.RemoveExpired();
                if (removed > 0)
                    _logger.LogInformation("Deleted {Count} expired OCR job(s)", removed);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }
}
