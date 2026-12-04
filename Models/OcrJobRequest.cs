namespace OCRServer.Models;

/// <summary>
/// Multipart form for <c>POST /api/Ocr/jobs</c>: a long PDF processed in the background.
/// </summary>
public class OcrJobRequest
{
    /// <summary>PDF to read (scanned, digital, or mixed).</summary>
    public required IFormFile File { get; set; }

    /// <summary>Tesseract language code(s), e.g. "eng", "eng+fra", "eng+vie". Default "eng+fra".</summary>
    public string? Language { get; set; }

    /// <summary>Preprocessing profile for JSON output: "scan" (default), "photo" or "fast".</summary>
    public string? Profile { get; set; }

    /// <summary>"json" (default): the same result as POST /api/Ocr. "pdf": a searchable PDF, as POST /api/Ocr/pdf.</summary>
    public string? Output { get; set; }
}
