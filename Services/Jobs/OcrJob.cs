using OCRServer.Models;

namespace OCRServer.Services.Jobs;

public enum OcrJobStatus { Queued, Running, Succeeded, Failed, Canceled }

public enum OcrJobOutput { Json, Pdf }

/// <summary>
/// One long-running OCR job. Its files live in <see cref="Directory"/>: the uploaded PDF while it runs,
/// the result afterwards. Kept in memory only: jobs do not survive a restart.
/// </summary>
public sealed class OcrJob
{
    private readonly object _lock = new();
    private int _pagesDone;

    public required string Id { get; init; }
    public required string ClientName { get; init; }
    public required OcrJobOutput Output { get; init; }
    public required string Language { get; init; }
    public required ProcessingProfile Profile { get; init; }
    public required string FileName { get; init; }
    public required int PageCount { get; init; }
    public required string Directory { get; init; }
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

    public string InputPath => Path.Combine(Directory, "input.pdf");
    public string ResultPath => Path.Combine(Directory, Output == OcrJobOutput.Json ? "result.json" : "result.pdf");

    /// <summary>Cancelled by DELETE, or when the job is removed.</summary>
    public CancellationTokenSource Cancellation { get; } = new();

    public OcrJobStatus Status { get; private set; } = OcrJobStatus.Queued;
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Pages whose OCR failed (JSON: listed with an error; PDF: copied without a text layer).</summary>
    public IReadOnlyList<int> FailedPages { get; private set; } = [];

    public int PagesDone => Volatile.Read(ref _pagesDone);

    public bool IsFinished => Status is OcrJobStatus.Succeeded or OcrJobStatus.Failed or OcrJobStatus.Canceled;

    public void ReportPagesDone(int pages)
    {
        // Reports can arrive from several workers; keep the highest.
        int current;
        do
        {
            current = Volatile.Read(ref _pagesDone);
            if (pages <= current) return;
        } while (Interlocked.CompareExchange(ref _pagesDone, pages, current) != current);
    }

    /// <summary>Queued → Running. False if the job was cancelled while queued.</summary>
    public bool TryStart()
    {
        lock (_lock)
        {
            if (Status != OcrJobStatus.Queued) return false;
            Status = OcrJobStatus.Running;
            StartedAt = DateTimeOffset.UtcNow;
            return true;
        }
    }

    public void Succeed(IReadOnlyList<int> failedPages)
    {
        lock (_lock)
        {
            if (IsFinished) return;
            FailedPages = failedPages;
            ReportPagesDone(PageCount);
            Finish(OcrJobStatus.Succeeded, null);
        }
    }

    public void Fail(string error)
    {
        lock (_lock)
        {
            if (!IsFinished) Finish(OcrJobStatus.Failed, error);
        }
    }

    /// <summary>Marks the job cancelled and stops its work. Returns false if it had already finished.</summary>
    public bool Cancel()
    {
        lock (_lock)
        {
            if (IsFinished) return false;
            Finish(OcrJobStatus.Canceled, "Canceled by the client.");
        }
        try { Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    private void Finish(OcrJobStatus status, string? error)
    {
        Status = status;
        Error = error;
        CompletedAt = DateTimeOffset.UtcNow;
    }
}
