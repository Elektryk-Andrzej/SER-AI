using System.Globalization;
using System.Text.Json;
using Discord.WebSocket;

namespace SER_AI;

internal static class DiscordAiUsageStore
{
    private static readonly object SyncRoot = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static UsageState _state = new();
    private static bool _loaded;

    public static bool IsLimitExempt(SocketUser user)
    {
        var exemptRoles = SerAiConfiguration.Current.UsageLimitExemptRoleIds;
        return exemptRoles.Count > 0 &&
               user is SocketGuildUser guildUser &&
               guildUser.Roles.Any(role => exemptRoles.Contains(role.Id));
    }

    public static bool CanBeginRequest(ulong userId, bool isExempt, out UsageSnapshot snapshot)
    {
        lock (SyncRoot)
        {
            EnsureLoaded();
            ResetForNewUtcPeriodsIfNeeded();
            snapshot = CreateSnapshot(GetOrCreateUser(userId), isExempt);
            if (isExempt)
                return true;

            var reached = GetReachedLimit(snapshot);
            if (reached == UsageLimitPeriod.None)
                return true;

            snapshot = snapshot with { ReachedLimit = reached };
            return false;
        }
    }

    public static UsageSnapshot RecordUsage(ulong userId, AiTokenUsage usage, bool isExempt)
    {
        lock (SyncRoot)
        {
            EnsureLoaded();
            ResetForNewUtcPeriodsIfNeeded();
            var user = GetOrCreateUser(userId);
            if (isExempt || usage.TotalTokens <= 0)
                return CreateSnapshot(user, isExempt);

            var cost = CalculateCost(usage);
            user.Daily = AddUsage(user.Daily, usage, cost);
            user.Weekly = AddUsage(user.Weekly, usage, cost);
            user.Monthly = AddUsage(user.Monthly, usage, cost);
            Save();
            return CreateSnapshot(user, false);
        }
    }

    public static UsageSnapshot GetSnapshot(ulong userId, bool isExempt)
    {
        lock (SyncRoot)
        {
            EnsureLoaded();
            ResetForNewUtcPeriodsIfNeeded();
            return CreateSnapshot(GetOrCreateUser(userId), isExempt);
        }
    }

    public static string FormatAllowance(UsageSnapshot snapshot)
    {
        if (snapshot.IsExempt)
            return "usage limits exempt";

        return string.Join("; ",
            FormatPeriod("today", snapshot.Daily),
            FormatPeriod("this week", snapshot.Weekly),
            FormatPeriod("this month", snapshot.Monthly));
    }

    public static string FormatAllowanceDisplay(UsageSnapshot snapshot)
    {
        if (snapshot.IsExempt)
            return "`Exempt` Your Discord roles bypass the AI usage limits.";

        return string.Join(
            "\n\n",
            FormatPeriodDisplay("Today", UsageLimitPeriod.Daily, snapshot.Daily),
            FormatPeriodDisplay("This week", UsageLimitPeriod.Weekly, snapshot.Weekly),
            FormatPeriodDisplay("This month", UsageLimitPeriod.Monthly, snapshot.Monthly));
    }

    public static DateTimeOffset GetResetUtc(UsageLimitPeriod period)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return period switch
        {
            UsageLimitPeriod.Weekly => new DateTimeOffset(GetUtcWeekStart(today).AddDays(7).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            UsageLimitPeriod.Monthly => new DateTimeOffset(new DateOnly(today.Year, today.Month, 1).AddMonths(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            _ => new DateTimeOffset(today.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
        };
    }

    private static string FormatPeriod(string label, PeriodUsageSnapshot period)
    {
        var tokens = period.TokenLimit == 0
            ? $"{period.TotalTokens:N0} tokens"
            : $"{period.TotalTokens:N0}/{period.TokenLimit:N0} tokens";
        var cost = period.CostLimitUsd == 0
            ? $"{FormatUsd(period.CostUsd)}"
            : $"{FormatUsd(period.CostUsd)}/{FormatUsd(period.CostLimitUsd)}";
        var unlimited = period.TokenLimit == 0 && period.CostLimitUsd == 0 ? " (unlimited)" : string.Empty;
        return $"{tokens}, {cost} {label}{unlimited}";
    }

    private static string FormatPeriodDisplay(
        string label,
        UsageLimitPeriod periodType,
        PeriodUsageSnapshot period)
    {
        var resetUtc = GetResetUtc(periodType);
        if (period.TokenLimit == 0 && period.CostLimitUsd == 0)
        {
            return $"**{label}** · resets <t:{resetUtc.ToUnixTimeSeconds()}:R>\n" +
                   $"`Unlimited` {period.TotalTokens:N0} tokens · {FormatUsd(period.CostUsd)} used";
        }

        var progress = GetLimitProgress(period);
        var filledSegments = Math.Clamp((int)Math.Round(progress * 10m, MidpointRounding.AwayFromZero), 0, 10);
        var progressBar = new string('█', filledSegments) + new string('░', 10 - filledSegments);
        var percentage = Math.Clamp(progress * 100m, 0m, 100m);
        var lines = new List<string>
        {
            $"**{label}** · resets <t:{resetUtc.ToUnixTimeSeconds()}:R>",
            $"`{progressBar}` **{percentage:0}%**"
        };

        if (period.TokenLimit > 0)
        {
            var remainingTokens = Math.Max(0, period.TokenLimit - period.TotalTokens);
            lines.Add($"Tokens: **{period.TotalTokens:N0} / {period.TokenLimit:N0}** · {remainingTokens:N0} left");
        }
        else
        {
            lines.Add($"Tokens: **{period.TotalTokens:N0}** · no token cap");
        }

        if (period.CostLimitUsd > 0)
        {
            var remainingCost = Math.Max(0m, period.CostLimitUsd - period.CostUsd);
            lines.Add($"Cost: **{FormatUsd(period.CostUsd)} / {FormatUsd(period.CostLimitUsd)}** · {FormatUsd(remainingCost)} left");
        }
        else
        {
            lines.Add($"Cost: **{FormatUsd(period.CostUsd)}** · no cost cap");
        }

        return string.Join('\n', lines);
    }

    private static decimal GetLimitProgress(PeriodUsageSnapshot period)
    {
        var tokenProgress = period.TokenLimit > 0
            ? period.TotalTokens / (decimal)period.TokenLimit
            : 0m;
        var costProgress = period.CostLimitUsd > 0
            ? period.CostUsd / period.CostLimitUsd
            : 0m;
        return Math.Max(tokenProgress, costProgress);
    }

    private static string FormatUsd(decimal value) =>
        value.ToString("$0.0000", CultureInfo.InvariantCulture);

    private static decimal CalculateCost(AiTokenUsage usage)
    {
        var configuration = SerAiConfiguration.Current;
        return decimal.Round(
            usage.InputTokens / 1_000_000m * configuration.AiInputPricePerMillionTokensUsd +
            usage.OutputTokens / 1_000_000m * configuration.AiOutputPricePerMillionTokensUsd,
            8,
            MidpointRounding.AwayFromZero);
    }

    private static UsageCounters AddUsage(UsageCounters counters, AiTokenUsage usage, decimal cost)
    {
        counters.InputTokens = SaturatingAdd(counters.InputTokens, usage.InputTokens);
        counters.OutputTokens = SaturatingAdd(counters.OutputTokens, usage.OutputTokens);
        counters.CostUsd = Math.Min(1_000_000_000m, counters.CostUsd + cost);
        return counters;
    }

    private static long SaturatingAdd(long left, long right) =>
        left > long.MaxValue - right ? long.MaxValue : left + right;

    private static UsageSnapshot CreateSnapshot(UsageUserState user, bool isExempt)
    {
        var configuration = SerAiConfiguration.Current;
        return new UsageSnapshot(
            CreatePeriodSnapshot(user.Daily, 1),
            CreatePeriodSnapshot(user.Weekly, configuration.WeeklyLimitMultiplier),
            CreatePeriodSnapshot(user.Monthly, configuration.MonthlyLimitMultiplier),
            isExempt,
            UsageLimitPeriod.None);
    }

    private static PeriodUsageSnapshot CreatePeriodSnapshot(UsageCounters counters, int multiplier)
    {
        var configuration = SerAiConfiguration.Current;
        return new PeriodUsageSnapshot(
            counters.InputTokens,
            counters.OutputTokens,
            MultiplyLimit(configuration.DailyTokenLimit, multiplier),
            counters.CostUsd,
            MultiplyLimit(configuration.DailyCostLimitUsd, multiplier));
    }

    private static UsageLimitPeriod GetReachedLimit(UsageSnapshot snapshot)
    {
        if (HasReachedLimit(snapshot.Daily))
            return UsageLimitPeriod.Daily;
        if (HasReachedLimit(snapshot.Weekly))
            return UsageLimitPeriod.Weekly;
        if (HasReachedLimit(snapshot.Monthly))
            return UsageLimitPeriod.Monthly;
        return UsageLimitPeriod.None;
    }

    private static bool HasReachedLimit(PeriodUsageSnapshot period) =>
        period.TokenLimit > 0 && period.TotalTokens >= period.TokenLimit ||
        period.CostLimitUsd > 0 && period.CostUsd >= period.CostLimitUsd;

    private static long MultiplyLimit(long value, int multiplier)
    {
        if (value == 0)
            return 0;
        return value > long.MaxValue / multiplier ? long.MaxValue : value * multiplier;
    }

    private static decimal MultiplyLimit(decimal value, int multiplier) =>
        value == 0 ? 0 : Math.Min(1_000_000_000m, value * multiplier);

    private static UsageUserState GetOrCreateUser(ulong userId)
    {
        if (_state.Users.TryGetValue(userId, out var user))
            return user;

        user = new UsageUserState();
        _state.Users[userId] = user;
        return user;
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
            return;

        _loaded = true;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        _state = NewState(today);
        var path = SerAiConfiguration.Current.ResolveUsageFilePath();
        if (!File.Exists(path))
            return;

        try
        {
            _state = JsonSerializer.Deserialize<UsageState>(File.ReadAllText(path), JsonOptions) ?? NewState(today);
            ResetForNewUtcPeriodsIfNeeded();
        }
        catch (Exception exception)
        {
            BotLog.Error("Discord.Usage.Load", exception);
            _state = NewState(today);
        }
    }

    private static void ResetForNewUtcPeriodsIfNeeded()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var week = GetUtcWeekStart(today);
        var month = new DateOnly(today.Year, today.Month, 1);
        var changed = false;

        if (_state.UtcMonth != month)
        {
            _state.UtcMonth = month;
            foreach (var user in _state.Users.Values)
                user.Monthly = new UsageCounters();
            changed = true;
        }

        if (_state.UtcWeek != week)
        {
            _state.UtcWeek = week;
            foreach (var user in _state.Users.Values)
                user.Weekly = new UsageCounters();
            changed = true;
        }

        if (_state.UtcDate != today)
        {
            _state.UtcDate = today;
            foreach (var user in _state.Users.Values)
                user.Daily = new UsageCounters();
            changed = true;
        }

        if (changed)
            Save();
    }

    private static DateOnly GetUtcWeekStart(DateOnly date)
    {
        var daysSinceMonday = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-daysSinceMonday);
    }

    private static UsageState NewState(DateOnly today) => new()
    {
        UtcDate = today,
        UtcWeek = GetUtcWeekStart(today),
        UtcMonth = new DateOnly(today.Year, today.Month, 1)
    };

    private static void Save()
    {
        try
        {
            var path = SerAiConfiguration.Current.ResolveUsageFilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_state, JsonOptions));
            File.Move(temporaryPath, path, true);
        }
        catch (Exception exception)
        {
            BotLog.Error("Discord.Usage.Save", exception);
        }
    }

    private sealed class UsageState
    {
        public DateOnly UtcDate { get; set; } = DateOnly.FromDateTime(DateTime.UtcNow);
        public DateOnly UtcWeek { get; set; } = GetUtcWeekStart(DateOnly.FromDateTime(DateTime.UtcNow));
        public DateOnly UtcMonth { get; set; } = new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
        public Dictionary<ulong, UsageUserState> Users { get; set; } = [];
    }

    private sealed class UsageUserState
    {
        public UsageCounters Daily { get; set; } = new();
        public UsageCounters Weekly { get; set; } = new();
        public UsageCounters Monthly { get; set; } = new();
    }

    private struct UsageCounters
    {
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public decimal CostUsd { get; set; }
    }
}

internal enum UsageLimitPeriod
{
    None,
    Daily,
    Weekly,
    Monthly
}

internal readonly record struct PeriodUsageSnapshot(
    long InputTokens,
    long OutputTokens,
    long TokenLimit,
    decimal CostUsd,
    decimal CostLimitUsd)
{
    public long TotalTokens => InputTokens > long.MaxValue - OutputTokens
        ? long.MaxValue
        : InputTokens + OutputTokens;
}

internal readonly record struct UsageSnapshot(
    PeriodUsageSnapshot Daily,
    PeriodUsageSnapshot Weekly,
    PeriodUsageSnapshot Monthly,
    bool IsExempt,
    UsageLimitPeriod ReachedLimit);
