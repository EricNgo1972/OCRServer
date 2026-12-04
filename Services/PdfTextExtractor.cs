using System.Text.RegularExpressions;

namespace OCRServer.Services;

/// <summary>
/// Reads the embedded text layer of a PDF, page by page, with Poppler's pdftotext.
/// The decision "use the text layer or OCR" is made per page: a scanned document with a digital
/// cover sheet still gets its scanned pages OCR'd.
/// </summary>
public sealed partial class PdfTextExtractor
{
    private const int MinLengthThreshold = 30;
    private const int MinUniqueWords = 5;

    private readonly ILogger<PdfTextExtractor> _logger;

    public PdfTextExtractor(ILogger<PdfTextExtractor> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Text of each page, in <c>pdftotext -layout</c> form (index 0 = page 1). Pages without text are empty strings.
    /// Never throws for a bad PDF: returns an empty array, and every page is then OCR'd.
    /// </summary>
    public async Task<string[]> ExtractPagesAsync(string pdfPath, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExternalProcess.RunAsync(
                "pdftotext", ["-layout", "-enc", "UTF-8", pdfPath, "-"], ExternalProcess.PopplerHint, cancellationToken);

            if (result.ExitCode != 0)
            {
                _logger.LogDebug("pdftotext exited with {Code}; every page will be OCR'd", result.ExitCode);
                return [];
            }

            // pdftotext ends every page with a form feed, so the last piece is what follows the last page.
            var pages = result.StdOut.Split('\f');
            if (pages.Length > 1)
                pages = pages[..^1];
            return pages.Select(p => p.Trim('\r', '\n').TrimEnd()).ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "pdftotext failed; every page will be OCR'd");
            return [];
        }
    }

    /// <summary>
    /// True when a page's text layer is real text: long enough, enough distinct words, not just page numbers.
    /// </summary>
    public static bool IsMeaningful(string? pageText)
    {
        if (string.IsNullOrWhiteSpace(pageText))
            return false;

        var normalized = Whitespace().Replace(pageText.Trim(), " ");
        if (normalized.Length < MinLengthThreshold)
            return false;

        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var unique = new HashSet<string>(words, StringComparer.OrdinalIgnoreCase);
        if (unique.Count < MinUniqueWords)
            return false;

        // Reject if almost all tokens are digits (e.g. page numbers only).
        var digitOnly = words.Count(w => w.All(char.IsDigit));
        return digitOnly * 10 < words.Length * 9;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
