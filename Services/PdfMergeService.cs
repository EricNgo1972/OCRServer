namespace OCRServer.Services;

/// <summary>
/// Joins and splits PDFs with Poppler's <c>pdfunite</c> and <c>pdfseparate</c>.
/// </summary>
public sealed class PdfMergeService
{
    // pdfunite keeps every input open at once; merging in batches stays under the open-file limit (often 1024).
    private const int MaxFilesPerMerge = 200;

    /// <summary>Merges <paramref name="pdfPaths"/>, in order, into <paramref name="outputPath"/>.</summary>
    public async Task MergeToFileAsync(IReadOnlyList<string> pdfPaths, string outputPath, CancellationToken cancellationToken)
    {
        if (pdfPaths.Count == 0)
            throw new ArgumentException("No PDF pages to merge.", nameof(pdfPaths));

        if (pdfPaths.Count == 1)
        {
            File.Copy(pdfPaths[0], outputPath, overwrite: true);
            return;
        }

        if (pdfPaths.Count <= MaxFilesPerMerge)
        {
            await UniteAsync(pdfPaths, outputPath, cancellationToken);
            return;
        }

        // Large documents: merge batches into intermediate files, then merge those.
        var workDir = Path.Combine(Path.GetDirectoryName(outputPath)!, $"merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            var parts = new List<string>();
            for (int i = 0; i < pdfPaths.Count; i += MaxFilesPerMerge)
            {
                var part = Path.Combine(workDir, $"part-{parts.Count:D4}.pdf");
                var batch = pdfPaths.Skip(i).Take(MaxFilesPerMerge).ToList();
                if (batch.Count == 1)
                    File.Copy(batch[0], part);
                else
                    await UniteAsync(batch, part, cancellationToken);
                parts.Add(part);
            }

            await MergeToFileAsync(parts, outputPath, cancellationToken);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    /// <summary>Copies one page of <paramref name="pdfPath"/> to its own PDF file.</summary>
    public async Task ExtractPageAsync(string pdfPath, int page, string outputPath, CancellationToken cancellationToken)
    {
        var result = await ExternalProcess.RunAsync(
            "pdfseparate", ["-f", page.ToString(), "-l", page.ToString(), pdfPath, outputPath],
            ExternalProcess.PopplerHint, cancellationToken);

        if (result.ExitCode != 0 || !File.Exists(outputPath))
            throw new InvalidOperationException($"pdfseparate failed for page {page} with exit code {result.ExitCode}: {ExternalProcess.Trim(result.StdErr)}");
    }

    private static async Task UniteAsync(IReadOnlyList<string> inputs, string outputPath, CancellationToken cancellationToken)
    {
        var result = await ExternalProcess.RunAsync(
            "pdfunite", [.. inputs, outputPath], ExternalProcess.PopplerHint, cancellationToken);

        if (result.ExitCode != 0 || !File.Exists(outputPath))
            throw new InvalidOperationException($"pdfunite failed with exit code {result.ExitCode}: {ExternalProcess.Trim(result.StdErr)}");
    }
}
