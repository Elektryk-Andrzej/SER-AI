using System.Text;
using System.Text.Json;

namespace SER_AI;

internal static class ScpSlWikiKnowledgeStore
{
    private const int MaxOutputCharacters = 12_000;
    private static readonly object StateSync = new();
    private static readonly SemaphoreSlim RequestGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static ScpSlWikiCache _cache = new();
    private static bool _loaded;

    public static async Task<string> SearchAsync(string query)
    {
        if (!SerAiConfiguration.Current.EnableScpSlWikiKnowledge)
            return "Official SCP:SL wiki knowledge is disabled by configuration.";
        if (string.IsNullOrWhiteSpace(query))
            return "A non-empty SCP:SL mechanic or game-topic query is required.";

        EnsureLoaded();
        var key = query.Trim().ToLowerInvariant();
        var cached = GetCached(key);
        if (cached is not null && DateTimeOffset.UtcNow - cached.FetchedUtc <
            TimeSpan.FromMinutes(SerAiConfiguration.Current.ScpSlWikiCacheMinutes))
        {
            return Format(cached, true);
        }

        await RequestGate.WaitAsync();
        try
        {
            cached = GetCached(key);
            if (cached is not null && DateTimeOffset.UtcNow - cached.FetchedUtc <
                TimeSpan.FromMinutes(SerAiConfiguration.Current.ScpSlWikiCacheMinutes))
            {
                return Format(cached, true);
            }

            try
            {
                var refreshed = await DownloadAsync(query.Trim());
                lock (StateSync)
                    _cache.Entries[key] = refreshed;
                Save();
                return Format(refreshed, false);
            }
            catch (Exception exception)
            {
                BotLog.Error("Knowledge.ScpWiki.Search", exception);
                if (cached is not null)
                    return Format(cached, true) + "\n\n[The live refresh failed; this cached result may be stale.]";
                return $"The official SCP:SL wiki could not be reached: {exception.Message}";
            }
        }
        finally
        {
            RequestGate.Release();
        }
    }

    public static string GetStatus()
    {
        if (!SerAiConfiguration.Current.EnableScpSlWikiKnowledge)
            return "SCP:SL official wiki: disabled";
        EnsureLoaded();
        lock (StateSync)
            return $"SCP:SL official wiki: {_cache.Entries.Count} cached queries ({SerAiConfiguration.Current.ResolveScpSlWikiCachePath()})";
    }

    private static async Task<ScpSlWikiCacheEntry> DownloadAsync(string query)
    {
        var configuration = SerAiConfiguration.Current;
        var builder = new UriBuilder(configuration.ScpSlWikiApiUrl)
        {
            Query = string.Join('&',
                "action=query",
                "generator=search",
                $"gsrsearch={Uri.EscapeDataString(query)}",
                "gsrnamespace=0",
                "gsrlimit=4",
                "prop=extracts%7Cinfo",
                "explaintext=1",
                "exsectionformat=plain",
                "inprop=url",
                "format=json",
                "formatversion=2",
                "origin=*")
        };

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(configuration.KnowledgeHttpTimeoutSeconds) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SER-AI/1.0 official-wiki-lookup");
        var json = await client.GetStringAsync(builder.Uri);
        using var document = JsonDocument.Parse(json);
        var pages = new List<ScpSlWikiPage>();
        if (document.RootElement.TryGetProperty("query", out var queryElement) &&
            queryElement.TryGetProperty("pages", out var pagesElement))
        {
            foreach (var page in pagesElement.EnumerateArray())
            {
                pages.Add(new ScpSlWikiPage
                {
                    Title = page.TryGetProperty("title", out var title) ? title.GetString() ?? string.Empty : string.Empty,
                    Url = page.TryGetProperty("fullurl", out var url) ? url.GetString() ?? string.Empty : string.Empty,
                    Extract = page.TryGetProperty("extract", out var extract)
                        ? Trim(extract.GetString() ?? string.Empty, 3_500)
                        : string.Empty
                });
            }
        }

        return new ScpSlWikiCacheEntry
        {
            Query = query,
            FetchedUtc = DateTimeOffset.UtcNow,
            Pages = pages
        };
    }

    private static string Format(ScpSlWikiCacheEntry entry, bool fromCache)
    {
        var output = new StringBuilder();
        output.AppendLine("Official SCP: Secret Laboratory wiki results (game-mechanics authority, not SER/LabAPI syntax authority):");
        output.AppendLine($"Query: {entry.Query}");
        output.AppendLine($"Fetched: {entry.FetchedUtc:O}{(fromCache ? " (cache)" : string.Empty)}");
        if (entry.Pages.Count == 0)
        {
            output.AppendLine("No official wiki page matched this query.");
            return output.ToString();
        }

        foreach (var page in entry.Pages)
        {
            output.AppendLine();
            output.AppendLine($"## {page.Title}");
            output.AppendLine($"Source: {page.Url}");
            output.AppendLine(page.Extract);
        }

        return Trim(output.ToString(), MaxOutputCharacters);
    }

    private static ScpSlWikiCacheEntry? GetCached(string key)
    {
        lock (StateSync)
            return _cache.Entries.TryGetValue(key, out var entry) ? entry : null;
    }

    private static void EnsureLoaded()
    {
        lock (StateSync)
        {
            if (_loaded)
                return;
            _loaded = true;
            var path = SerAiConfiguration.Current.ResolveScpSlWikiCachePath();
            if (!File.Exists(path))
                return;

            try
            {
                _cache = JsonSerializer.Deserialize<ScpSlWikiCache>(File.ReadAllText(path), JsonOptions) ?? new ScpSlWikiCache();
            }
            catch (Exception exception)
            {
                BotLog.Error("Knowledge.ScpWiki.CacheLoad", exception);
            }
        }
    }

    private static void Save()
    {
        try
        {
            var path = SerAiConfiguration.Current.ResolveScpSlWikiCachePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporaryPath = path + ".tmp";
            lock (StateSync)
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_cache, JsonOptions));
            File.Move(temporaryPath, path, true);
        }
        catch (Exception exception)
        {
            BotLog.Error("Knowledge.ScpWiki.CacheSave", exception);
        }
    }

    private static string Trim(string value, int maximum) => value.Length <= maximum
        ? value
        : value[..maximum].TrimEnd() + "\n[truncated]";
}

internal sealed class ScpSlWikiCache
{
    public Dictionary<string, ScpSlWikiCacheEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class ScpSlWikiCacheEntry
{
    public string Query { get; set; } = string.Empty;
    public DateTimeOffset FetchedUtc { get; set; }
    public List<ScpSlWikiPage> Pages { get; set; } = [];
}

internal sealed class ScpSlWikiPage
{
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Extract { get; set; } = string.Empty;
}
