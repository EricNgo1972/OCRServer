using OCRServer.Models;

namespace OCRServer.Services;

/// <summary>
/// OCR service interface
/// </summary>
public interface IOcrService
{
    /// <summary>
    /// Processes OCR request and returns structured response
    /// </summary>
    Task<OcrResponse> ProcessAsync(OcrRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// OCR of a PDF on disk, of any length. Pages with a real text layer use it; the others are OCR'd
    /// a batch at a time. <paramref name="language"/> must already be validated and normalized.
    /// </summary>
    Task<OcrResponse> ProcessPdfFileAsync(
        string pdfPath, string language, ProcessingProfile profile, PdfRunOptions options, CancellationToken cancellationToken = default);
}

/// <summary>Options for processing a whole PDF.</summary>
/// <param name="ParallelPages">Pages processed at once.</param>
/// <param name="PageCount">Page count when already known (skips a pdfinfo call).</param>
/// <param name="Progress">Receives the number of pages finished so far.</param>
public sealed record PdfRunOptions(int ParallelPages, int? PageCount = null, IProgress<int>? Progress = null);

/// <summary>
/// Reports progress on the calling thread, at once. (<see cref="Progress{T}"/> posts to the thread pool,
/// so its reports can arrive out of order.)
/// </summary>
public sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
