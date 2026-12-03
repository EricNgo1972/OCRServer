using OpenCvSharp;
using OCRServer.Models;
using OCRServer.Ocr;
using OCRServer.Processing;

namespace OCRServer.Services;

/// <summary>
/// OCR pipeline:
/// PDF   -> pdftotext (text layer) -> if meaningful text: return it
///       -> else pdftoppm (300 DPI) -> page images
/// Image -> decode
/// Each page -> grayscale -> CLAHE -> bilateral -> deskew -> adaptive threshold (per profile)
///           -> Tesseract LSTM -> text + confidence
/// </summary>
public sealed class OcrService : IOcrService
{
    private const int RenderDpi = 300;

    private readonly PdfTextExtractor _pdfTextExtractor;
    private readonly PdftoppmPdfRenderer _pdfRenderer;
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
        ImagePreprocessor preprocessor,
        TesseractRunner tesseractRunner,
        IConfiguration configuration,
        ILogger<OcrService> logger)
    {
        _pdfTextExtractor = pdfTextExtractor;
        _pdfRenderer = pdfRenderer;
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

        request.Language = string.IsNullOrWhiteSpace(request.Language)
            ? OcrRequest.DefaultLanguage
            : request.Language;
        OcrServiceHelpers.ValidateLanguage(request.Language);
        request.Language = OcrServiceHelpers.NormalizeLanguage(request.Language);

        var profile = OcrServiceHelpers.ParseProfile(request.Profile);
        var profileName = profile.ToString().ToLowerInvariant();

        byte[] fileBytes;
        using (var stream = new MemoryStream())
        {
            await request.File.CopyToAsync(stream, cancellationToken);
            fileBytes = stream.ToArray();
        }

        PageOcr[] results;

        // File type comes from the content: names and Content-Type from phones are unreliable (.jfif, octet-stream).
        if (FileTypeSniffer.IsPdf(fileBytes))
        {
            // Digital PDFs: use the embedded text and skip OCR entirely.
            var extractedText = await _pdfTextExtractor.TryExtractPdfTextAsync(fileBytes, cancellationToken);
            if (!string.IsNullOrWhiteSpace(extractedText))
            {
                // pdftotext -layout output is already laid out; keep each page's indentation for LayoutText.
                var textPages = extractedText.Split('\f').Select(p => p.Trim('\r', '\n').TrimEnd()).Where(p => p.Trim().Length > 0).ToArray();
                if (textPages.Length == 0)
                    textPages = [extractedText.Trim('\r', '\n').TrimEnd()];

                _logger.LogInformation("PDF text layer used (no OCR): {FileName}, {PageCount} page(s)", request.File.FileName, textPages.Length);

                return new OcrResponse
                {
                    Engine = "pdf-text-layer",
                    Language = request.Language,
                    Profile = profileName,
                    Confidence = 1.0,
                    Pages = textPages.Select((t, i) => new PageResult { Page = i + 1, Text = t.Trim(), LayoutText = t, Confidence = 1.0 }).ToList(),
                    ProcessingMs = stopwatch.ElapsedMilliseconds
                };
            }

            await using var rendered = await _pdfRenderer.RenderToGrayImagesAsync(fileBytes, RenderDpi, cancellationToken);
            var paths = rendered.PageImagePaths.ToArray();
            results = new PageOcr[paths.Length];

            await Parallel.ForEachAsync(
                Enumerable.Range(0, paths.Length),
                new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = _maxParallelPages },
                async (i, ct) =>
                {
                    using var page = Cv2.ImRead(paths[i], ImreadModes.Grayscale);
                    if (page.Empty())
                        throw new InvalidOperationException($"Could not read rendered page image {paths[i]}");
                    results[i] = await OcrPageAsync(page, profile, request.Language, rendered.TempDirectory, i + 1, ct);
                });
        }
        else
        {
            // Anything OpenCV can decode: JPEG (.jpg/.jpeg/.jfif), PNG, TIFF, WebP, BMP, PGM/PPM.
            // ImDecode applies the EXIF orientation, so phone photos come out upright.
            using var decoded = Cv2.ImDecode(fileBytes, ImreadModes.Color);
            if (decoded.Empty())
                throw new ArgumentException("Could not decode the file. Supported: PDF, JPEG, PNG, TIFF, WebP, BMP.", nameof(request));

            using var image = LimitSize(decoded);
            var workDir = Path.Combine(Path.GetTempPath(), "ocrserver-image", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            try
            {
                results = [await OcrPageAsync(image, profile, request.Language, workDir, 1, cancellationToken)];
            }
            finally
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        }

        // Overall confidence weighted by word count, so blank pages don't drag it down.
        var totalWords = results.Sum(r => r.WordCount);
        var confidence = totalWords > 0
            ? results.Sum(r => r.Page.Confidence * r.WordCount) / totalWords
            : 0.0;

        return new OcrResponse
        {
            Engine = "tesseract-5-lstm",
            Language = request.Language,
            Profile = profileName,
            Confidence = Math.Round(confidence, 4),
            Pages = results.Select(r => r.Page).ToList(),
            ProcessingMs = stopwatch.ElapsedMilliseconds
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
        Mat image, ProcessingProfile profile, string language, string workDir, int pageNumber, CancellationToken ct)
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

        var ocr = await _tesseractRunner.RecognizeAsync(preparedPath, language, _pageSegMode, RenderDpi, ct);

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
