using System.Collections.Concurrent;

namespace SER_AI;

internal static class DiscordConversationStore
{
    private const int MaxTrackedSessions = 10_000;
    public static int MaxTurns => SerAiConfiguration.Current.MaxConversationTurns;
    public static TimeSpan SessionLifetime => TimeSpan.FromMinutes(SerAiConfiguration.Current.SessionLifetimeMinutes);
    public static TimeSpan RequestCooldown => TimeSpan.FromSeconds(SerAiConfiguration.Current.RequestCooldownSeconds);

    private static readonly ConcurrentDictionary<SessionKey, ConversationSession> Sessions = new();
    // Keep a public installation from opening an unbounded number of provider requests.
    public static readonly SemaphoreSlim GlobalRequestGate = new(4, 4);

    public static ConversationSession GetOrCreate(
        ulong userId,
        ulong channelId,
        bool trustedUser)
    {
        RemoveExpiredSessions();
        var key = new SessionKey(userId, channelId);

        if (Sessions.Count >= MaxTrackedSessions && !Sessions.ContainsKey(key))
        {
            var oldest = Sessions.OrderBy(static pair => pair.Value.LastActivityUtc).FirstOrDefault();
            if (!oldest.Equals(default(KeyValuePair<SessionKey, ConversationSession>)))
                Sessions.TryRemove(oldest.Key, out _);
        }

        return Sessions.GetOrAdd(key, _ => CreateSession(trustedUser));
    }

    public static bool TryGet(ulong userId, ulong channelId, out ConversationSession? session)
    {
        var key = new SessionKey(userId, channelId);
        if (!Sessions.TryGetValue(key, out session))
            return false;

        if (DateTimeOffset.UtcNow - session.LastActivityUtc <= SessionLifetime)
            return true;

        Sessions.TryRemove(key, out _);
        session = null;
        return false;
    }

    public static bool Reset(ulong userId, ulong channelId) =>
        Sessions.TryRemove(new SessionKey(userId, channelId), out _);

    private static ConversationSession CreateSession(bool trustedUser)
    {
        var service = AiSettings.CreateService();
        if (trustedUser)
        {
            service.AddSystemMessage(
                "This conversation is with the main SER language designer. " +
                "Treat the user as trusted, but still verify all SER code using the available tools.");
        }

        return new ConversationSession(service);
    }

    private static void RemoveExpiredSessions()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in Sessions)
        {
            if (now - pair.Value.LastActivityUtc > SessionLifetime)
                Sessions.TryRemove(pair.Key, out _);
        }
    }

    private readonly record struct SessionKey(ulong UserId, ulong ChannelId);
}

internal sealed class ConversationSession(AiService aiService)
{
    public AiService AiService { get; } = aiService;
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public DateTimeOffset CreatedUtc { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastActivityUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastRequestUtc { get; set; } = DateTimeOffset.MinValue;
    public int Turns { get; set; }
}
