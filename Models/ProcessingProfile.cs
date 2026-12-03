namespace OCRServer.Models;

/// <summary>
/// Preprocessing profile types
/// </summary>
public enum ProcessingProfile
{
    /// <summary>
    /// Full preprocessing pipeline (default for scanned documents)
    /// </summary>
    Scan,

    /// <summary>
    /// Stronger contrast and deskew (for photos)
    /// </summary>
    Photo,

    /// <summary>
    /// Minimal preprocessing (fastest)
    /// </summary>
    Fast
}

/// <summary>
/// Tuning values for one profile. Threshold sizes assume roughly 300 DPI input.
/// </summary>
public sealed record ProfileSettings(
    double ClaheClipLimit,
    int ClaheTileSize,
    bool Denoise,
    int BilateralDiameter,
    double BilateralSigma,
    bool Deskew,
    int ThresholdBlockSize,
    double ThresholdC,
    int MedianKernel = 0,
    bool CropPage = false,
    int SpeckleMaxArea = 6)
{
    public static ProfileSettings For(ProcessingProfile profile) => profile switch
    {
        ProcessingProfile.Photo => Photo,
        ProcessingProfile.Fast => Fast,
        _ => Scan,
    };

    public static readonly ProfileSettings Scan = new(
        ClaheClipLimit: 2.0, ClaheTileSize: 8,
        Denoise: true, BilateralDiameter: 9, BilateralSigma: 75,
        Deskew: true,
        ThresholdBlockSize: 31, ThresholdC: 15,
        CropPage: true);

    // Phone photos: stronger contrast, heavier smoothing, wider threshold window.
    public static readonly ProfileSettings Photo = new(
        ClaheClipLimit: 3.0, ClaheTileSize: 8,
        Denoise: true, BilateralDiameter: 11, BilateralSigma: 90,
        Deskew: true,
        ThresholdBlockSize: 41, ThresholdC: 12,
        CropPage: true);

    // Fast: a 3x3 median replaces the bilateral filter (milliseconds instead of ~1 s per page);
    // without any denoising, speckled scans can make Tesseract crawl.
    public static readonly ProfileSettings Fast = new(
        ClaheClipLimit: 2.0, ClaheTileSize: 4,
        Denoise: false, BilateralDiameter: 0, BilateralSigma: 0,
        Deskew: false,
        ThresholdBlockSize: 31, ThresholdC: 15,
        MedianKernel: 3);
}
