using OpenCvSharp;

namespace OCRServer.Processing;

/// <summary>
/// Finds the sheet of paper in a photo and returns it cropped, flattened (perspective-corrected) and
/// resampled to the target DPI, so the background (desk, floor, hands) is not read as text and Tesseract
/// gets text at the size it reads best. Returns null when no clear page is found, for example when the
/// page already fills the frame (a scan or a tight crop).
///
/// Two detectors are tried: the large bright region (paper on a darker surface), then Canny edge
/// detection (paper on a light surface, where brightness alone can't separate them).
/// </summary>
public class PageCropper
{
    private const int WorkingSide = 1000;

    /// <summary>The page must cover at least this share of the photo to be trusted.</summary>
    private const double MinPageArea = 0.20;

    /// <summary>Above this share the page already fills the frame: nothing to crop.</summary>
    private const double MaxPageArea = 0.95;

    /// <summary>The region must fill at least this share of its four-corner outline (shadows bite into it).</summary>
    private const double MinRectangularity = 0.80;

    /// <summary>
    /// Accepted page shapes (long side / short side): Letter 1.29, A4 1.41, Legal 1.65. Rejects boxes
    /// printed on the page (tables, panels), which are much wider than tall, and long receipts.
    /// </summary>
    private const double MinPageRatio = 1.15, MaxPageRatio = 1.8;

    /// <summary>Within this share of the image size from an edge counts as touching the frame.</summary>
    private const double EdgeMargin = 0.01;

    private readonly ILogger<PageCropper> _logger;
    private readonly int _targetDpi;
    private readonly double _pageWidthInches;

    public PageCropper(IConfiguration configuration, ILogger<PageCropper> logger)
    {
        _logger = logger;
        _targetDpi = Math.Clamp(configuration.GetValue("Ocr:TargetDpi", 300), 150, 600);
        _pageWidthInches = Math.Clamp(configuration.GetValue("Ocr:PageWidthInches", 8.5), 2.0, 17.0);
    }

    /// <summary>
    /// For an image that already is the page (scan saved as JPG/PNG, tightly cropped photo): treats its
    /// short side as the paper width and scales it DOWN to the target DPI. Never enlarges, so a receipt or
    /// a small image (which would look like a low-DPI page) is left as it is. Returns null when no change.
    /// </summary>
    public Mat? LimitToTargetDpi(Mat gray)
    {
        double dpi = Math.Min(gray.Width, gray.Height) / _pageWidthInches;
        if (dpi <= _targetDpi * 1.05)
            return null;

        double scale = _targetDpi / dpi;
        var resized = new Mat();
        Cv2.Resize(gray, resized, new Size(), scale, scale, InterpolationFlags.Area);
        _logger.LogDebug("Full-frame image: {Dpi:F0} DPI -> {Target} DPI ({W}x{H})", dpi, _targetDpi, resized.Width, resized.Height);
        return resized;
    }

    public Mat? TryCropPage(Mat gray)
    {
        double scale = Math.Min(1.0, (double)WorkingSide / Math.Max(gray.Width, gray.Height));
        using var small = new Mat();
        Cv2.Resize(gray, small, new Size(), scale, scale, InterpolationFlags.Area);
        Cv2.GaussianBlur(small, small, new Size(5, 5), 0);

        var quad = FindByEdges(small) ?? FindByBrightness(small);
        if (quad == null)
            return null;

        // Back to full-resolution coordinates.
        var ordered = OrderCorners(quad.Select(p => new Point2f((float)(p.X / scale), (float)(p.Y / scale))).ToArray());

        double width = Math.Max(Distance(ordered[0], ordered[1]), Distance(ordered[3], ordered[2]));
        double height = Math.Max(Distance(ordered[0], ordered[3]), Distance(ordered[1], ordered[2]));
        if (width < 100 || height < 100)
            return null;

        // Resample to the target DPI in the same warp. The page's short side is taken as the paper
        // width (Letter 8.5", A4 8.27"), which gives the photo's effective DPI.
        double dpi = Math.Min(width, height) / _pageWidthInches;
        double resample = Math.Clamp(_targetDpi / dpi, 0.25, 2.0);
        int outWidth = (int)Math.Round(width * resample);
        int outHeight = (int)Math.Round(height * resample);

        var target = new[]
        {
            new Point2f(0, 0), new Point2f(outWidth - 1, 0),
            new Point2f(outWidth - 1, outHeight - 1), new Point2f(0, outHeight - 1),
        };

        using var transform = Cv2.GetPerspectiveTransform(ordered, target);
        var warped = new Mat();
        Cv2.WarpPerspective(gray, warped, transform, new Size(outWidth, outHeight),
            resample < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic, BorderTypes.Replicate);

        _logger.LogDebug("Page cropped: {W}x{H}, {Dpi:F0} DPI -> {Target} DPI ({OW}x{OH})",
            (int)width, (int)height, dpi, _targetDpi, outWidth, outHeight);
        return warped;
    }

    /// <summary>Paper as the large bright region. Closing fills in the printed text and thin shadows.</summary>
    private Point[]? FindByBrightness(Mat small)
    {
        using var mask = new Mat();
        Cv2.Threshold(small, mask, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(15, 15));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel);

        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0)
            return null;

        var quad = ToPageQuad(contours.MaxBy(c => Cv2.ContourArea(c))!, small.Size(), out var reason);
        _logger.LogDebug(quad != null ? "Page found by brightness" : "Brightness: no page ({Reason})", reason);
        return quad;
    }

    /// <summary>Paper outline from Canny edges; the largest valid four-corner outline wins.</summary>
    private Point[]? FindByEdges(Mat small)
    {
        // Low thresholds: a white page on a light desk differs by only ~10-20 grey levels at its edge.
        // Texture and text inside the page also produce edges, but only the outer outline is used.
        using var edges = new Mat();
        Cv2.Canny(small, edges, 15, 45);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(7, 7));
        Cv2.Dilate(edges, edges, kernel); // close gaps in the page outline

        Cv2.FindContours(edges, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        string reason = "no contours";
        foreach (var contour in contours.OrderByDescending(c => Cv2.ContourArea(Cv2.ConvexHull(c))).Take(5))
        {
            var quad = ToPageQuad(Cv2.ConvexHull(contour), small.Size(), out var why);
            if (reason == "no contours") reason = why; // report why the largest candidate was rejected
            if (quad != null)
            {
                _logger.LogDebug("Page found by edge detection");
                return quad;
            }
        }
        _logger.LogDebug("Edges: no page ({Reason})", reason);
        return null;
    }

    /// <summary>
    /// Accepts a region as the page only if it is a clear sheet: a sensible share of the photo, not
    /// running off two or more sides of the frame (that is a page already filling the photo, e.g. with a
    /// lighting gradient), four corners, and filling its four-corner outline.
    /// </summary>
    private static Point[]? ToPageQuad(Point[] region, Size frame, out string reason)
    {
        double area = Cv2.ContourArea(region);
        double share = area / (frame.Width * (double)frame.Height);
        if (share < MinPageArea || share > MaxPageArea)
        {
            reason = $"covers {share:P0} of the image";
            return null;
        }

        var box = Cv2.BoundingRect(region);
        int marginX = (int)(frame.Width * EdgeMargin), marginY = (int)(frame.Height * EdgeMargin);
        int touching = (box.Left <= marginX ? 1 : 0) + (box.Top <= marginY ? 1 : 0)
                     + (box.Right >= frame.Width - marginX ? 1 : 0) + (box.Bottom >= frame.Height - marginY ? 1 : 0);
        if (touching >= 2)
        {
            reason = $"touches {touching} sides of the frame";
            return null;
        }

        var hull = Cv2.ConvexHull(region);
        var approx = Cv2.ApproxPolyDP(hull, 0.02 * Cv2.ArcLength(hull, true), true);
        if (approx.Length != 4)
        {
            reason = $"outline has {approx.Length} corners";
            return null;
        }

        double fill = area / Math.Max(1, Cv2.ContourArea(approx));
        if (fill < MinRectangularity)
        {
            reason = $"fills {fill:P0} of its outline";
            return null;
        }

        var rect = Cv2.MinAreaRect(approx);
        double ratio = Math.Max(rect.Size.Width, rect.Size.Height) / Math.Max(1, Math.Min(rect.Size.Width, rect.Size.Height));
        if (ratio < MinPageRatio || ratio > MaxPageRatio)
        {
            reason = $"shape {ratio:F2}:1 is not a page";
            return null;
        }

        reason = "ok";
        return approx;
    }

    /// <summary>Top-left, top-right, bottom-right, bottom-left.</summary>
    private static Point2f[] OrderCorners(Point2f[] pts)
    {
        var topLeft = pts.MinBy(p => p.X + p.Y);
        var bottomRight = pts.MaxBy(p => p.X + p.Y);
        var topRight = pts.MinBy(p => p.Y - p.X);
        var bottomLeft = pts.MaxBy(p => p.Y - p.X);
        return [topLeft, topRight, bottomRight, bottomLeft];
    }

    private static double Distance(Point2f a, Point2f b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
