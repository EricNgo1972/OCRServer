using OCRServer.Models;

namespace OCRServer.Services;

public interface ISearchablePdfService
{
    Task<SearchablePdfResult> CreateAsync(OcrRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a searchable copy of the PDF at <paramref name="pdfPath"/> to <paramref name="outputPath"/>, for a PDF
    /// of any length. <paramref name="language"/> must already be validated and normalized.
    /// </summary>
    Task<SearchablePdfFileResult> CreateFileAsync(
        string pdfPath, string outputPath, string language, PdfRunOptions options, CancellationToken cancellationToken = default);
}

/// <param name="PageCount">Pages in the document.</param>
/// <param name="OcrPages">Pages that were OCR'd (the others already had text and were copied as they are).</param>
/// <param name="FailedPages">Pages OCR could not read; they are copied unchanged, without a text layer.</param>
public sealed record SearchablePdfFileResult(int PageCount, int OcrPages, IReadOnlyList<int> FailedPages)
{
    public bool WasAlreadySearchable => OcrPages == 0;
}
