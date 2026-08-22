using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace SER_AI;

internal static partial class SerDocumentationStore
{
    private const int MaxPageCharacters = 250_000;
    private const int MaxFullCorpusCharacters = 2_000_000;
    private const int MaxResultCharacters = 12_000;
    private const int CurrentCacheSchemaVersion = 4;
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
            return "Official SER documentation knowledge is disabled by configuration.";
        if (string.IsNullOrWhiteSpace(titleSlugOrUrl))
            return "A documentation title, slug, or official SER documentation URL is required.";

        EnsureCacheLoaded();
        await RefreshGate.WaitAsync();
        try
        {
            var configuration = SerAiConfiguration.Current;
            var baseUri = new Uri(configuration.SerDocumentationUrl.TrimEnd('/') + "/");
            using var httpClient = CreateHttpClient(configuration);
            var link = await ResolveTutorialLinkAsync(httpClient, baseUri, titleSlugOrUrl.Trim(), configuration);
            if (link is null)
                return $"No official SER documentation page matched '{titleSlugOrUrl}'. Use a title, slug, or URL from the configured documentation index.";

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
                    SchemaVersion = CurrentCacheSchemaVersion,
                    // A one-page pull is not a complete corpus refresh. Keep its
                    // source distinct so EnsureFreshAsync still fetches llms.txt.
                    SourceUrl = page.Url,
                    FetchedUtc = DateTimeOffset.UtcNow
                };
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
            return "Official SER documentation: disabled";
        EnsureCacheLoaded();
        var cache = GetCacheSnapshot();
        return cache is null
            ? $"Official SER documentation: no cache ({SerAiConfiguration.Current.ResolveSerDocumentationCachePath()})"
            : $"Official SER documentation: {cache.Pages.Count} pages, fetched {cache.FetchedUtc:O} ({SerAiConfiguration.Current.ResolveSerDocumentationCachePath()})";
    }

    public static async Task<string> SearchAsync(string query)
    {
        if (!SerAiConfiguration.Current.EnableSerDocumentation)
            return "Official SER documentation knowledge is disabled by configuration.";
        if (string.IsNullOrWhiteSpace(query))
            return "A non-empty SER documentation search query is required.";

        await EnsureFreshAsync();
        var cache = GetCacheSnapshot();
        if (cache is null || cache.Pages.Count == 0)
            return "The official SER documentation cache is unavailable. Use current serhelp output as the authoritative fallback.";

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
            return $"No official SER documentation section matched '{query}'. Try a method name, concept, or implementation goal.";

        var output = new StringBuilder();
        output.AppendLine("Official generated SER documentation search results (current serhelp and ScriptVerification override conflicting syntax):");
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
            return "Official SER documentation knowledge is disabled by configuration.";
        if (string.IsNullOrWhiteSpace(titleOrUrl))
            return "A page title, slug, or URL is required.";

        await EnsureFreshAsync();
        var cache = GetCacheSnapshot();
        if (cache is null)
            return "The official SER documentation cache is unavailable.";

        var needle = titleOrUrl.Trim();
        var normalizedNeedle = NormalizePageKey(needle);
        var page = cache.Pages
            .OrderByDescending(candidate =>
                candidate.Url.Equals(needle, StringComparison.OrdinalIgnoreCase) ? 100 :
                candidate.Title.Equals(needle, StringComparison.OrdinalIgnoreCase) ? 90 :
                NormalizePageKey(candidate.Url).Equals(normalizedNeedle, StringComparison.OrdinalIgnoreCase) ? 80 :
                candidate.Url.Contains(needle, StringComparison.OrdinalIgnoreCase) ? 50 :
                candidate.Title.Contains(needle, StringComparison.OrdinalIgnoreCase) ? 40 : 0)
            .FirstOrDefault(candidate =>
                candidate.Url.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                NormalizePageKey(candidate.Url).Equals(normalizedNeedle, StringComparison.OrdinalIgnoreCase) ||
                candidate.Title.Contains(needle, StringComparison.OrdinalIgnoreCase));

        if (page is null)
            return $"No cached official SER documentation page matched '{titleOrUrl}'. Use serdocs_search to discover a page first.";

        return TrimToLength(
            $"Official generated SER documentation page (current serhelp remains authoritative for the deployed version):\nTitle: {page.Title}\nSource: {page.Url}\n{FormatVerificationSummary(page.Verifications)}\n\n{page.Markdown}",
            MaxResultCharacters);
    }

    private static async Task EnsureFreshAsync(bool force = false)
    {
        EnsureCacheLoaded();
        var configuration = SerAiConfiguration.Current;
        var current = GetCacheSnapshot();
        if (!force && IsCurrentCacheFresh(current, configuration))
        {
            return;
        }

        await RefreshGate.WaitAsync();
        try
        {
            current = GetCacheSnapshot();
            if (!force && IsCurrentCacheFresh(current, configuration))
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
                Markdown = TrimToLength(full, MaxFullCorpusCharacters)
            };
            await VerifyPageExamplesAsync(fullPage, GetPreviousVerifications());
            return new SerDocumentationCache
            {
                SchemaVersion = CurrentCacheSchemaVersion,
                SourceUrl = new Uri(baseUri, "llms-full.txt").ToString(),
                FetchedUtc = DateTimeOffset.UtcNow,
                Pages = [fullPage]
            };
        }

        var discovered = DiscoverDocumentationLinks(
            baseUri,
            index,
            configuration.SerDocumentationMaxPages);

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
                SchemaVersion = CurrentCacheSchemaVersion,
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
            SchemaVersion = CurrentCacheSchemaVersion,
            SourceUrl = new Uri(baseUri, "llms.txt").ToString(),
            FetchedUtc = DateTimeOffset.UtcNow,
            Pages = pages
        };
    }

    internal static List<DiscoveredLink> DiscoverDocumentationLinks(Uri baseUri, string index, int maximumPages) =>
        MarkdownLinkRegex().Matches(index)
            .Select(match => new
            {
                Title = match.Groups["title"].Value.Trim(),
                RawUrl = match.Groups["url"].Value.Trim()
            })
            .Where(link => link.RawUrl.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .Select(link => TryCreateDocumentationUri(baseUri, link.Title, link.RawUrl))
            .Where(static link => link is not null)
            .Select(static link => link!)
            .DistinctBy(static link => link.MarkdownUrl, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, maximumPages))
            .ToList();

    private static bool IsCurrentCacheFresh(
        SerDocumentationCache? cache,
        SerAiConfiguration configuration)
    {
        if (cache is null || cache.SchemaVersion < CurrentCacheSchemaVersion)
            return false;

        var expectedSource = new Uri(
            new Uri(configuration.SerDocumentationUrl.TrimEnd('/') + "/"),
            "llms.txt").ToString();
        return cache.SourceUrl.Equals(expectedSource, StringComparison.OrdinalIgnoreCase) &&
               DateTimeOffset.UtcNow - cache.FetchedUtc <
               TimeSpan.FromHours(configuration.SerDocumentationRefreshHours);
    }

    internal static DiscoveredLink? TryCreateDocumentationUri(Uri baseUri, string title, string rawUrl)
    {
        if (!Uri.TryCreate(baseUri, rawUrl, out var absolute) ||
            !absolute.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            !absolute.AbsolutePath.StartsWith(baseUri.AbsolutePath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!absolute.AbsolutePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return null;

        var markdownUrl = new UriBuilder(absolute) { Fragment = string.Empty }.Uri.ToString();
        return new DiscoveredLink(title, markdownUrl, markdownUrl);
    }

    private static async Task<DiscoveredLink?> ResolveTutorialLinkAsync(
        HttpClient httpClient,
        Uri baseUri,
        string titleSlugOrUrl,
        SerAiConfiguration configuration)
    {
        if (Uri.TryCreate(titleSlugOrUrl, UriKind.Absolute, out var requestedUri))
        {
            var direct = TryCreateDocumentationUri(baseUri, string.Empty, titleSlugOrUrl);
            if (direct is not null)
                return direct;

            var mapped = TryMapPublishedRouteToMarkdown(baseUri, requestedUri);
            if (mapped is not null)
                return mapped;
        }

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

        if (match is not null)
            return match;

        var relativeRoute = titleSlugOrUrl.Trim('/');
        var markdownPath = relativeRoute.StartsWith("llms/", StringComparison.OrdinalIgnoreCase)
            ? relativeRoute
            : $"llms/{relativeRoute}";
        if (!markdownPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            markdownPath += ".md";
        return TryCreateDocumentationUri(baseUri, string.Empty, markdownPath);
    }

    internal static DiscoveredLink? TryMapPublishedRouteToMarkdown(Uri baseUri, Uri requestedUri)
    {
        if (!requestedUri.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            !requestedUri.AbsolutePath.StartsWith(baseUri.AbsolutePath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var route = requestedUri.AbsolutePath[baseUri.AbsolutePath.Length..].Trim('/');
        var markdownPath = route.Length == 0
            ? "llms/README.md"
            : route.Equals("examples", StringComparison.OrdinalIgnoreCase)
                ? "llms/examples/index.md"
                : $"llms/{route}.md";
        return TryCreateDocumentationUri(baseUri, string.Empty, markdownPath);
    }

    private static string NormalizePageKey(string value)
    {
        var path = value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            path = uri.AbsolutePath;
            var configuredBase = new Uri(SerAiConfiguration.Current.SerDocumentationUrl.TrimEnd('/') + "/");
            if (uri.Host.Equals(configuredBase.Host, StringComparison.OrdinalIgnoreCase) &&
                path.StartsWith(configuredBase.AbsolutePath, StringComparison.OrdinalIgnoreCase))
            {
                path = path[configuredBase.AbsolutePath.Length..];
            }
        }
        path = path.Replace('\\', '/').Trim('/');
        var llmsIndex = path.IndexOf("/llms/", StringComparison.OrdinalIgnoreCase);
        if (llmsIndex >= 0)
            path = path[(llmsIndex + "/llms/".Length)..];
        else if (path.StartsWith("llms/", StringComparison.OrdinalIgnoreCase))
            path = path["llms/".Length..];
        if (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            path = path[..^3];
        if (path.Equals("README", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        if (path.Equals("examples/index", StringComparison.OrdinalIgnoreCase))
            return "examples";
        return path.Trim('/');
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

    internal sealed record DiscoveredLink(string Title, string MarkdownUrl, string CanonicalUrl);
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
