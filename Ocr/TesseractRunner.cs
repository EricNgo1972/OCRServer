using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace OCRServer.Ocr;

/// <summary>A recognised word with its bounding box (pixels) and confidence (0-100).</summary>
public readonly record struct OcrWord(
    string Text, float Confidence, int Left, int Top, int Width, int Height,
    int Block, int Paragraph, int Line);

/// <summary>Result of OCR on one image.</summary>
public sealed record OcrImageResult(string Text, float Confidence, IReadOnlyList<OcrWord> Words);

/// <summary>
/// Runs the Tesseract CLI (LSTM engine). Stateless; safe to call concurrently.
/// </summary>
public class TesseractRunner
{
    public const string DefaultTessdataPath = "/usr/share/tesseract-ocr/5/tessdata";

    private readonly string _tessdataPath;
    private readonly TimeSpan _timeout;
    private readonly ILogger<TesseractRunner> _logger;

    public TesseractRunner(IConfiguration configuration, ILogger<TesseractRunner> logger)
    {
        _logger = logger;
        _tessdataPath = ResolveTessdataPath(configuration["Ocr:TesseractDataPath"]);
        _timeout = TimeSpan.FromSeconds(Math.Max(5, configuration.GetValue("Ocr:PageTimeoutSeconds", 120)));

        if (!Directory.Exists(_tessdataPath))
        {
            _logger.LogWarning(
                "Tesseract data path not found: {Path}. OCR will fail until tessdata is installed and Ocr:TesseractDataPath is set.",
                _tessdataPath);
        }
    }

    private string ResolveTessdataPath(string? configuredPath)
    {
        // Prefer bundled tessdata (copied next to the app) so language packs don't need to be installed.
        var bundledPath = Path.Combine(AppContext.BaseDirectory, "tessdata");
        if (Directory.Exists(bundledPath) && Directory.EnumerateFiles(bundledPath, "*.traineddata").Any())
        {
            _logger.LogInformation("Using bundled Tesseract data path: {Path}", bundledPath);
            return bundledPath;
        }

        return string.IsNullOrWhiteSpace(configuredPath) ? DefaultTessdataPath : configuredPath;
    }

    // Outputs are requested with -c tessedit_create_* rather than config names ("txt", "tsv", "pdf"),
    // because config files live in tessdata/configs, which the bundled tessdata folder doesn't have.

    /// <summary>
    /// OCR an image file. Produces Tesseract's plain text plus per-word confidence and boxes (TSV) in one pass.
    /// </summary>
    public async Task<OcrImageResult> RecognizeAsync(
        string imagePath, string language, int pageSegMode, int dpi, CancellationToken cancellationToken, int threads = 0)
    {
        if (!File.Exists(imagePath))
            throw new FileNotFoundException("Image file not found", imagePath);

        var workDir = Path.Combine(Path.GetTempPath(), "ocrserver-tesseract", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        try
        {
            const string outputBase = "out";
            await RunTesseractAsync(
                imagePath, outputBase, language, dpi,
                extraArgs:
                [
                    "--oem", "1", "--psm", pageSegMode.ToString(CultureInfo.InvariantCulture),
                    "-c", "tessedit_create_txt=1", "-c", "tessedit_create_tsv=1",
                ],
                workDir, threads, cancellationToken);

            var text = await File.ReadAllTextAsync(Path.Combine(workDir, outputBase + ".txt"), cancellationToken);
            var tsv = await File.ReadAllLinesAsync(Path.Combine(workDir, outputBase + ".tsv"), cancellationToken);
            var words = ParseTsv(tsv);

            // Mean word confidence, 0.0-1.0. Blank pages score 0.
            var confidence = words.Count > 0 ? words.Average(w => w.Confidence) / 100f : 0f;
            return new OcrImageResult(text.TrimEnd(), confidence, words);
        }
        finally
        {
            TryDeleteDirectory(workDir);
        }
    }

    /// <summary>
    /// Produces a single-page searchable PDF (image + invisible text layer).
    /// </summary>
    public async Task GenerateSearchablePdfAsync(
        string imagePath, string language, string outputPdfPath, CancellationToken cancellationToken, int threads = 0)
    {
        if (!File.Exists(imagePath))
            throw new FileNotFoundException("Image file not found", imagePath);

        var outputDirectory = Path.GetDirectoryName(outputPdfPath);
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("Output PDF path must include a directory.", nameof(outputPdfPath));
        Directory.CreateDirectory(outputDirectory);

        await RunTesseractAsync(
            imagePath, Path.GetFileNameWithoutExtension(outputPdfPath), language, dpi: 300,
            extraArgs: ["--oem", "1", "-c", "tessedit_create_pdf=1"],
            outputDirectory, threads, cancellationToken);

        if (!File.Exists(outputPdfPath))
            throw new InvalidOperationException($"Tesseract completed but did not produce expected PDF output: {outputPdfPath}");
    }

    /// <summary>
    /// Parses Tesseract TSV. Columns: level page_num block_num par_num line_num word_num left top width height conf text.
    /// Only word rows (level 5) with a real confidence and non-blank text are kept.
    /// </summary>
    internal static List<OcrWord> ParseTsv(IEnumerable<string> lines)
    {
        var words = new List<OcrWord>();
        foreach (var line in lines.Skip(1))
        {
            var cols = line.Split('\t');
            if (cols.Length < 12 || cols[0] != "5")
                continue;

            var text = cols[11];
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (!float.TryParse(cols[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var conf) || conf < 0)
                continue;

            words.Add(new OcrWord(
                text, conf,
                Left: ParseInt(cols[6]), Top: ParseInt(cols[7]), Width: ParseInt(cols[8]), Height: ParseInt(cols[9]),
                Block: ParseInt(cols[2]), Paragraph: ParseInt(cols[3]), Line: ParseInt(cols[4])));
        }
        return words;

        static int ParseInt(string s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private async Task RunTesseractAsync(
        string imagePath, string outputBase, string language, int dpi,
        string[] extraArgs, string workingDirectory, int threads, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "tesseract",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };

        // Tesseract uses up to 4 OpenMP threads per page. When pages run in parallel, one thread each is
        // faster overall: the threads otherwise fight over the same cores.
        if (threads > 0)
            psi.Environment["OMP_THREAD_LIMIT"] = threads.ToString(CultureInfo.InvariantCulture);

        psi.ArgumentList.Add(imagePath);
        psi.ArgumentList.Add(outputBase);
        psi.ArgumentList.Add("-l");
        psi.ArgumentList.Add(language);
        psi.ArgumentList.Add("--dpi");
        psi.ArgumentList.Add(dpi.ToString(CultureInfo.InvariantCulture));
        if (Directory.Exists(_tessdataPath))
        {
            psi.ArgumentList.Add("--tessdata-dir");
            psi.ArgumentList.Add(_tessdataPath);
        }
        foreach (var arg in extraArgs)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                "tesseract CLI was not found. Install it (Ubuntu/Debian: `sudo apt-get install -y tesseract-ocr`).", ex);
        }

        // Per-page time limit: a pathological page (heavy noise, huge image) must not tie up a worker.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            if (!cancellationToken.IsCancellationRequested)
                throw new TimeoutException($"tesseract did not finish within {_timeout.TotalSeconds:F0}s for one page.");
            throw;
        }

        await stdoutTask;
        var stderr = await stderrTask;

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"tesseract failed with exit code {proc.ExitCode}. Verify `{language}.traineddata` exists under `{_tessdataPath}`. stderr: {Trim(stderr)}");
        }
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static string Trim(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Trim();
        return s.Length > 2000 ? s[..2000] + "…" : s;
    }
}
