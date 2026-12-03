using OpenCvSharp;

namespace OCRServer.Processing;

/// <summary>
/// Detects and corrects page skew with the projection-profile method: when text rows are
/// horizontal, the row-by-row ink totals alternate sharply between text and gaps. The angle
/// that maximises that sharpness is the skew. Unlike line-fitting methods, it works for
/// layouts made of short pieces (invoice columns, labels, numbers).
/// </summary>
public class DeskewHelper
{
    /// <summary>Corrections smaller than this are skipped (not worth the resampling blur).</summary>
    public const double MinAngle = 0.3;

    /// <summary>Search range in degrees, either way. Larger tilts are treated as page rotation, not skew.</summary>
    public const double MaxAngle = 15.0;

    /// <summary>Width of the working copy. Smaller is faster; angles don't depend on scale.</summary>
    private const int WorkingWidth = 1000;

    /// <summary>
    /// Best score must beat the average over all candidate angles by this factor, otherwise
    /// there is no clear row structure (blank page, picture, heavy noise) and nothing is corrected.
    /// </summary>
    private const double MinContrast = 1.15;

    /// <summary>
    /// Returns the skew angle in degrees to pass to <see cref="Deskew"/>, or 0 if none/unreliable.
    /// </summary>
    public double DetectSkewAngle(Mat gray)
    {
        if (gray.Empty())
            return 0.0;

        double scale = Math.Min(1.0, (double)WorkingWidth / gray.Width);
        using var small = new Mat();
        Cv2.Resize(gray, small, new Size(), scale, scale, InterpolationFlags.Area);
        Cv2.MedianBlur(small, small, 3);

        // Ink -> white, specks removed so noise doesn't add to the row totals. A local threshold,
        // because one global level turns the dark side of an unevenly lit photo into solid "ink".
        using var binary = new Mat();
        Cv2.AdaptiveThreshold(small, binary, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.BinaryInv, 25, 15);
        using var speck = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2, 2));
        Cv2.MorphologyEx(binary, binary, MorphTypes.Open, speck);

        if (Cv2.CountNonZero(binary) == 0)
            return 0.0;

        // Coarse search in 1° steps, then refine to 0.1° around the best.
        var scores = new List<double>();
        double best = 0, bestScore = double.MinValue;
        for (double a = -MaxAngle; a <= MaxAngle + 1e-9; a += 1.0)
        {
            double score = ProfileScore(binary, a);
            scores.Add(score);
            if (score > bestScore) { bestScore = score; best = a; }
        }

        double coarse = best;
        for (double a = coarse - 1.0; a <= coarse + 1.0 + 1e-9; a += 0.1)
        {
            double score = ProfileScore(binary, a);
            if (score > bestScore) { bestScore = score; best = a; }
        }

        double mean = scores.Average();
        if (mean <= 0 || bestScore / mean < MinContrast)
            return 0.0;

        best = Math.Round(best, 1);
        return Math.Abs(best) < MinAngle ? 0.0 : best;
    }

    /// <summary>
    /// Rotates the binary image and returns the sum of squared differences between adjacent
    /// row totals: high when rows of text and gaps are crisply separated.
    /// </summary>
    private static double ProfileScore(Mat binary, double angle)
    {
        using var rotated = new Mat();
        if (Math.Abs(angle) < 1e-9)
        {
            binary.CopyTo(rotated);
        }
        else
        {
            var center = new Point2f(binary.Width / 2f, binary.Height / 2f);
            using var m = Cv2.GetRotationMatrix2D(center, angle, 1.0);
            Cv2.WarpAffine(binary, rotated, m, binary.Size(), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.Black);
        }

        using var rows = new Mat();
        Cv2.Reduce(rotated, rows, ReduceDimension.Column, ReduceTypes.Sum, MatType.CV_64F);

        int rowCount = rows.Rows;
        double score = 0, previous = rows.At<double>(0, 0);
        for (int y = 1; y < rowCount; y++)
        {
            double current = rows.At<double>(y, 0);
            double d = current - previous;
            score += d * d;
            previous = current;
        }
        return score;
    }

    /// <summary>
    /// Rotates by <paramref name="angle"/> degrees (OpenCV convention), enlarging the canvas
    /// so nothing is cropped and filling the new border with white.
    /// </summary>
    public Mat Deskew(Mat image, double angle)
    {
        if (Math.Abs(angle) < MinAngle || image.Empty())
            return image.Clone();

        var center = new Point2f(image.Width / 2f, image.Height / 2f);
        using var m = Cv2.GetRotationMatrix2D(center, angle, 1.0);

        double radians = angle * Math.PI / 180.0;
        double cos = Math.Abs(Math.Cos(radians)), sin = Math.Abs(Math.Sin(radians));
        int newWidth = (int)Math.Round(image.Height * sin + image.Width * cos);
        int newHeight = (int)Math.Round(image.Height * cos + image.Width * sin);

        m.Set(0, 2, m.Get<double>(0, 2) + newWidth / 2.0 - center.X);
        m.Set(1, 2, m.Get<double>(1, 2) + newHeight / 2.0 - center.Y);

        var rotated = new Mat();
        Cv2.WarpAffine(image, rotated, m, new Size(newWidth, newHeight),
            InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.White);
        return rotated;
    }
}
