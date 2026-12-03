namespace OCRServer.Security;

/// <summary>
/// Loads API keys once at startup and keeps per-client settings in memory.
///
/// Keys come from the <c>OCR_API_KEY</c> environment variable (client "default": how the provisioner sets a
/// tenant's key) and/or the <c>ApiKeys</c> section (one entry per client, for several callers with their own
/// limits). No key is shipped in appsettings.json: with none configured the server refuses to start (see
/// Program.cs), so a deployment can never run open or on a well-known key.
/// </summary>
public sealed class ApiKeyStore
{
    /// <summary>Environment variable holding the main API key.</summary>
    public const string EnvironmentVariable = "OCR_API_KEY";

    /// <summary>Outside Development, shorter keys are refused: easy to guess.</summary>
    public const int MinKeyLength = 16;

    private readonly Dictionary<string, ApiKeyClient> _byKey;

    /// <summary>Number of usable keys. Zero means the server must not start.</summary>
    public int Count => _byKey.Count;

    public ApiKeyStore(IConfiguration configuration, IHostEnvironment environment, ILogger<ApiKeyStore> logger)
    {
        _byKey = new Dictionary<string, ApiKeyClient>(StringComparer.Ordinal);
        int minLength = environment.IsDevelopment() ? 1 : MinKeyLength;

        var entries = configuration.GetSection("ApiKeys").GetChildren()
            .Select(s => (Name: s.Key, Key: s["Key"], Rpm: s["RequestsPerMinute"], Concurrent: s["MaxConcurrent"], Source: s.Path))
            .ToList();
        var envKey = configuration[EnvironmentVariable];
        if (!string.IsNullOrWhiteSpace(envKey))
            entries.Insert(0, ("default", envKey.Trim(), configuration["OCR_API_KEY_RPM"], configuration["OCR_API_KEY_CONCURRENCY"], EnvironmentVariable));

        foreach (var (name, key, rpmText, concurrentText, source) in entries)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(key))
            {
                logger.LogWarning("API key entry without a key ignored: {Source}", source);
                continue;
            }

            if (key.Length < minLength)
            {
                logger.LogWarning("API key from {Source} ignored: shorter than {Min} characters", source, minLength);
                continue;
            }

            int rpm = TryParseInt(rpmText, fallback: 30);
            int maxConcurrent = TryParseInt(concurrentText, fallback: 2);

            if (rpm <= 0) rpm = 1;
            if (maxConcurrent <= 0) maxConcurrent = 1;

            if (_byKey.ContainsKey(key))
                throw new InvalidOperationException("Duplicate API key configured. Keys must be unique.");

            _byKey[key] = new ApiKeyClient(
                Name: name,
                Key: key,
                RequestsPerMinute: rpm,
                MaxConcurrent: maxConcurrent,
                Concurrency: new SemaphoreSlim(maxConcurrent, maxConcurrent));
        }

        logger.LogInformation("Loaded {Count} API key client(s).", _byKey.Count);
    }

    public bool TryResolve(string presentedKey, out ApiKeyClient client)
        => _byKey.TryGetValue(presentedKey, out client!);

    private static int TryParseInt(string? value, int fallback)
        => int.TryParse(value, out var v) ? v : fallback;
}

public sealed record ApiKeyClient(
    string Name,
    string Key,
    int RequestsPerMinute,
    int MaxConcurrent,
    SemaphoreSlim Concurrency);

public static class HttpContextItemKeys
{
    public const string OcrClient = "ocr.client";
    public const string OcrFileSizeBytes = "ocr.fileSizeBytes";
    public const string OcrPageCount = "ocr.pageCount";
    public const string OcrRejectedReason = "ocr.rejectedReason";
}

