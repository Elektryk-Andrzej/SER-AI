using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace SER_AI;

internal static partial class SerDocumentationStore
{
    private const int MaxPageCharacters = 250_000;
    private const int MaxResultCharacters = 12_000;
    private static readonly object StateSync = new();
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static SerDocumentationCache? _cache;
    private static bool _cacheLoaded;

    public static async Task WarmAsync()
    {
        if (!SerAiConfiguration.Current.EnableSerDocumentation)
            return;

        try
        {
            await EnsureFreshAsync();
        }
        catch (Exception exception)
        {
            BotLog.Error("Knowledge.SerDocs.Warm", exception);
        }
    }

    public static async Task ForceRefreshAsync()
    {
        if (!SerAiConfiguration.Current.EnableSerDocumentation)
            return;
        await EnsureFreshAsync(true);
    }

    public static async Task<string> PullTutorialAsync(string titleSlugOrUrl)
    {
        if (!SerAiConfiguration.Current.EnableSerDocumentation)
            return "SER GitBook knowledge is disabled by configuration.";
        if (string.IsNullOrWhiteSpace(titleSlugOrUrl))
            return "A tutorial title, slug, or official SER GitBook URL is required.";

        EnsureCacheLoaded();
        await RefreshGate.WaitAsync();
        try
        {
            var configuration = SerAiConfiguration.Current;
            var baseUri = new Uri(configuration.SerDocumentationUrl.TrimEnd('/') + "/");
            using var httpClient = CreateHttpClient(configuration);
            var link = await ResolveTutorialLinkAsync(httpClient, baseUri, titleSlugOrUrl.Trim(), configuration);
            if (link is null)
                return $"No official SER tutorial matched '{titleSlugOrUrl}'. Use a title, slug, or URL from the configured GitBook.";

            var markdown = await httpClient.GetStringAsync(link.MarkdownUrl);
            var page = new SerDocumentationPage
            {
                Title = string.IsNullOrWhiteSpace(link.Title) ? GetTitle(markdown, link.CanonicalUrl) : link.Title,
                Url = link.CanonicalUrl,
                Markdown = TrimToLength(markdown, MaxPageCharacters)
            };
            await VerifyPageExamplesAsync(page, GetPreviousVerifications());

            SerDocumentationCache updated;
            lock (StateSync)
            {
                updated = _cache ?? new SerDocumentationCache
                {
                    SchemaVersion = 3,
                    SourceUrl = new Uri(baseUri, "llms.txt").ToString(),
                    FetchedUtc = DateTimeOffset.UtcNow
                };
                updated.SchemaVersion = 3;
                updated.Pages.RemoveAll(candidate =>
                    candidate.Url.Equals(page.Url, StringComparison.OrdinalIgnoreCase));
                updated.Pages.Add(page);
                _cache = updated;
            }

            SaveCache(updated);
            BotLog.Info("Knowledge.SerDocs.Pull", $"title={page.Title} url={page.Url}");
            return $"Pulled '{page.Title}'.\nSource: {page.Url}\n{FormatVerificationSummary(page.Verifications)}";
        }
        catch (Exception exception)
        {
            BotLog.Error("Knowledge.SerDocs.Pull", exception);
            return $"Tutorial pull failed: {exception.Message}";
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    public static string GetStatus()
    {
        if (!SerAiConfiguration.Current.EnableSerDocumentation)
            return "SER GitBook: disabled";
        EnsureCacheLoaded();
        var cache = GetCacheSnapshot();
        return cache is null
            ? $"SER GitBook: no cache ({SerAiConfiguration.Current.ResolveSerDocumentationCachePath()})"
            : $"SER GitBook: {cache.Pages.Count} pages, fetched {cache.FetchedUtc:O} ({SerAiConfiguration.Current.ResolveSerDocumentationCachePath()})";
    }

    public static async Task<string> SearchAsync(string query)
    {
        if (!SerAiConfiguration.Current.EnableSerDocumentation)
            return "SER GitBook knowledge is disabled by configuration.";
        if (string.IsNullOrWhiteSpace(query))
            return "A non-empty SER documentation search query is required.";

        await EnsureFreshAsync();
        var cache = GetCacheSnapshot();
        if (cache is null || cache.Pages.Count == 0)
            return "The SER GitBook cache is unavailable. Use current serhelp output as the authoritative fallback.";

        var terms = Tokenize(query);
        var results = cache.Pages
            .SelectMany(SplitSections)
            .Select(section => new { Section = section, Score = Score(section, query, terms) })
            .Where(result => result.Score > 0)
            .OrderByDescending(result => result.Score)
            .ThenBy(result => result.Section.PageTitle, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();

        if (results.Count == 0)
            return $"No SER GitBook section matched '{query}'. Try a method name, concept, or implementation goal.";

        var output = new StringBuilder();
        output.AppendLine("SER GitBook tutorial search results (teaching guidance; current serhelp and ScriptVerification override conflicting syntax):");
        output.AppendLine($"Cache updated: {cache.FetchedUtc:O}");
        foreach (var result in results)
        {
            var section = result.Section;
            output.AppendLine();
            output.AppendLine($"## {section.PageTitle} — {section.Heading}");
            output.AppendLine($"Source: {section.Url}");
            output.AppendLine(FormatVerificationSummary(section.Verifications));
            output.AppendLine(TrimToLength(section.Content, 2_200));
        }

        return TrimToLength(output.ToString(), MaxResultCharacters);
    }

    public static async Task<string> GetPageAsync(string titleOrUrl)
    {
        if (!SerAiConfiguration.Current.EnableSerDocumentation)
            return "SER GitBook knowledge is disabled by configuration.";
        if (string.IsNullOrWhiteSpace(titleOrUrl))
            return "A page title, slug, or URL is required.";

        await EnsureFreshAsync();
        var cache = GetCacheSnapshot();
        if (cache is null)
            return "The SER GitBook cache is unavailable.";

        var needle = titleOrUrl.Trim();
        var page = cache.Pages
            .OrderByDescending(candidate =>
                candidate.Url.Equals(needle, StringComparison.OrdinalIgnoreCase) ? 100 :
                candidate.Title.Equals(needle, StringComparison.OrdinalIgnoreCase) ? 90 :
                candidate.Url.Contains(needle, StringComparison.OrdinalIgnoreCase) ? 50 :
                candidate.Title.Contains(needle, StringComparison.OrdinalIgnoreCase) ? 40 : 0)
            .FirstOrDefault(candidate =>
                candidate.Url.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                candidate.Title.Contains(needle, StringComparison.OrdinalIgnoreCase));

        if (page is null)
            return $"No cached SER GitBook page matched '{titleOrUrl}'. Use serdocs_search to discover a page first.";

        return TrimToLength(
            $"SER GitBook page (tutorial guidance; current serhelp remains authoritative):\nTitle: {page.Title}\nSource: {page.Url}\n{FormatVerificationSummary(page.Verifications)}\n\n{page.Markdown}",
            MaxResultCharacters);
    }

    private static async Task EnsureFreshAsync(bool force = false)
    {
        EnsureCacheLoaded();
        var configuration = SerAiConfiguration.Current;
        var current = GetCacheSnapshot();
        if (!force && current?.SchemaVersion >= 3 && DateTimeOffset.UtcNow - current.FetchedUtc <
            TimeSpan.FromHours(configuration.SerDocumentationRefreshHours))
        {
            return;
        }

        await RefreshGate.WaitAsync();
        try
        {
            current = GetCacheSnapshot();
            if (!force && current?.SchemaVersion >= 3 && DateTimeOffset.UtcNow - current.FetchedUtc <
                TimeSpan.FromHours(configuration.SerDocumentationRefreshHours))
            {
                return;
            }

            var refreshed = await DownloadAsync(configuration);
            if (refreshed.Pages.Count == 0)
                throw new InvalidDataException("The SER documentation endpoint returned no usable pages.");

            lock (StateSync)
                _cache = refreshed;
            SaveCache(refreshed);
            BotLog.Info("Knowledge.SerDocs.Refresh", $"pages={refreshed.Pages.Count} source={refreshed.SourceUrl}");
        }
        catch (Exception exception)
        {
            BotLog.Error("Knowledge.SerDocs.Refresh", exception);
            if (GetCacheSnapshot() is null)
                throw;
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    private static async Task<SerDocumentationCache> DownloadAsync(SerAiConfiguration configuration)
    {
        var baseUri = new Uri(configuration.SerDocumentationUrl.TrimEnd('/') + "/");
        using var httpClient = CreateHttpClient(configuration);
        string index;
        try
        {
            index = await httpClient.GetStringAsync(new Uri(baseUri, "llms.txt"));
        }
        catch (HttpRequestException)
        {
            var full = await httpClient.GetStringAsync(new Uri(baseUri, "llms-full.txt"));
            var fullPage = new SerDocumentationPage
            {
                Title = "ScriptedEventsReloaded documentation",
                Url = configuration.SerDocumentationUrl,
                Markdown = TrimToLength(full, MaxPageCharacters)
            };
            await VerifyPageExamplesAsync(fullPage, GetPreviousVerifications());
            return new SerDocumentationCache
            {
                SchemaVersion = 3,
                SourceUrl = new Uri(baseUri, "llms-full.txt").ToString(),
                FetchedUtc = DateTimeOffset.UtcNow,
                Pages = [fullPage]
            };
        }

        var discovered = MarkdownLinkRegex().Matches(index)
            .Select(match => new
            {
                Title = match.Groups["title"].Value.Trim(),
                RawUrl = match.Groups["url"].Value.Trim()
            })
            .Select(link => TryCreateDocumentationUri(baseUri, link.Title, link.RawUrl))
            .Where(static link => link is not null)
            .Select(static link => link!)
            .DistinctBy(static link => link.MarkdownUrl, StringComparer.OrdinalIgnoreCase)
            .Take(configuration.SerDocumentationMaxPages)
            .ToList();

        if (discovered.Count == 0)
        {
            var fallbackPage = new SerDocumentationPage
            {
                Title = "ScriptedEventsReloaded documentation index",
                Url = configuration.SerDocumentationUrl,
                Markdown = TrimToLength(index, MaxPageCharacters)
            };
            await VerifyPageExamplesAsync(fallbackPage, GetPreviousVerifications());
            return new SerDocumentationCache
            {
                SchemaVersion = 3,
                SourceUrl = new Uri(baseUri, "llms.txt").ToString(),
                FetchedUtc = DateTimeOffset.UtcNow,
                Pages = [fallbackPage]
            };
        }

        using var concurrency = new SemaphoreSlim(4, 4);
        var tasks = discovered.Select(async link =>
        {
            await concurrency.WaitAsync();
            try
            {
                var markdown = await httpClient.GetStringAsync(link.MarkdownUrl);
                return new SerDocumentationPage
                {
                    Title = string.IsNullOrWhiteSpace(link.Title) ? GetTitle(markdown, link.CanonicalUrl) : link.Title,
                    Url = link.CanonicalUrl,
                    Markdown = TrimToLength(markdown, MaxPageCharacters)
                };
            }
            catch (Exception exception)
            {
                BotLog.Warning("Knowledge.SerDocs.Page", $"url={link.MarkdownUrl} error={exception.Message}");
                return null;
            }
            finally
            {
                concurrency.Release();
            }
        });

        var pages = (await Task.WhenAll(tasks)).Where(static page => page is not null).Select(static page => page!).ToList();
        var previousVerifications = GetPreviousVerifications();
        foreach (var page in pages)
            await VerifyPageExamplesAsync(page, previousVerifications);
        return new SerDocumentationCache
        {
            SchemaVersion = 3,
            SourceUrl = new Uri(baseUri, "llms.txt").ToString(),
            FetchedUtc = DateTimeOffset.UtcNow,
            Pages = pages
        };
    }

    private static DiscoveredLink? TryCreateDocumentationUri(Uri baseUri, string title, string rawUrl)
    {
        if (!Uri.TryCreate(baseUri, rawUrl, out var absolute) ||
            !absolute.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            !absolute.AbsolutePath.StartsWith(baseUri.AbsolutePath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = absolute.AbsolutePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            ? absolute.AbsolutePath
            : absolute.AbsolutePath.TrimEnd('/') + ".md";
        var markdownUrl = new UriBuilder(absolute) { Path = path, Fragment = string.Empty }.Uri.ToString();
        var canonicalPath = absolute.AbsolutePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            ? absolute.AbsolutePath[..^3]
            : absolute.AbsolutePath;
        var canonicalUrl = new UriBuilder(absolute) { Path = canonicalPath, Fragment = string.Empty }.Uri.ToString();
        return new DiscoveredLink(title, markdownUrl, canonicalUrl);
    }

    private static async Task<DiscoveredLink?> ResolveTutorialLinkAsync(
        HttpClient httpClient,
        Uri baseUri,
        string titleSlugOrUrl,
        SerAiConfiguration configuration)
    {
        if (Uri.TryCreate(titleSlugOrUrl, UriKind.Absolute, out _))
            return TryCreateDocumentationUri(baseUri, string.Empty, titleSlugOrUrl);

        var index = await httpClient.GetStringAsync(new Uri(baseUri, "llms.txt"));
        var links = MarkdownLinkRegex().Matches(index)
            .Select(match => TryCreateDocumentationUri(
                baseUri,
                match.Groups["title"].Value.Trim(),
                match.Groups["url"].Value.Trim()))
            .Where(static link => link is not null)
            .Select(static link => link!)
            .Take(configuration.SerDocumentationMaxPages)
            .ToList();
        var match = links
            .Select(link => new
            {
                Link = link,
                Score = link.Title.Equals(titleSlugOrUrl, StringComparison.OrdinalIgnoreCase) ? 100 :
                    link.CanonicalUrl.EndsWith('/' + titleSlugOrUrl.Trim('/'), StringComparison.OrdinalIgnoreCase) ? 90 :
                    link.Title.Contains(titleSlugOrUrl, StringComparison.OrdinalIgnoreCase) ? 50 :
                    link.CanonicalUrl.Contains(titleSlugOrUrl, StringComparison.OrdinalIgnoreCase) ? 40 : 0
            })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .Select(candidate => candidate.Link)
            .FirstOrDefault();

        // A slug need not be present in a truncated llms.txt index. It is still safe
        // to resolve directly because TryCreateDocumentationUri enforces the host/path.
        return match ?? TryCreateDocumentationUri(baseUri, string.Empty, titleSlugOrUrl.Trim('/'));
    }

    private static HttpClient CreateHttpClient(SerAiConfiguration configuration)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(configuration.KnowledgeHttpTimeoutSeconds) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SER-AI/1.0 documentation-sync");
        return client;
    }

    private static void EnsureCacheLoaded()
    {
        lock (StateSync)
        {
            if (_cacheLoaded)
                return;
            _cacheLoaded = true;

            var path = SerAiConfiguration.Current.ResolveSerDocumentationCachePath();
            if (!File.Exists(path))
                return;

            try
            {
                _cache = JsonSerializer.Deserialize<SerDocumentationCache>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception exception)
            {
                BotLog.Error("Knowledge.SerDocs.CacheLoad", exception);
            }
        }
    }

    private static void SaveCache(SerDocumentationCache cache)
    {
        try
        {
            var path = SerAiConfiguration.Current.ResolveSerDocumentationCachePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(cache, JsonOptions));
            File.Move(temporaryPath, path, true);
        }
        catch (Exception exception)
        {
            BotLog.Error("Knowledge.SerDocs.CacheSave", exception);
        }
    }

    private static SerDocumentationCache? GetCacheSnapshot()
    {
        lock (StateSync)
            return _cache;
    }

    private static Dictionary<string, SerDocumentationExampleVerification> GetPreviousVerifications()
    {
        var cache = GetCacheSnapshot();
        return cache?.Pages
                   .SelectMany(static page => page.Verifications)
                   .GroupBy(static verification => verification.Hash, StringComparer.Ordinal)
                   .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal)
               ?? new Dictionary<string, SerDocumentationExampleVerification>(StringComparer.Ordinal);
    }

    private static async Task VerifyPageExamplesAsync(
        SerDocumentationPage page,
        IReadOnlyDictionary<string, SerDocumentationExampleVerification> previous)
    {
        var examples = SerCodeBlockRegex().Matches(page.Markdown)
            .Select(match => match.Groups["code"].Value.Trim())
            .Where(static code => code.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var verifications = new List<SerDocumentationExampleVerification>(examples.Count);
        foreach (var code in examples)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
            if (previous.TryGetValue(hash, out var existing) && IsReusableVerification(existing))
            {
                verifications.Add(existing);
                continue;
            }

            var verification = await ScriptVerificationQueue.VerifyAsync(code);
            verifications.Add(new SerDocumentationExampleVerification
            {
                Hash = hash,
                Status = verification.Disposition switch
                {
                    ScriptVerificationDisposition.Valid => "valid",
                    ScriptVerificationDisposition.Invalid => "invalid",
                    _ => "error"
                },
                Result = TrimToLength(verification.Result.Trim(), 1_000),
                VerifiedUtc = DateTimeOffset.UtcNow
            });
        }

        page.Verifications = verifications;
    }

    private static bool IsReusableVerification(SerDocumentationExampleVerification verification) =>
        verification.Status is "valid" or "invalid" && !ScriptVerificationQueue.IsInconclusive(verification.Result);

    private static string FormatVerificationSummary(IReadOnlyCollection<SerDocumentationExampleVerification> verifications)
    {
        if (verifications.Count == 0)
            return "SER code examples: none on this page/section.";

        var valid = verifications.Count(static item => item.Status == "valid");
        var invalid = verifications.Count(static item => item.Status == "invalid");
        var errors = verifications.Count - valid - invalid;
        return $"SER code examples on source page: {valid} verified, {invalid} invalid against the current runtime, {errors} verification errors. Do not reuse invalid examples unchanged.";
    }

    private static IEnumerable<DocumentationSection> SplitSections(SerDocumentationPage page)
    {
        var heading = "Overview";
        var content = new StringBuilder();
        using var reader = new StringReader(page.Markdown);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('#'))
            {
                if (content.Length > 0)
                {
                    yield return new DocumentationSection(page.Title, heading, page.Url, content.ToString().Trim(), page.Verifications);
                    content.Clear();
                }

                heading = line.TrimStart('#', ' ').Trim();
                continue;
            }

            content.AppendLine(line);
        }

        if (content.Length > 0)
            yield return new DocumentationSection(page.Title, heading, page.Url, content.ToString().Trim(), page.Verifications);
    }

    private static int Score(DocumentationSection section, string query, IReadOnlyList<string> terms)
    {
        var title = section.PageTitle.ToLowerInvariant();
        var heading = section.Heading.ToLowerInvariant();
        var content = section.Content.ToLowerInvariant();
        var normalizedQuery = query.Trim().ToLowerInvariant();
        var score = title.Contains(normalizedQuery, StringComparison.Ordinal) ? 30 : 0;
        score += heading.Contains(normalizedQuery, StringComparison.Ordinal) ? 25 : 0;
        score += content.Contains(normalizedQuery, StringComparison.Ordinal) ? 15 : 0;
        foreach (var term in terms)
        {
            if (title.Contains(term, StringComparison.Ordinal)) score += 8;
            if (heading.Contains(term, StringComparison.Ordinal)) score += 6;
            if (content.Contains(term, StringComparison.Ordinal)) score += 2;
        }

        return score;
    }

    private static List<string> Tokenize(string input) => WordRegex().Matches(input.ToLowerInvariant())
        .Select(static match => match.Value)
        .Where(static value => value.Length > 1)
        .Distinct(StringComparer.Ordinal)
        .ToList();

    private static string GetTitle(string markdown, string fallback)
    {
        using var reader = new StringReader(markdown);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("# ", StringComparison.Ordinal))
                return line[2..].Trim();
        }

        return fallback;
    }

    private static string TrimToLength(string value, int maximum) => value.Length <= maximum
        ? value
        : value[..maximum].TrimEnd() + "\n[truncated]";

    [GeneratedRegex(@"\[(?<title>[^\]]+)\]\((?<url>[^\s\)]+)(?:\s+[^\)]*)?\)", RegexOptions.Compiled)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"[\p{L}\p{N}_@.$-]+", RegexOptions.Compiled)]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"```ser\s*\r?\n(?<code>.*?)```", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SerCodeBlockRegex();

    private sealed record DiscoveredLink(string Title, string MarkdownUrl, string CanonicalUrl);
    private sealed record DocumentationSection(
        string PageTitle,
        string Heading,
        string Url,
        string Content,
        IReadOnlyCollection<SerDocumentationExampleVerification> Verifications);
}

internal sealed class SerDocumentationCache
{
    public int SchemaVersion { get; set; }
    public string SourceUrl { get; set; } = string.Empty;
    public DateTimeOffset FetchedUtc { get; set; }
    public List<SerDocumentationPage> Pages { get; set; } = [];
}

internal sealed class SerDocumentationPage
{
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Markdown { get; set; } = string.Empty;
    public List<SerDocumentationExampleVerification> Verifications { get; set; } = [];
}

internal sealed class SerDocumentationExampleVerification
{
    public string Hash { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Result { get; set; } = string.Empty;
    public DateTimeOffset VerifiedUtc { get; set; }
}
