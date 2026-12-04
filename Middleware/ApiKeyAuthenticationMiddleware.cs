using OCRServer.Security;

namespace OCRServer.Middleware;

/// <summary>
/// OCR endpoint API key authentication.
/// Missing key -> 401. Invalid key -> 403.
/// Attaches resolved client info to HttpContext.Items.
/// </summary>
public sealed class ApiKeyAuthenticationMiddleware
{
    private const string HeaderName = "X-API-Key";

    private readonly RequestDelegate _next;
    private readonly ApiKeyStore _store;
    private readonly ILogger<ApiKeyAuthenticationMiddleware> _logger;

    public ApiKeyAuthenticationMiddleware(RequestDelegate next, ApiKeyStore store, ILogger<ApiKeyAuthenticationMiddleware> logger)
    {
        _next = next;
        _store = store;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!OcrEndpointMatcher.RequiresApiKey(context))
        {
            await _next(context);
            return;
        }

        if (!context.Request.Headers.TryGetValue(HeaderName, out var keyValues) || string.IsNullOrWhiteSpace(keyValues.FirstOrDefault()))
        {
            context.Items[HttpContextItemKeys.OcrRejectedReason] = "missing_api_key";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = $"Missing {HeaderName} header" });
            return;
        }

        var presentedKey = keyValues.First()!;
        if (!_store.TryResolve(presentedKey, out var client))
        {
            context.Items[HttpContextItemKeys.OcrRejectedReason] = "invalid_api_key";
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Invalid API key" });
            return;
        }

        context.Items[HttpContextItemKeys.OcrClient] = client;
        _logger.LogDebug("OCR auth ok: client={Client}", client.Name);

        await _next(context);
    }
}

internal static class OcrEndpointMatcher
{
    /// <summary>Requests that start OCR work: auth, rate/concurrency limits, validation and audit apply.</summary>
    internal static bool IsOcrRequest(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
            return false;

        return IsJsonOcrRequest(context) || IsSearchablePdfRequest(context) || IsJobSubmitRequest(context);
    }

    /// <summary>Every request that needs an API key: OCR work, plus job status/result/delete.</summary>
    internal static bool RequiresApiKey(HttpContext context)
        => IsOcrRequest(context) || PathOf(context).StartsWith(JobsPath + "/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsJsonOcrRequest(HttpContext context)
        => PathOf(context).Equals("/api/Ocr", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSearchablePdfRequest(HttpContext context)
        => PathOf(context).Equals("/api/Ocr/pdf", StringComparison.OrdinalIgnoreCase);

    internal static bool IsJobSubmitRequest(HttpContext context)
        => HttpMethods.IsPost(context.Request.Method) && PathOf(context).Equals(JobsPath, StringComparison.OrdinalIgnoreCase);

    private const string JobsPath = "/api/Ocr/jobs";

    // Routing ignores a trailing slash; so must the checks, or "/api/Ocr/" would skip them.
    private static string PathOf(HttpContext context) => (context.Request.Path.Value ?? "").TrimEnd('/');
}
