namespace OCRServer.Services;

/// <summary>
/// Renders PDF pages to grayscale images with Poppler's pdftoppm.
/// Long documents are rendered a page at a time, so disk use stays bounded
/// (a 300 DPI letter page is ~8 MB as PGM) however many pages the PDF has.
/// </summary>
public sealed class PdftoppmPdfRenderer
{
    private readonly ILogger<PdftoppmPdfRenderer> _logger;

    public PdftoppmPdfRenderer(ILogger<PdftoppmPdfRenderer> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Renders pages <paramref name="firstPage"/>..<paramref name="lastPage"/> (1-based, inclusive) into
    /// <paramref name="outputDirectory"/>. Returns page number → image path.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, string>> RenderPagesAsync(
        string pdfPath, int dpi, int firstPage, int lastPage, string outputDirectory, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
            throw new NotSupportedException("PdftoppmPdfRenderer is Linux-only.");
        if (firstPage < 1 || lastPage < firstPage)
            throw new ArgumentOutOfRangeException(nameof(firstPage), $"Invalid page range {firstPage}-{lastPage}.");

        Directory.CreateDirectory(outputDirectory);
        var outputPrefix = Path.Combine(outputDirectory, "page");

        // Grayscale PGM: stable, fast to write, and what the preprocessor wants. Files: page-1.pgm, page-012.pgm, ...
        var result = await ExternalProcess.RunAsync(
            "pdftoppm",
            ["-r", dpi.ToString(), "-gray", "-f", firstPage.ToString(), "-l", lastPage.ToString(), pdfPath, outputPrefix],
            ExternalProcess.PopplerHint,
            cancellationToken,
            workingDirectory: outputDirectory);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"pdftoppm failed with exit code {result.ExitCode} (pages {firstPage}-{lastPage}). stderr: {ExternalProcess.Trim(result.StdErr)}");
        }

        var pages = new Dictionary<int, string>();
        foreach (var file in Directory.EnumerateFiles(outputDirectory, "page-*.*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var dash = name.LastIndexOf('-');
            if (dash >= 0 && int.TryParse(name[(dash + 1)..], out var page))
                pages[page] = file;
        }

        if (pages.Count == 0)
            throw new InvalidOperationException($"pdftoppm produced no page images for pages {firstPage}-{lastPage}.");

        _logger.LogDebug("pdftoppm rendered pages {First}-{Last} at {Dpi} DPI", firstPage, lastPage, dpi);
        return pages;
    }

    /// <summary>
    /// Renders and processes <paramref name="pages"/>, up to <paramref name="parallelPages"/> at once: each worker
    /// renders one page (pdftoppm is single-threaded, ~1 s a page at 300 DPI), hands the image to
    /// <paramref name="processPage"/> and deletes it. Only the pages in progress are on disk, whatever the length.
    /// A page that fails (render or processing) is reported to <paramref name="pageFailed"/> and the rest go on.
    /// </summary>
    public Task ProcessPagesAsync(
        string pdfPath,
        IReadOnlyList<int> pages,
        int dpi,
        int parallelPages,
        string workDirectory,
        Func<int, string, CancellationToken, ValueTask> processPage,
        Action<int, Exception> pageFailed,
        CancellationToken cancellationToken)
    {
        return Parallel.ForEachAsync(
            pages,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, parallelPages) },
            async (page, ct) =>
            {
                var pageDir = Path.Combine(workDirectory, $"render-{page:D5}");
                try
                {
                    var images = await RenderPagesAsync(pdfPath, dpi, page, page, pageDir, ct);
                    if (!images.TryGetValue(page, out var imagePath))
                        throw new InvalidOperationException($"pdftoppm produced no image for page {page}.");
                    await processPage(page, imagePath, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    pageFailed(page, ex);
                }
                finally
                {
                    TryDeleteDirectory(pageDir);
                }
            });
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // best effort
        }
    }
}
