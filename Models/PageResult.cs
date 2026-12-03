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
}
