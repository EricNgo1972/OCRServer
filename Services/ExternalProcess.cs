using System.ComponentModel;
using System.Diagnostics;

namespace OCRServer.Services;

/// <summary>
/// Runs a command-line tool (Poppler, Tesseract) and collects its output. Kills the process on cancellation.
/// </summary>
internal static class ExternalProcess
{
    internal sealed record Result(int ExitCode, string StdOut, string StdErr);

    /// <param name="installHint">Added to the error when the tool is not installed.</param>
    /// <param name="timeout">Optional time limit; exceeding it throws <see cref="TimeoutException"/>.</param>
    /// <param name="environment">Extra environment variables for the child process.</param>
    internal static async Task<Result> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string installHint,
        CancellationToken cancellationToken,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (!string.IsNullOrEmpty(workingDirectory))
            psi.WorkingDirectory = workingDirectory;
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
        if (environment != null)
            foreach (var (name, value) in environment)
                psi.Environment[name] = value;

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"{fileName} was not found. {installHint}", ex);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit)
            cts.CancelAfter(limit);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // best effort
            }

            if (!cancellationToken.IsCancellationRequested && timeout.HasValue)
                throw new TimeoutException($"{fileName} did not finish within {timeout.Value.TotalSeconds:F0}s.");
            throw;
        }

        return new Result(proc.ExitCode, await stdoutTask, await stderrTask);
    }

    internal static string Trim(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Trim();
        return s.Length > 2000 ? s[..2000] + "…" : s;
    }

    internal const string PopplerHint = "Install Poppler utilities (Ubuntu/Debian: `sudo apt-get install -y poppler-utils`).";
}
