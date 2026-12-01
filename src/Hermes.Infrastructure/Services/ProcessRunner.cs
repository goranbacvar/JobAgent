namespace Hermes.Infrastructure.Services;

using Microsoft.Extensions.Logging;
using System.Diagnostics;

public class ProcessRunner
{
    private readonly ILogger<ProcessRunner> _logger;
    private readonly string _executablePath;
    private static readonly SemaphoreSlim _concurrencyLimiter = new(20, 20);

    public ProcessRunner(ILogger<ProcessRunner> logger, string executablePath)
    {
        _logger = logger;
        _executablePath = executablePath;
    }

    public async Task<ProcessResult> RunHermesCommandAsync(
        string workingDirectory,
        string arguments,
        int timeoutSeconds = 300,
        CancellationToken ct = default)
    {
        await _concurrencyLimiter.WaitAsync(ct);
        try
        {
            return await RunProcessInternalAsync(workingDirectory, arguments, timeoutSeconds, ct);
        }
        finally
        {
            _concurrencyLimiter.Release();
        }
    }

    private async Task<ProcessResult> RunProcessInternalAsync(
        string workingDirectory,
        string arguments,
        int timeoutSeconds,
        CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _executablePath,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            },
            EnableRaisingEvents = true
        };
        process.StartInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        process.StartInfo.EnvironmentVariables["TERM"] = "dumb";
        process.StartInfo.EnvironmentVariables["PROMPT_TOOLKIT_NO_CONSOLE"] = "1";

        var outputBuilder = new System.Text.StringBuilder();
        var errorBuilder = new System.Text.StringBuilder();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                outputBuilder.AppendLine(e.Data);
                _logger.LogDebug("Hermes stdout: {Data}", e.Data);
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                errorBuilder.AppendLine(e.Data);
                _logger.LogDebug("Hermes stderr: {Data}", e.Data);
            }
        };

        var sw = Stopwatch.StartNew();
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                _logger.LogWarning("Hermes process timed out and was killed. Args: {Args}", arguments);
            }
            throw new TimeoutException($"Hermes process timed out after {timeoutSeconds}s");
        }

        sw.Stop();

        var result = new ProcessResult(
            ExitCode: process.ExitCode,
            StdOut: outputBuilder.ToString(),
            StdErr: errorBuilder.ToString(),
            Duration: sw.Elapsed
        );

        // Hermes CLI exits with code 1 even on success in quiet mode (-Q).
        // Only treat as failure if there's actual error output.
        if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(result.StdOut))
        {
            _logger.LogWarning(
                "Hermes process exited with code {ExitCode}. Stderr: {Stderr}",
                result.ExitCode, result.StdErr);
        }

        _logger.LogInformation(
            "Hermes process completed in {Duration}ms with exit code {ExitCode}",
            result.Duration.TotalMilliseconds, result.ExitCode);

        return result;
    }
}

public record ProcessResult(int ExitCode, string StdOut, string StdErr, TimeSpan Duration);
