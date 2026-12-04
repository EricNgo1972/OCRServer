using OCRServer.Security;
using OCRServer.Services;

namespace OCRServer.Middleware;

/// <summary>
/// Validates OCR requests before any expensive processing:
/// - max upload size (bytes)
/// - max PDF pages
/// Returns 413 on violations.
/// </summary>
public sealed class OcrRequestValidationMiddleware
{
    private readonly RequestDelegate _next;
    private readonly PdfInfoPageCounter _pageCounter;
    private readonly ILogger<OcrRequestValidationMiddleware> _logger;
    private readonly long _maxUploadBytes;
    private readonly int _maxPdfPages;
    private readonly long _maxJobUploadBytes;
    private readonly int _maxJobPages;

    public OcrRequestValidationMiddleware(
        RequestDelegate next,
        PdfInfoPageCounter pageCounter,
        IConfiguration configuration,
        ILogger<OcrRequestValidationMiddleware> logger)
    {
        _next = next;
        _pageCounter = pageCounter;
        _logger = logger;

        _maxUploadBytes = TryParseLong(configuration["OcrLimits:MaxUploadBytes"], fallback: 20L * 1024 * 1024);
        _maxPdfPages = (int)TryParseLong(configuration["OcrLimits:MaxPdfPages"], fallback: 30);
        if (_maxUploadBytes <= 0) _maxUploadBytes = 1;
        if (_maxPdfPages <= 0) _maxPdfPages = 1;

        // Background jobs (POST /api/Ocr/jobs) have their own, larger limits.
        _maxJobUploadBytes = Math.Max(_maxUploadBytes, OcrLimits.MaxJobUploadBytes(configuration));
        _maxJobPages = Math.Max(_maxPdfPages, (int)TryParseLong(configuration["OcrLimits:MaxJobPages"], fallback: 2000));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!OcrEndpointMatcher.IsOcrRequest(context))
        {
            await _next(context);
            return;
        }

        bool isJob = OcrEndpointMatcher.IsJobSubmitRequest(context);
        long maxUploadBytes = isJob ? _maxJobUploadBytes : _maxUploadBytes;
        int maxPdfPages = isJob ? _maxJobPages : _maxPdfPages;
        string jobHint = isJob ? "" : " Send long documents to POST /api/Ocr/jobs.";

        // Best-effort early reject based on Content-Length (multipart adds a little, hence the 64 KB margin).
        if (context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > maxUploadBytes + 65536)
        {
            context.Items[HttpContextItemKeys.OcrRejectedReason] = "max_upload_bytes";
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await context.Response.WriteAsJsonAsync(new { error = $"Payload too large. Max allowed is {maxUploadBytes} bytes.{jobHint}" });
            return;
        }

        IFormCollection form;
        try
        {
            form = await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse multipart form for OCR request.");
            context.Items[HttpContextItemKeys.OcrRejectedReason] = "invalid_form";
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "Invalid multipart form data." });
            return;
        }

        var file = form.Files.GetFile("file");
        if (file == null || file.Length == 0)
        {
            context.Items[HttpContextItemKeys.OcrRejectedReason] = "missing_file";
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "File is required and must not be empty." });
            return;
        }

        context.Items[HttpContextItemKeys.OcrFileSizeBytes] = file.Length;

        if (file.Length > maxUploadBytes)
        {
            context.Items[HttpContextItemKeys.OcrRejectedReason] = "max_upload_bytes";
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await context.Response.WriteAsJsonAsync(new { error = $"File too large. Max allowed is {maxUploadBytes} bytes.{jobHint}" });
            return;
        }

        var fileName = file.FileName?.ToLowerInvariant() ?? "";
        var contentType = file.ContentType?.ToLowerInvariant() ?? "";
        var isPdf = contentType.Contains("pdf") || fileName.EndsWith(".pdf") ||
                    await FileTypeSniffer.IsPdfAsync(file, context.RequestAborted);

        if (OcrEndpointMatcher.IsSearchablePdfRequest(context) && !isPdf)
        {
            context.Items[HttpContextItemKeys.OcrRejectedReason] = "searchable_pdf_requires_pdf";
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "The searchable PDF endpoint only accepts PDF files." });
            return;
        }

        if (isJob && !isPdf)
        {
            context.Items[HttpContextItemKeys.OcrRejectedReason] = "job_requires_pdf";
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "Jobs accept PDF files only. Send images to POST /api/Ocr." });
            return;
        }

        int pages = 1;
        if (isPdf)
        {
            // Count pages before OCR work starts.
            pages = await _pageCounter.GetPageCountAsync(file, context.RequestAborted);
        }

        context.Items[HttpContextItemKeys.OcrPageCount] = pages;

        if (isPdf && pages > maxPdfPages)
        {
            context.Items[HttpContextItemKeys.OcrRejectedReason] = "max_pdf_pages";
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            await context.Response.WriteAsJsonAsync(new { error = $"PDF has too many pages ({pages}). Max allowed is {maxPdfPages}.{jobHint}" });
            return;
        }

        await _next(context);
    }

    private static long TryParseLong(string? value, long fallback)
        => long.TryParse(value, out var v) ? v : fallback;
}

/// <summary>Upload limits shared by the validation middleware and the Kestrel/form setup in Program.cs.</summary>
public static class OcrLimits
{
    public const long DefaultMaxUploadBytes = 20L * 1024 * 1024;
    public const long DefaultMaxJobUploadBytes = 500L * 1024 * 1024;

    public static long MaxUploadBytes(IConfiguration configuration)
        => long.TryParse(configuration["OcrLimits:MaxUploadBytes"], out var v) && v > 0 ? v : DefaultMaxUploadBytes;

    public static long MaxJobUploadBytes(IConfiguration configuration)
        => long.TryParse(configuration["OcrLimits:MaxJobUploadBytes"], out var v) && v > 0 ? v : DefaultMaxJobUploadBytes;

    /// <summary>Largest request body the server accepts at all: the biggest upload plus room for the multipart wrapping.</summary>
    public static long MaxRequestBodyBytes(IConfiguration configuration)
        => Math.Max(MaxUploadBytes(configuration), MaxJobUploadBytes(configuration)) + 1024 * 1024;
}

