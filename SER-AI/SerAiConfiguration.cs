using System.Text.Json;
using System.Text.Json.Serialization;

namespace SER_AI;

/// <summary>
/// Runtime configuration loaded from ser-ai.json. Keeping this in a file makes the
/// bot suitable for hosts where environment variables cannot be configured.
/// </summary>
internal sealed class SerAiConfiguration
{
    public const string DefaultFileName = "ser-ai.json";
    public const string DefaultSerDocumentationUrl = "https://scriptedevents.github.io/ScriptedEventsReloaded/";
    private const string RetiredGitBookDocumentationUrl = "https://scriptedeventsreloaded.gitbook.io/docs";

    public string DiscordToken { get; set; } = string.Empty;
    public string AiApiKey { get; set; } = string.Empty;
    public string JevApiKey { get; set; } = string.Empty;
    public string JevModel { get; set; } = "jev-latest";
    public int JevBatchSize { get; set; } = 32;
    public int JevTimeoutSeconds { get; set; } = 12;
    public string AiEndpoint { get; set; } = "https://openrouter.ai/api/v1";
    public string AiModel { get; set; } = "openai/gpt-5.6-luna";
    public bool EnableFreeSpecialists { get; set; } = true;
    public string FreeSpecialistModel { get; set; } = "openrouter/free";
    public int FreeSpecialistMaxCallsPerRequest { get; set; } = 2;
    public int FreeSpecialistTimeoutSeconds { get; set; } = 20;

    /// <summary>Provider prices used to estimate spend from reported token usage.</summary>
    public decimal AiInputPricePerMillionTokensUsd { get; set; } = 0.50m;
    public decimal AiOutputPricePerMillionTokensUsd { get; set; } = 3.00m;

    /// <summary>Per-user UTC-day limits. Zero disables the corresponding limit.</summary>
    public long DailyTokenLimit { get; set; }
    public decimal DailyCostLimitUsd { get; set; }

    /// <summary>Weekly and calendar-month limits are the daily limits multiplied by these values.</summary>
    public int WeeklyLimitMultiplier { get; set; } = 7;
    public int MonthlyLimitMultiplier { get; set; } = 30;

    /// <summary>Guild roles whose members do not consume or check usage limits.</summary>
    public List<ulong> UsageLimitExemptRoleIds { get; set; } = [];
    public string UsageFilePath { get; set; } = "data/discord-ai-usage.json";

    /// <summary>Users that receive the trusted-user system prompt.</summary>
    public List<ulong> OwnerUserIds { get; set; } = [];

    /// <summary>
    /// Optional allow-list. An empty list means public use. If set, a user is allowed
    /// when their ID is in AllowedUserIds or the command is run in AllowedGuildIds.
    /// </summary>
    public List<ulong> AllowedUserIds { get; set; } = [];
    public List<ulong> AllowedGuildIds { get; set; } = [];

    public int MaxQuestionCharacters { get; set; } = 3000;
    public int MaxResponseCharacters { get; set; } = 12000;
    public int MaxConversationTurns { get; set; } = 12;
    public int SessionLifetimeMinutes { get; set; } = 30;
    public int RequestCooldownSeconds { get; set; } = 3;
    public bool EnableMessageCommands { get; set; } = false;
    public bool RegisterCommandsGlobally { get; set; } = true;
    public string LogFilePath { get; set; } = "logs/ser-ai.log";

    public bool EnableAutomaticQuestionSuggestions { get; set; } = true;
    public int AutomaticSuggestionDelaySeconds { get; set; } = 20;
    public int AutomaticSuggestionQuietWindowSeconds { get; set; } = 120;
    public int AutomaticSuggestionMaxMessagesInWindow { get; set; } = 3;
    public int AutomaticSuggestionChannelCooldownMinutes { get; set; } = 15;

    public bool EnableSerDocumentation { get; set; } = true;
    public string SerDocumentationUrl { get; set; } = DefaultSerDocumentationUrl;
    public string SerDocumentationCachePath { get; set; } = "data/ser-documentation.json";
    public int SerDocumentationRefreshHours { get; set; } = 24;
    public int SerDocumentationMaxPages { get; set; } = 1_000;
    public int SerDocumentationVerificationTimeoutSeconds { get; set; } = 5;
    public int SerDocumentationVerificationDelayMilliseconds { get; set; } = 250;
    public int SerDocumentationVerificationRetryCount { get; set; } = 1;
    public bool EnableAutomaticSerCodeVerification { get; set; } = true;
    public bool EnableAutomaticSerCodeCorrection { get; set; } = true;
    public int AutomaticSerCodeVerificationMaxBlocks { get; set; } = 20;

    public bool EnableLabApiKnowledge { get; set; } = true;
    public bool EnableScpSlWikiKnowledge { get; set; } = true;
    public string ScpSlWikiApiUrl { get; set; } = "https://en.scpslgame.com/api.php";
    public string ScpSlWikiCachePath { get; set; } = "data/scpsl-wiki-cache.json";
    public int ScpSlWikiCacheMinutes { get; set; } = 360;
    public int KnowledgeHttpTimeoutSeconds { get; set; } = 20;

    [JsonIgnore]
    public string SourcePath { get; private set; } = string.Empty;

    private static SerAiConfiguration? _current;

    public static SerAiConfiguration Current => _current ??= Load([]);

    public static void Initialize(string[] args)
    {
        _current = Load(args);
    }

    public bool IsAuthorized(ulong userId, ulong? guildId)
    {
        if (AllowedUserIds.Count == 0 && AllowedGuildIds.Count == 0)
            return true;

        return IsOwner(userId) || AllowedUserIds.Contains(userId) || (guildId.HasValue && AllowedGuildIds.Contains(guildId.Value));
    }

    public bool IsOwner(ulong userId) => OwnerUserIds.Contains(userId);

    public string ResolveLogFilePath()
    {
        if (Path.IsPathRooted(LogFilePath))
            return Path.GetFullPath(LogFilePath);

        var baseDirectory = File.Exists(SourcePath)
            ? Path.GetDirectoryName(Path.GetFullPath(SourcePath))!
            : Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(baseDirectory, LogFilePath));
    }

    public string ResolveUsageFilePath()
    {
        if (Path.IsPathRooted(UsageFilePath))
            return Path.GetFullPath(UsageFilePath);

        var baseDirectory = File.Exists(SourcePath)
            ? Path.GetDirectoryName(Path.GetFullPath(SourcePath))!
            : Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(baseDirectory, UsageFilePath));
    }

    public string ResolveSerDocumentationCachePath() => ResolveConfiguredPath(SerDocumentationCachePath);

    public string ResolveScpSlWikiCachePath() => ResolveConfiguredPath(ScpSlWikiCachePath);

    private string ResolveConfiguredPath(string configuredPath)
    {
        if (Path.IsPathRooted(configuredPath))
            return Path.GetFullPath(configuredPath);

        var baseDirectory = File.Exists(SourcePath)
            ? Path.GetDirectoryName(Path.GetFullPath(SourcePath))!
            : Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(baseDirectory, configuredPath));
    }

    public string RequireDiscordToken()
    {
        if (string.IsNullOrWhiteSpace(DiscordToken) || DiscordToken.Contains("PUT_", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"DiscordToken is missing in {SourcePath}. Copy ser-ai.example.json to ser-ai.json and fill in the token.");

        return DiscordToken.Trim();
    }

    public void ValidateAiSettings()
    {
        if (string.IsNullOrWhiteSpace(AiApiKey) || AiApiKey.Contains("PUT_", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"AiApiKey is missing in {SourcePath}. Copy ser-ai.example.json to ser-ai.json and fill in the API key.");

        if (!Uri.TryCreate(AiEndpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
            throw new InvalidOperationException($"AiEndpoint in {SourcePath} must be a valid http(s) URL.");

        AiModel = AiModel.Trim();
        if (string.IsNullOrWhiteSpace(AiModel))
            throw new InvalidOperationException($"AiModel in {SourcePath} cannot be empty.");

        FreeSpecialistModel = FreeSpecialistModel.Trim();
        if (EnableFreeSpecialists && string.IsNullOrWhiteSpace(FreeSpecialistModel))
            throw new InvalidOperationException($"FreeSpecialistModel in {SourcePath} cannot be empty when free specialists are enabled.");

        // Discord modal input is capped at 3000 characters in this release.
        MaxQuestionCharacters = Math.Clamp(MaxQuestionCharacters, 100, 3000);
        MaxResponseCharacters = Math.Clamp(MaxResponseCharacters, 1000, 50000);
        MaxConversationTurns = Math.Clamp(MaxConversationTurns, 1, 50);
        SessionLifetimeMinutes = Math.Clamp(SessionLifetimeMinutes, 1, 1440);
        RequestCooldownSeconds = Math.Clamp(RequestCooldownSeconds, 0, 3600);
        FreeSpecialistMaxCallsPerRequest = Math.Clamp(FreeSpecialistMaxCallsPerRequest, 1, 5);
        FreeSpecialistTimeoutSeconds = Math.Clamp(FreeSpecialistTimeoutSeconds, 5, 120);
        DailyTokenLimit = Math.Clamp(DailyTokenLimit, 0, 1_000_000_000_000);
        DailyCostLimitUsd = Math.Clamp(DailyCostLimitUsd, 0m, 1_000_000m);
        AiInputPricePerMillionTokensUsd = Math.Clamp(AiInputPricePerMillionTokensUsd, 0m, 1_000_000m);
        AiOutputPricePerMillionTokensUsd = Math.Clamp(AiOutputPricePerMillionTokensUsd, 0m, 1_000_000m);
        WeeklyLimitMultiplier = Math.Clamp(WeeklyLimitMultiplier, 1, 31);
        MonthlyLimitMultiplier = Math.Clamp(MonthlyLimitMultiplier, 1, 31);
        AutomaticSuggestionDelaySeconds = Math.Clamp(AutomaticSuggestionDelaySeconds, 5, 300);
        AutomaticSuggestionQuietWindowSeconds = Math.Clamp(AutomaticSuggestionQuietWindowSeconds, 30, 1800);
        AutomaticSuggestionMaxMessagesInWindow = Math.Clamp(AutomaticSuggestionMaxMessagesInWindow, 1, 20);
        AutomaticSuggestionChannelCooldownMinutes = Math.Clamp(AutomaticSuggestionChannelCooldownMinutes, 1, 1440);
        ValidateKnowledgeSettings();

        if (string.IsNullOrWhiteSpace(LogFilePath))
            LogFilePath = "logs/ser-ai.log";
        if (string.IsNullOrWhiteSpace(UsageFilePath))
            UsageFilePath = "data/discord-ai-usage.json";
        if (string.IsNullOrWhiteSpace(SerDocumentationCachePath))
            SerDocumentationCachePath = "data/ser-documentation.json";
        if (string.IsNullOrWhiteSpace(ScpSlWikiCachePath))
            ScpSlWikiCachePath = "data/scpsl-wiki-cache.json";
    }

    public void ValidateKnowledgeSettings()
    {
        if (SerDocumentationUrl.TrimEnd('/').Equals(
                RetiredGitBookDocumentationUrl,
                StringComparison.OrdinalIgnoreCase))
        {
            SerDocumentationUrl = DefaultSerDocumentationUrl;
        }

        SerDocumentationRefreshHours = Math.Clamp(SerDocumentationRefreshHours, 1, 24 * 30);
        SerDocumentationMaxPages = Math.Clamp(SerDocumentationMaxPages, 1, 2_000);
        SerDocumentationVerificationTimeoutSeconds = Math.Clamp(SerDocumentationVerificationTimeoutSeconds, 1, 60);
        SerDocumentationVerificationDelayMilliseconds = Math.Clamp(SerDocumentationVerificationDelayMilliseconds, 0, 10_000);
        SerDocumentationVerificationRetryCount = Math.Clamp(SerDocumentationVerificationRetryCount, 0, 5);
        AutomaticSerCodeVerificationMaxBlocks = Math.Clamp(AutomaticSerCodeVerificationMaxBlocks, 1, 100);
        ScpSlWikiCacheMinutes = Math.Clamp(ScpSlWikiCacheMinutes, 1, 24 * 60 * 30);
        KnowledgeHttpTimeoutSeconds = Math.Clamp(KnowledgeHttpTimeoutSeconds, 5, 120);

        ValidateKnowledgeUrl(SerDocumentationUrl, nameof(SerDocumentationUrl));
        ValidateKnowledgeUrl(ScpSlWikiApiUrl, nameof(ScpSlWikiApiUrl));

        if (string.IsNullOrWhiteSpace(SerDocumentationCachePath))
            SerDocumentationCachePath = "data/ser-documentation.json";
        if (string.IsNullOrWhiteSpace(ScpSlWikiCachePath))
            ScpSlWikiCachePath = "data/scpsl-wiki-cache.json";
    }

    private void ValidateKnowledgeUrl(string value, string propertyName)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException($"{propertyName} in {SourcePath} must be a valid http(s) URL.");
    }

    private static SerAiConfiguration Load(string[] args)
    {
        var requestedPath = GetConfigPath(args);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(requestedPath))
            candidates.Add(Path.GetFullPath(requestedPath));

        AddDirectoryCandidates(candidates, Directory.GetCurrentDirectory());
        AddDirectoryCandidates(candidates, AppContext.BaseDirectory);

        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            // Preserve local Rider setups that already use the old environment-variable
            // configuration, but never require it for normal hosting.
            var fromEnvironment = LoadFromEnvironment();
            if (fromEnvironment is not null)
                return fromEnvironment;

            var searched = string.Join(Environment.NewLine + "  - ", candidates);
            throw new FileNotFoundException(
                $"Configuration file '{DefaultFileName}' was not found. Searched:\n  - {searched}\nCopy ser-ai.example.json to ser-ai.json and fill in the credentials, then restart the server.");
        }

        try
        {
            var json = File.ReadAllText(path);
            RejectRemovedAiSettings(json, path);
            var result = JsonSerializer.Deserialize<SerAiConfiguration>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            }) ?? throw new InvalidDataException("The JSON document is empty.");

            result.SourcePath = path;
            return result;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Invalid JSON in configuration file '{path}': {exception.Message}", exception);
        }
    }

    private static void RejectRemovedAiSettings(string json, string path)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            return;

        var removedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SmartAiModel",
            "DumbAiModel",
            "SmartModelDailyLimit",
            "DumbModelDailyLimit",
            "DailyLimitExemptRoleIds",
            "DailyUsageFilePath"
        };
        var found = document.RootElement.EnumerateObject()
            .Select(property => property.Name)
            .Where(removedNames.Contains)
            .ToArray();
        if (found.Length == 0)
            return;

        throw new InvalidDataException(
            $"Configuration file '{path}' still uses removed dual-model/request-limit settings: {string.Join(", ", found)}. " +
            "Keep one AiModel and migrate limits to DailyTokenLimit, DailyCostLimitUsd, WeeklyLimitMultiplier, " +
            "MonthlyLimitMultiplier, UsageLimitExemptRoleIds and UsageFilePath.");
    }

    private static void AddDirectoryCandidates(List<string> candidates, string directory)
    {
        var current = new DirectoryInfo(directory);
        for (var i = 0; i < 4 && current is not null; i++, current = current.Parent)
        {
            var path = Path.Combine(current.FullName, DefaultFileName);
            if (!candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
                candidates.Add(path);
        }
    }

    private static string? GetConfigPath(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals("--config", StringComparison.OrdinalIgnoreCase))
                continue;

            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                throw new ArgumentException("--config requires a file path.");

            return args[i + 1];
        }

        return null;
    }

    private static SerAiConfiguration? LoadFromEnvironment()
    {
        var token = Environment.GetEnvironmentVariable("SER_DISCORD_TOKEN");
        var apiKey = Environment.GetEnvironmentVariable("SER_AI_API_KEY");
        if (string.IsNullOrWhiteSpace(token) && string.IsNullOrWhiteSpace(apiKey))
            return null;

        return new SerAiConfiguration
        {
            DiscordToken = token ?? string.Empty,
            AiApiKey = apiKey ?? string.Empty,
            AiEndpoint = Environment.GetEnvironmentVariable("SER_AI_ENDPOINT") ?? "https://openrouter.ai/api/v1",
            AiModel = Environment.GetEnvironmentVariable("SER_AI_MODEL") ?? "openai/gpt-5.6-luna",
            SourcePath = "environment variables (legacy compatibility)"
        };
    }
}
