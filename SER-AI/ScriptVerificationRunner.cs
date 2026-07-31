using System.Diagnostics;
using System.Reflection;

namespace SER_AI;

internal static class ScriptVerificationRunner
{
    private static readonly TimeSpan VerificationTimeout = TimeSpan.FromSeconds(1);

    public static Task<string> VerifyAsync(string script) => VerifyAsync(script, VerificationTimeout);

    public static async Task<string> VerifyAsync(string script, TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        using var process = new Process { StartInfo = CreateStartInfo() };
        process.Start();

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();

        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();

        using var timeoutSource = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await ObserveAsync(outputTask, errorTask);
            return $"Script verification timed out after {timeout.TotalSeconds:0.###} seconds. " +
                   "The result is inconclusive and must not be treated as invalid syntax.";
        }

        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode == 0)
            return output;

        var details = string.IsNullOrWhiteSpace(error) ? "Unknown worker error." : error.Trim();
        return $"Script verification failed: {details}";
    }

    private static ProcessStartInfo CreateStartInfo()
    {
        var executable = Environment.ProcessPath
                         ?? throw new InvalidOperationException("Unable to locate the current executable.");
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assemblyPath = Assembly.GetEntryAssembly()?.Location
                               ?? throw new InvalidOperationException("Unable to locate the SER-AI assembly.");
            startInfo.ArgumentList.Add(assemblyPath);
        }

        startInfo.ArgumentList.Add("verify-worker");
        return startInfo;
    }

    private static async Task ObserveAsync(params Task<string>[] tasks)
    {
        await Task.WhenAll(tasks);
    }
}
