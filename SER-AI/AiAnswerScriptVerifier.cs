using System.Text;
using System.Text.RegularExpressions;

namespace SER_AI;

internal static partial class AiAnswerScriptVerifier
{
    public static async Task<AiAnswerVerificationReport> VerifyAsync(string answer)
    {
        var matches = SerCodeBlockRegex().Matches(answer);
        if (matches.Count == 0)
            return new AiAnswerVerificationReport([]);

        var maximum = SerAiConfiguration.Current.AutomaticSerCodeVerificationMaxBlocks;
        var cached = new Dictionary<string, ScriptVerificationResult>(StringComparer.Ordinal);
        var blocks = new List<AiAnswerVerifiedBlock>(matches.Count);
        for (var index = 0; index < matches.Count; index++)
        {
            var match = matches[index];
            var code = match.Groups["code"].Value.Trim();
            ScriptVerificationResult verification;
            if (index >= maximum)
            {
                verification = new ScriptVerificationResult(
                    ScriptVerificationDisposition.Inconclusive,
                    $"Automatic verification skipped this block because the answer exceeded the {maximum}-block safety limit.");
            }
            else if (string.IsNullOrWhiteSpace(code))
            {
                verification = new ScriptVerificationResult(
                    ScriptVerificationDisposition.Invalid,
                    "The SER code block is empty.");
            }
            else if (!cached.TryGetValue(code, out verification!))
            {
                verification = await ScriptVerificationQueue.VerifyAsync(code);
                cached[code] = verification;
            }

            blocks.Add(new AiAnswerVerifiedBlock(match.Index, match.Length, code, verification));
        }

        return new AiAnswerVerificationReport(blocks);
    }

    public static string BuildCorrectionInstruction(AiAnswerVerificationReport report)
    {
        var diagnostics = report.Blocks
            .Select((block, index) => new { Block = block, Index = index + 1 })
            .Where(item => item.Block.Verification.Disposition == ScriptVerificationDisposition.Invalid)
            .Select(item => $"Block {item.Index}: {TrimDiagnostic(item.Block.Verification.Result)}");
        return
            "AUTOMATIC SER VERIFICATION REJECTED CODE IN A HIDDEN DRAFT. " +
            "The next user message is the original request. Answer that request again in full, not this verification notice. " +
            "Correct every rejected block using current serhelp and ScriptVerification; do not defend, repeat, or merely warn " +
            "about invalid code. Keep all SER scripts in ```ser tagged fences.\n\n" +
            string.Join("\n", diagnostics);
    }

    public static string QuarantineFailures(string answer, AiAnswerVerificationReport report)
    {
        var output = new StringBuilder(answer);
        foreach (var block in report.Blocks
                     .Where(block => block.Verification.Disposition != ScriptVerificationDisposition.Valid)
                     .OrderByDescending(block => block.Start))
        {
            var label = block.Verification.Disposition == ScriptVerificationDisposition.Invalid
                ? "rejected as invalid"
                : "not verified";
            var replacement =
                $"> ⚠️ SER code omitted: automatic verification {label}.\n" +
                $"> Verifier: {TrimDiagnostic(block.Verification.Result)}";
            output.Remove(block.Start, block.Length);
            output.Insert(block.Start, replacement);
        }

        return output.ToString();
    }

    private static string TrimDiagnostic(string result)
    {
        var flattened = Regex.Replace(result, @"\s+", " ").Trim().Replace('`', '\'');
        return flattened.Length <= 500 ? flattened : flattened[..500] + "...";
    }

    [GeneratedRegex(@"```ser[^\S\r\n]*\r?\n(?<code>.*?)```", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SerCodeBlockRegex();
}

internal sealed record AiAnswerVerifiedBlock(
    int Start,
    int Length,
    string Code,
    ScriptVerificationResult Verification);

internal sealed record AiAnswerVerificationReport(IReadOnlyList<AiAnswerVerifiedBlock> Blocks)
{
    public bool HasInvalid => Blocks.Any(block => block.Verification.Disposition == ScriptVerificationDisposition.Invalid);
    public bool AllValid => Blocks.Count > 0 && Blocks.All(block => block.Verification.Disposition == ScriptVerificationDisposition.Valid);
}
