using OpenCvSharp;
using OCRServer.Models;

namespace OCRServer.Processing;

public sealed record PreprocessResult(Mat Image, double DeskewAngle) : IDisposable
{
    public void Dispose() => Image.Dispose();
}

/// <summary>
/// Image preprocessing pipeline for OCR. Deterministic:
/// Grayscale → [page crop] → CLAHE → Noise Reduction → Deskew → Adaptive Threshold → Speckle removal
/// Steps are switched on/off and tuned per profile (see <see cref="ProfileSettings"/>).
/// </summary>
public class ImagePreprocessor
{
    private readonly DeskewHelper _deskewHelper;
    private readonly PageCropper _pageCropper;
    private readonly ILogger<ImagePreprocessor> _logger;

    public ImagePreprocessor(DeskewHelper deskewHelper, PageCropper pageCropper, ILogger<ImagePreprocessor> logger)
    {
        _deskewHelper = deskewHelper;
        _pageCropper = pageCropper;
        _logger = logger;
    }

    public PreprocessResult Preprocess(Mat image, ProcessingProfile profile)
    {
        if (image.Empty())
            throw new ArgumentException("Input image is empty", nameof(image));

        var settings = ProfileSettings.For(profile);

        Mat gray = ToGrayscale(image);

        // Document image first: a page found in a photo is cut out, flattened and resampled to the
        // target DPI; otherwise the whole image is taken as the page and only ever scaled down to it.
        var document = settings.CropPage ? _pageCropper.TryCropPage(gray) : null;
        document ??= _pageCropper.LimitToTargetDpi(gray);
        if (document != null)
        {
            gray.Dispose();
            gray = document;
        }

        using var _ = gray;
        using var contrasted = ApplyClahe(gray, settings.ClaheClipLimit, settings.ClaheTileSize);
        using var denoised = settings.Denoise
            ? ReduceNoise(contrasted, settings.BilateralDiameter, settings.BilateralSigma)
            : contrasted.Clone();
        if (settings.MedianKernel > 1)
            Cv2.MedianBlur(denoised, denoised, settings.MedianKernel | 1);

        double angle = 0;
        Mat straightened;
        if (settings.Deskew)
        {
            angle = _deskewHelper.DetectSkewAngle(denoised);
            straightened = _deskewHelper.Deskew(denoised, angle);
        }
        else
        {
            straightened = denoised.Clone();
        }

        using (straightened)
        {
            var binary = ApplyAdaptiveThreshold(straightened, settings.ThresholdBlockSize, settings.ThresholdC);
            RemoveSpeckles(binary, settings.SpeckleMaxArea);
            _logger.LogDebug("Preprocessed with profile {Profile}: deskew {Angle:F2}°", profile, angle);
            return new PreprocessResult(binary, angle);
        }
    }

    private static Mat ToGrayscale(Mat image)
    {
        if (image.Channels() == 1)
            return image.Clone();

        var gray = new Mat();
        Cv2.CvtColor(image, gray, image.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    private static Mat ApplyClahe(Mat image, double clipLimit, int tileSize)
    {
        using var clahe = Cv2.CreateCLAHE(clipLimit, new Size(tileSize, tileSize));
        var result = new Mat();
        clahe.Apply(image, result);
        return result;
    }

    private static Mat ReduceNoise(Mat image, int diameter, double sigma)
    {
        var result = new Mat();
        Cv2.BilateralFilter(image, result, diameter, sigma, sigma);
        return result;
    }

    /// <summary>
    /// Removes isolated black specks left by thresholding a noisy background. Speckle makes
    /// Tesseract slow and adds junk characters. Only tiny unconnected blobs are removed, so thin
    /// strokes that belong to a letter survive (a morphological open/close would erode them).
    /// </summary>
    private static void RemoveSpeckles(Mat binary, int maxArea)
    {
        using var inverted = new Mat();
        Cv2.BitwiseNot(binary, inverted); // text -> white for connected components
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(inverted, labels, stats, centroids, PixelConnectivity.Connectivity8, MatType.CV_32S);

        // Label 0 is the background. Specks are tiny, so only their bounding boxes are visited.
        for (int i = 1; i < count; i++)
        {
            if (stats.Get<int>(i, (int)ConnectedComponentsTypes.Area) > maxArea)
                continue;

            int left = stats.Get<int>(i, (int)ConnectedComponentsTypes.Left);
            int top = stats.Get<int>(i, (int)ConnectedComponentsTypes.Top);
            int width = stats.Get<int>(i, (int)ConnectedComponentsTypes.Width);
            int height = stats.Get<int>(i, (int)ConnectedComponentsTypes.Height);
            for (int y = top; y < top + height; y++)
                for (int x = left; x < left + width; x++)
                    if (labels.At<int>(y, x) == i)
                        binary.Set<byte>(y, x, 255);
        }
    }

    private static Mat ApplyAdaptiveThreshold(Mat image, int blockSize, double c)
    {
        if (blockSize % 2 == 0) blockSize++;
        var result = new Mat();
        Cv2.AdaptiveThreshold(image, result, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.Binary, blockSize, c);
        return result;
    }
}
