using UglyToad.PdfPig;

namespace OCRServer.Services;

/// <summary>
/// Counts the pages of a PDF with Poppler's <c>pdfinfo</c>, falling back to PdfPig.
/// </summary>
public sealed class PdfInfoPageCounter
{
    private readonly ILogger<PdfInfoPageCounter> _logger;

    public PdfInfoPageCounter(ILogger<PdfInfoPageCounter> logger)
    {
        _logger = logger;
    }

    public async Task<int> GetPageCountAsync(IFormFile pdfFile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pdfFile);

        var tempRoot = Path.Combine(Path.GetTempPath(), "ocrserver-pdfinfo", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var pdfPath = Path.Combine(tempRoot, "input.pdf");

        try
        {
            await using (var input = pdfFile.OpenReadStream())
            await using (var output = File.Create(pdfPath))
            {
                await input.CopyToAsync(output, cancellationToken);
            }

            return await GetPageCountAsync(pdfPath, cancellationToken);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    public async Task<int> GetPageCountAsync(string pdfPath, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExternalProcess.RunAsync("pdfinfo", [pdfPath], ExternalProcess.PopplerHint, cancellationToken);
            if (result.ExitCode == 0)
            {
                var pages = ParsePages(result.StdOut);
                if (pages > 0)
                    return pages;
                _logger.LogWarning("pdfinfo output has no Pages count; falling back to PdfPig. stdout={Stdout}", ExternalProcess.Trim(result.StdOut));
            }
            else
            {
                _logger.LogWarning("pdfinfo failed with exit code {Code}; falling back to PdfPig. stderr={Stderr}", result.ExitCode, ExternalProcess.Trim(result.StdErr));
            }
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "pdfinfo unavailable; falling back to PdfPig.");
        }

        using var document = PdfDocument.Open(pdfPath);
        var count = document.NumberOfPages;
        if (count <= 0)
            throw new InvalidOperationException("Could not determine PDF page count.");
        return count;
    }

    private static int ParsePages(string stdout)
    {
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Pages:", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(trimmed["Pages:".Length..].Trim(), out var pages))
                return pages;
        }
        return 0;
    }
}
