using OCRServer.Models;
using OCRServer.Ocr;

namespace OCRServer.Services;

/// <summary>
/// Searchable PDF: each scanned page becomes the page image with Tesseract's invisible text layer on top.
/// Pages that already have a text layer are copied unchanged. Long documents are rendered a batch at a time.
/// </summary>
public sealed class LinuxSearchablePdfService : ISearchablePdfService
{
    private const int RenderDpi = 300;

    private readonly PdfTextExtractor _pdfTextExtractor;
    private readonly PdfInfoPageCounter _pageCounter;
    private readonly PdftoppmPdfRenderer _pdfRenderer;
    private readonly PdfMergeService _pdfMergeService;
    private readonly TesseractRunner _tesseractRunner;
    private readonly ILogger<LinuxSearchablePdfService> _logger;
    private readonly int _maxParallelPages;

    public LinuxSearchablePdfService(
        PdfTextExtractor pdfTextExtractor,
        PdfInfoPageCounter pageCounter,
        PdftoppmPdfRenderer pdfRenderer,
        PdfMergeService pdfMergeService,
        TesseractRunner tesseractRunner,
        IConfiguration configuration,
        ILogger<LinuxSearchablePdfService> logger)
    {
        _pdfTextExtractor = pdfTextExtractor;
        _pageCounter = pageCounter;
        _pdfRenderer = pdfRenderer;
        _pdfMergeService = pdfMergeService;
        _tesseractRunner = tesseractRunner;
        _logger = logger;
        _maxParallelPages = Math.Clamp(configuration.GetValue("Ocr:MaxParallelPages", 1), 1, Environment.ProcessorCount);
    }

    public async Task<SearchablePdfResult> CreateAsync(OcrRequest request, CancellationToken cancellationToken = default)
    {
        request.Language = OcrServiceHelpers.PrepareLanguage(request.Language);

        var fileName = request.File.FileName ?? "document.pdf";
        if (!fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The searchable PDF endpoint only accepts PDF files.", nameof(request));

        var workDir = OcrServiceHelpers.CreateWorkDirectory("ocrserver-searchable");
        try
        {
            var inputPath = Path.Combine(workDir, "input.pdf");
            var outputPath = Path.Combine(workDir, "output.pdf");
            await using (var output = File.Create(inputPath))
                await request.File.CopyToAsync(output, cancellationToken);

            var result = await CreateFileAsync(inputPath, outputPath, request.Language, new PdfRunOptions(_maxParallelPages), cancellationToken);

            return new SearchablePdfResult
            {
                PdfBytes = await File.ReadAllBytesAsync(outputPath, cancellationToken),
                FileName = result.WasAlreadySearchable ? fileName : BuildOutputFileName(fileName),
                PageCount = result.PageCount,
                WasAlreadySearchable = result.WasAlreadySearchable,
                Language = request.Language
            };
        }
        finally
        {
            OcrServiceHelpers.TryDeleteDirectory(workDir);
        }
    }

    public async Task<SearchablePdfFileResult> CreateFileAsync(
        string pdfPath, string outputPath, string language, PdfRunOptions options, CancellationToken cancellationToken = default)
    {
        int parallel = Math.Clamp(options.ParallelPages, 1, Environment.ProcessorCount);
        int pageCount = options.PageCount ?? await _pageCounter.GetPageCountAsync(pdfPath, cancellationToken);
        var pageTexts = await _pdfTextExtractor.ExtractPagesAsync(pdfPath, cancellationToken);

        var ocrPages = Enumerable.Range(1, pageCount)
            .Where(p => !PdfTextExtractor.IsMeaningful(p <= pageTexts.Length ? pageTexts[p - 1] : null))
            .ToList();

        if (ocrPages.Count == 0)
        {
            _logger.LogInformation("PDF already has text on all {PageCount} page(s); returned unchanged", pageCount);
            File.Copy(pdfPath, outputPath, overwrite: true);
            options.Progress?.Report(pageCount);
            return new SearchablePdfFileResult(pageCount, 0, []);
        }

        _logger.LogInformation(
            "Searchable PDF: {PageCount} page(s), {OcrPages} to OCR, {Parallel} at a time", pageCount, ocrPages.Count, parallel);

        var workDir = OcrServiceHelpers.CreateWorkDirectory("ocrserver-searchable-pages");
        try
        {
            var pagePdfs = new string?[pageCount];
            var failed = new System.Collections.Concurrent.ConcurrentBag<int>();
            int done = pageCount - ocrPages.Count;
            options.Progress?.Report(done);

            int threads = parallel > 1 ? 1 : 0;
            await _pdfRenderer.ProcessPagesAsync(
                pdfPath, ocrPages, RenderDpi, parallel, workDir,
                processPage: async (page, imagePath, ct) =>
                {
                    var pagePdf = Path.Combine(workDir, $"ocr-{page:D5}.pdf");
                    await _tesseractRunner.GenerateSearchablePdfAsync(imagePath, language, pagePdf, ct, threads);
                    pagePdfs[page - 1] = pagePdf;
                    options.Progress?.Report(Interlocked.Increment(ref done));
                },
                pageFailed: (page, ex) =>
                {
                    // Keep the document whole: the page goes in unchanged, just not searchable.
                    _logger.LogWarning(ex, "OCR failed for page {Page}; original page kept without a text layer", page);
                    failed.Add(page);
                    options.Progress?.Report(Interlocked.Increment(ref done));
                },
                cancellationToken);

            if (failed.Count == ocrPages.Count && ocrPages.Count == pageCount)
                throw new InvalidOperationException("OCR failed on every page.");

            // Pages with a text layer and pages OCR could not read are copied from the original.
            for (int page = 1; page <= pageCount; page++)
            {
                if (pagePdfs[page - 1] != null)
                    continue;
                cancellationToken.ThrowIfCancellationRequested();
                var original = Path.Combine(workDir, $"orig-{page:D5}.pdf");
                await _pdfMergeService.ExtractPageAsync(pdfPath, page, original, cancellationToken);
                pagePdfs[page - 1] = original;
            }

            await _pdfMergeService.MergeToFileAsync(pagePdfs!, outputPath, cancellationToken);
            return new SearchablePdfFileResult(pageCount, ocrPages.Count, failed.Order().ToList());
        }
        finally
        {
            OcrServiceHelpers.TryDeleteDirectory(workDir);
        }
    }

    private static string BuildOutputFileName(string fileName)
    {
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        return $"{baseName}-searchable.pdf";
    }
}
