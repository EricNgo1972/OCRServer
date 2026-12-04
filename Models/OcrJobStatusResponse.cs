namespace OCRServer.Models;

/// <summary>State of a background OCR job.</summary>
public sealed class OcrJobStatusResponse
{
    public required string JobId { get; init; }

    /// <summary>queued, running, succeeded, failed or canceled.</summary>
    public required string Status { get; init; }

    /// <summary>json or pdf.</summary>
    public required string Output { get; init; }

    public required string FileName { get; init; }
    public required string Language { get; init; }
    public required string Profile { get; init; }
    public required int PageCount { get; init; }

    /// <summary>Pages finished so far.</summary>
    public required int PagesDone { get; init; }

    /// <summary>Position in the queue while waiting (1 = next to start).</summary>
    public int? QueuePosition { get; init; }

    /// <summary>Pages OCR could not read (the job still succeeds).</summary>
    public IReadOnlyList<int> FailedPages { get; init; } = [];

    public string? Error { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>When the job and its result are deleted (after it finishes).</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    public required string StatusUrl { get; init; }

    /// <summary>Set once the job has succeeded.</summary>
    public string? ResultUrl { get; init; }
}
