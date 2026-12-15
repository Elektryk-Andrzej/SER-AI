using System.Text.Json;
using SER.Code.Plugin.Commands.HelpSystem;

namespace SER_AI;

internal static class SerFindTool
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });

    internal static ISerRelevanceScorer? CreateScorer(SerAiConfiguration configuration) =>
        string.IsNullOrWhiteSpace(configuration.JevApiKey) ? null : new JevRelevanceScorer(Client, configuration);

    internal static Microsoft.Extensions.AI.AIFunction CreateAiFunction() => Microsoft.Extensions.AI.AIFunctionFactory.Create(
        (string query, int limit, CancellationToken cancellationToken) => FindAsync(query, limit, cancellationToken),
        "ser_find", "Find SER symbols by name or purpose. Returns canonical metadata and integration requirements. Limit: 1 to 50.");

    public static async Task<string> FindAsync(string query, int limit = 10, CancellationToken cancellationToken = default)
    {
        var configuration = SerAiConfiguration.Current;
        var finder = new SerSymbolFinder(SerSymbolCatalogue.Capture());
        var result = await finder.FindAsync(query, CreateScorer(configuration), limit, cancellationToken,
            TimeSpan.FromSeconds(Math.Clamp(configuration.JevTimeoutSeconds, 1, 60)));
        BotLog.Info("SER.Find", $"results={result.Results.Count} candidates={result.CandidateCount} scored={result.UsedScorer} fallback={result.FallbackReason}");
        return JsonSerializer.Serialize(result, new JsonSerializerOptions {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });
    }
}
