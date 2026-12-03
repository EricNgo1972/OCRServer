namespace OCRServer.Services;

/// <summary>
/// Decides file type from the content, not the name or the client's Content-Type
/// (phones and browsers send .jfif, .heic-renamed files, application/octet-stream, ...).
/// </summary>
public static class FileTypeSniffer
{
    private static readonly byte[] PdfMagic = "%PDF-"u8.ToArray();

    /// <summary>True if "%PDF-" appears in the first 1 KB (the PDF spec allows leading junk).</summary>
    public static bool IsPdf(ReadOnlySpan<byte> head)
    {
        var window = head.Length > 1024 ? head[..1024] : head;
        return window.IndexOf(PdfMagic) >= 0;
    }

    public static async Task<bool> IsPdfAsync(IFormFile file, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        await using var stream = file.OpenReadStream();
        int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return IsPdf(buffer.AsSpan(0, read));
    }
}
