using System.ComponentModel;
using System.Diagnostics;

namespace OCRServer.Services;

/// <summary>
/// Merges single-page PDFs into one document with Poppler's <c>pdfunite</c>.
/// </summary>
public sealed class PdfMergeService
{
    public async Task<byte[]> MergeFilesAsync(IReadOnlyList<string> pdfPaths, CancellationToken cancellationToken)
    {
        if (pdfPaths.Count == 0)
            throw new ArgumentException("No PDF pages to merge.", nameof(pdfPaths));

        if (pdfPaths.Count == 1)
            return await File.ReadAllBytesAsync(pdfPaths[0], cancellationToken);

        var outputPath = Path.Combine(Path.GetDirectoryName(pdfPaths[0])!, $"merged-{Guid.NewGuid():N}.pdf");

        var psi = new ProcessStartInfo
        {
            FileName = "pdfunite",
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var path in pdfPaths)
            psi.ArgumentList.Add(path);
        psi.ArgumentList.Add(outputPath);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                "pdfunite was not found. Install Poppler utilities (Ubuntu/Debian: `sudo apt-get install -y poppler-utils`).", ex);
        }

        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        _ = proc.StandardOutput.ReadToEndAsync(cancellationToken);

        try
        {
            await proc.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        var stderr = await stderrTask;
        if (proc.ExitCode != 0 || !File.Exists(outputPath))
            throw new InvalidOperationException($"pdfunite failed with exit code {proc.ExitCode}: {stderr.Trim()}");

        return await File.ReadAllBytesAsync(outputPath, cancellationToken);
    }
}
