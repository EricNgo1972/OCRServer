using System.Text.Json.Serialization;

namespace OCRServer.Models;

/// <summary>
/// Represents OCR result for a single page
/// </summary>
public class PageResult
{
    /// <summary>
    /// Page number (1-indexed)
    /// </summary>
    public int Page { get; set; }

    /// <summary>
    /// Extracted text content
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Text laid out like the printed page: rows top to bottom, columns kept aligned with spaces,
    /// blank lines between sections. Best input for an LLM reading invoices or other forms.
    /// </summary>
    public string LayoutText { get; set; } = string.Empty;

    /// <summary>
    /// Mean word confidence for this page (0.0 to 1.0). 1.0 when taken from a PDF text layer.
    /// </summary>
    public double Confidence { get; set; }

    /// <summary>
    /// Skew correction applied before OCR, in degrees (0 when none).
    /// </summary>
    public double DeskewAngle { get; set; }

    /// <summary>
    /// Where the text came from: <c>ocr</c>, or <c>text-layer</c> when the PDF page already had text.
    /// </summary>
    public string Source { get; set; } = PageSources.Ocr;

    /// <summary>
    /// Set when this page could not be read (for example it took longer than the time limit). The other pages
    /// are still returned. Omitted when the page was read.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }
}

public static class PageSources
{
    public const string Ocr = "ocr";
    public const string TextLayer = "text-layer";
}
