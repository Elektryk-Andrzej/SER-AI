namespace SER_AI;

internal enum ScriptVerificationDisposition
{
    Valid,
    Invalid,
    Inconclusive
}

internal sealed record ScriptVerificationResult(
    ScriptVerificationDisposition Disposition,
    string Result);

internal static class ScriptVerificationQueue
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<ScriptVerificationResult> VerifyAsync(string script)
    {
        var configuration = SerAiConfiguration.Current;
        await Gate.WaitAsync();
        try
        {
            string result = string.Empty;
            for (var attempt = 0; attempt <= configuration.SerDocumentationVerificationRetryCount; attempt++)
            {
                try
                {
                    result = await ScriptVerificationRunner.VerifyAsync(
                        script,
                        TimeSpan.FromSeconds(configuration.SerDocumentationVerificationTimeoutSeconds));
                }
                catch (Exception exception)
                {
                    BotLog.Error("ScriptVerification.Queue", exception);
                    result = $"Script verification failed due to a worker error: {exception.Message}";
                }

                var disposition = Classify(result);
                if (disposition != ScriptVerificationDisposition.Inconclusive ||
                    attempt == configuration.SerDocumentationVerificationRetryCount)
                {
                    return new ScriptVerificationResult(disposition, result);
                }

                await Task.Delay(Math.Max(500, configuration.SerDocumentationVerificationDelayMilliseconds));
            }

            return new ScriptVerificationResult(ScriptVerificationDisposition.Inconclusive, result);
        }
        finally
        {
            var delay = configuration.SerDocumentationVerificationDelayMilliseconds;
            if (delay > 0)
                await Task.Delay(delay);
            Gate.Release();
        }
    }

    public static ScriptVerificationDisposition Classify(string result)
    {
        if (result.Contains("verified successfully", StringComparison.OrdinalIgnoreCase))
            return ScriptVerificationDisposition.Valid;
        return IsInconclusive(result)
            ? ScriptVerificationDisposition.Inconclusive
            : ScriptVerificationDisposition.Invalid;
    }

    public static bool IsInconclusive(string result) =>
        result.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
        result.Contains("exceeded 1 second", StringComparison.OrdinalIgnoreCase) ||
        result.Contains("external factors", StringComparison.OrdinalIgnoreCase) ||
        result.Contains("worker error", StringComparison.OrdinalIgnoreCase);
}
