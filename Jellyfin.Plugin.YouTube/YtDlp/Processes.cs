using System.Diagnostics;

namespace Jellyfin.Plugin.YouTube.YtDlp;

public sealed record ProcessResult(int ExitCode, string Output, string Errors);

public static class Processes
{
    /// <summary>
    /// Runs a program with each argument passed as it is (no shell). Throws <see cref="ToolError"/> when it takes too
    /// long. With <paramref name="line"/>, the output is handed over line by line as it comes and not returned.
    /// </summary>
    public static async Task<ProcessResult> RunAsync(
        string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken, Action<string>? line = null)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new ToolError(Path.GetFileName(program) + " could not be started");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            process.StandardInput.Close();
            var output = line is null ? process.StandardOutput.ReadToEndAsync(limit.Token) : LinesAsync(process.StandardOutput, line, limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return new ProcessResult(process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ToolError(Path.GetFileName(program) + " took too long");
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // it ended meanwhile
            }
        }
    }

    private static async Task<string> LinesAsync(StreamReader from, Action<string> line, CancellationToken cancellationToken)
    {
        while (await from.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } text) line(text);
        return string.Empty;
    }
}
