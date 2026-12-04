using OpenCvSharp;
using OCRServer.Models;
using OCRServer.Ocr;
using OCRServer.Processing;

namespace OCRServer.Services;

/// <summary>
/// OCR pipeline:
/// PDF   -> pdftotext per page -> pages with meaningful text use it
///       -> other pages: pdftoppm (300 DPI, a batch at a time) -> page images
/// Image -> decode
/// Each page -> grayscale -> CLAHE -> bilateral -> deskew -> adaptive threshold (per profile)
///           -> Tesseract LSTM -> text + confidence
/// </summary>
public sealed class OcrService : IOcrService
{
    private const int RenderDpi = 300;

    private readonly PdfTextExtractor _pdfTextExtractor;
    private readonly PdftoppmPdfRenderer _pdfRenderer;
    private readonly PdfInfoPageCounter _pageCounter;
    private readonly ImagePreprocessor _preprocessor;
    private readonly TesseractRunner _tesseractRunner;
    private readonly ILogger<OcrService> _logger;
    private readonly int _maxParallelPages;
    private readonly int _pageSegMode;
    private readonly int _maxImageSide;
    private readonly string? _debugImageDir;

    public OcrService(
        PdfTextExtractor pdfTextExtractor,
        PdftoppmPdfRenderer pdfRenderer,
        PdfInfoPageCounter pageCounter,
        ImagePreprocessor preprocessor,
        TesseractRunner tesseractRunner,
        IConfiguration configuration,
        ILogger<OcrService> logger)
    {
        _pdfTextExtractor = pdfTextExtractor;
        _pdfRenderer = pdfRenderer;
        _pageCounter = pageCounter;
        _preprocessor = preprocessor;
        _tesseractRunner = tesseractRunner;
        _logger = logger;
        _maxParallelPages = Math.Clamp(configuration.GetValue("Ocr:MaxParallelPages", 1), 1, Environment.ProcessorCount);
        _pageSegMode = Math.Clamp(configuration.GetValue("Ocr:PageSegMode", 3), 0, 13);
        _maxImageSide = Math.Max(1000, configuration.GetValue("Ocr:MaxImageSide", 4500));
        _debugImageDir = configuration["Ocr:DebugImageDir"];
    }

    public async Task<OcrResponse> ProcessAsync(OcrRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        request.Language = OcrServiceHelpers.PrepareLanguage(request.Language);
        var profile = OcrServiceHelpers.ParseProfile(request.Profile);

        var workDir = OcrServiceHelpers.CreateWorkDirectory("ocrserver-request");
        try
        {
            // The upload goes to disk, not memory: a long scanned PDF can be hundreds of MB.
            var inputPath = Path.Combine(workDir, "input");
            await using (var output = File.Create(inputPath))
                await request.File.CopyToAsync(output, cancellationToken);

            // File type comes from the content: names and Content-Type from phones are unreliable (.jfif, octet-stream).
            var head = new byte[1024];
            int headLength;
            await using (var input = File.OpenRead(inputPath))
                headLength = await input.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);

            if (FileTypeSniffer.IsPdf(head.AsSpan(0, headLength)))
            {
                var response = await ProcessPdfFileAsync(
                    inputPath, request.Language, profile, new PdfRunOptions(_maxParallelPages), cancellationToken);
                response.ProcessingMs = stopwatch.ElapsedMilliseconds;
                return response;
            }

            // Anything OpenCV can decode: JPEG (.jpg/.jpeg/.jfif), PNG, TIFF, WebP, BMP, PGM/PPM.
            // ImDecode applies the EXIF orientation, so phone photos come out upright.
            using var decoded = Cv2.ImDecode(await File.ReadAllBytesAsync(inputPath, cancellationToken), ImreadModes.Color);
            if (decoded.Empty())
                throw new ArgumentException("Could not decode the file. Supported: PDF, JPEG, PNG, TIFF, WebP, BMP.", nameof(request));

            using var image = LimitSize(decoded);
            var result = await OcrPageAsync(image, profile, request.Language, workDir, 1, threads: 0, cancellationToken);
            return BuildResponse([result], request.Language, profile, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            OcrServiceHelpers.TryDeleteDirectory(workDir);
        }
    }

    public async Task<OcrResponse> ProcessPdfFileAsync(
        string pdfPath, string language, ProcessingProfile profile, PdfRunOptions options, CancellationToken cancellationToken = default)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        int parallel = Math.Clamp(options.ParallelPages, 1, Environment.ProcessorCount);

        int pageCount = options.PageCount ?? await _pageCounter.GetPageCountAsync(pdfPath, cancellationToken);
        var pageTexts = await _pdfTextExtractor.ExtractPagesAsync(pdfPath, cancellationToken);
        if (pageCount <= 0)
            pageCount = pageTexts.Length;
        if (pageCount <= 0)
            throw new ArgumentException("The PDF has no pages.");

        var results = new PageOcr?[pageCount];
        int done = 0;

        // Digital pages: use the embedded text and skip OCR. pdftotext -layout output is already laid out.
        for (int i = 0; i < pageCount; i++)
        {
            var text = i < pageTexts.Length ? pageTexts[i] : null;
            if (PdfTextExtractor.IsMeaningful(text))
            {
                results[i] = new PageOcr(
                    new PageResult { Page = i + 1, Text = text!.Trim(), LayoutText = text!, Confidence = 1.0, Source = PageSources.TextLayer },
                    text!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
                done++;
            }
        }
        options.Progress?.Report(done);

        var ocrPages = Enumerable.Range(1, pageCount).Where(p => results[p - 1] == null).ToList();
        _logger.LogInformation(
            "PDF {PageCount} page(s): {TextPages} with a text layer, {OcrPages} to OCR, {Parallel} at a time",
            pageCount, pageCount - ocrPages.Count, ocrPages.Count, parallel);

        if (ocrPages.Count > 0)
        {
            var workDir = OcrServiceHelpers.CreateWorkDirectory("ocrserver-pdf");
            try
            {
                // Pages in parallel: one Tesseract thread each is faster than several pages fighting for cores.
                int threads = parallel > 1 ? 1 : 0;
                await _pdfRenderer.ProcessPagesAsync(
                    pdfPath, ocrPages, RenderDpi, parallel, workDir,
                    processPage: async (page, imagePath, ct) =>
                    {
                        using var image = Cv2.ImRead(imagePath, ImreadModes.Grayscale);
                        if (image.Empty())
                            throw new InvalidOperationException($"Could not read rendered page image {imagePath}");
                        results[page - 1] = await OcrPageAsync(image, profile, language, workDir, page, threads, ct);
                        options.Progress?.Report(Interlocked.Increment(ref done));
                    },
                    pageFailed: (page, ex) =>
                    {
                        _logger.LogWarning(ex, "OCR failed for page {Page}", page);
                        results[page - 1] = new PageOcr(new PageResult { Page = page, Error = ex.Message }, 0);
                        options.Progress?.Report(Interlocked.Increment(ref done));
                    },
                    cancellationToken);
            }
            finally
            {
                OcrServiceHelpers.TryDeleteDirectory(workDir);
            }
        }

        var pages = results.Select((r, i) => r ?? new PageOcr(new PageResult { Page = i + 1, Error = "Page was not processed." }, 0)).ToArray();

        // Every page failed: report it as a failure, not as an empty document.
        if (pages.All(p => p.Page.Error != null))
            throw new InvalidOperationException($"OCR failed on every page. First error: {pages[0].Page.Error}");

        return BuildResponse(pages, language, profile, stopwatch.ElapsedMilliseconds);
    }

    private static OcrResponse BuildResponse(IReadOnlyList<PageOcr> results, string language, ProcessingProfile profile, long elapsedMs)
    {
        // Overall confidence weighted by word count, so blank pages don't drag it down.
        var totalWords = results.Sum(r => r.WordCount);
        var confidence = totalWords > 0
            ? results.Sum(r => r.Page.Confidence * r.WordCount) / totalWords
            : 0.0;

        return new OcrResponse
        {
            Engine = results.Any(r => r.Page.Source == PageSources.Ocr) ? "tesseract-5-lstm" : "pdf-text-layer",
            Language = language,
            Profile = profile.ToString().ToLowerInvariant(),
            Confidence = Math.Round(confidence, 4),
            Pages = results.Select(r => r.Page).ToList(),
            ProcessingMs = elapsedMs
        };
    }

    /// <summary>
    /// Phone cameras produce 12-50 MP images: a letter page at 500-700 DPI. Beyond ~300 DPI Tesseract
    /// gains nothing and runs much slower, so the longest side is capped (Ocr:MaxImageSide).
    /// </summary>
    private Mat LimitSize(Mat image)
    {
        int longest = Math.Max(image.Width, image.Height);
        if (longest <= _maxImageSide)
            return image.Clone();

        double scale = (double)_maxImageSide / longest;
        var resized = new Mat();
        Cv2.Resize(image, resized, new Size(), scale, scale, InterpolationFlags.Area);
        _logger.LogDebug("Image downscaled from {W}x{H} to {NW}x{NH}", image.Width, image.Height, resized.Width, resized.Height);
        return resized;
    }

    private async Task<PageOcr> OcrPageAsync(
        Mat image, ProcessingProfile profile, string language, string workDir, int pageNumber, int threads, CancellationToken ct)
    {
        string preparedPath = Path.Combine(workDir, $"prepared-{pageNumber}.png");
        double angle;
        using (var prepared = _preprocessor.Preprocess(image, profile))
        {
            angle = prepared.DeskewAngle;
            if (!Cv2.ImWrite(preparedPath, prepared.Image))
                throw new InvalidOperationException($"Could not write preprocessed page {pageNumber}.");
        }

        if (!string.IsNullOrWhiteSpace(_debugImageDir))
        {
            // Troubleshooting aid: keep the exact image Tesseract sees.
            Directory.CreateDirectory(_debugImageDir);
            File.Copy(preparedPath, Path.Combine(_debugImageDir, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-p{pageNumber}-{profile.ToString().ToLowerInvariant()}.png"), overwrite: true);
        }

        OcrImageResult ocr;
        try
        {
            ocr = await _tesseractRunner.RecognizeAsync(preparedPath, language, _pageSegMode, RenderDpi, ct, threads);
        }
        finally
        {
            try { File.Delete(preparedPath); } catch { }
        }

        return new PageOcr(
            new PageResult
            {
                Page = pageNumber,
                Text = ocr.Text,
                LayoutText = LayoutTextBuilder.Build(ocr.Words),
                Confidence = Math.Round(ocr.Confidence, 4),
                DeskewAngle = Math.Round(angle, 2),
            },
            ocr.Words.Count);
    }

    private sealed record PageOcr(PageResult Page, int WordCount);
}

internal static class OcrServiceHelpers
{
    /// <summary>Default, validate and normalize a language field. Throws <see cref="ArgumentException"/> when invalid.</summary>
    internal static string PrepareLanguage(string? language)
    {
        language = string.IsNullOrWhiteSpace(language) ? OcrRequest.DefaultLanguage : language;
        ValidateLanguage(language);
        return NormalizeLanguage(language);
    }

    internal static string CreateWorkDirectory(string kind)
    {
        var dir = Path.Combine(Path.GetTempPath(), kind, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static void TryDeleteDirectory(string dir)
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

    internal static string NormalizeLanguage(string language)
    {
        language = System.Text.RegularExpressions.Regex.Replace(language, @"[\s,;|/\\]+", "+");

        static string MapOne(string part)
        {
            var p = part.Trim().ToLowerInvariant();
            return p switch
            {
                "english" or "en" or "en-us" or "en_us" => "eng",
                "french" or "fr" or "fr-fr" or "fr_fr" => "fra",
                "vietnamese" or "vi" or "vi-vn" or "vi_vn" => "vie",
                _ => p
            };
        }

        var parts = language
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(MapOne);

        return string.Join('+', parts);
    }

    internal static ProcessingProfile ParseProfile(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile))
            return ProcessingProfile.Scan;

        return profile.ToLowerInvariant() switch
        {
            "scan" => ProcessingProfile.Scan,
            "photo" => ProcessingProfile.Photo,
            "fast" => ProcessingProfile.Fast,
            _ => ProcessingProfile.Scan
        };
    }

    internal static void ValidateLanguage(string language)
    {
        if (string.IsNullOrWhiteSpace(language))
            throw new ArgumentException("Language is required", nameof(language));

        if (!System.Text.RegularExpressions.Regex.IsMatch(language, @"^[a-z0-9+_-]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new ArgumentException($"Invalid language format: {language}. Expected format: 'eng', 'eng+fra', etc.", nameof(language));
    }
}
