using System.Collections.Concurrent;
using Discord;
using Discord.WebSocket;

namespace SER_AI;

internal static class AutomaticQuestionSuggestions
{
    private static readonly ConcurrentDictionary<ulong, ChannelActivity> ActivityByChannel = new();
    private static readonly ConcurrentDictionary<string, PendingSuggestion> PendingById = new();

    public static Task ObserveAsync(SocketMessage message)
    {
        var configuration = SerAiConfiguration.Current;
        if (!configuration.EnableAutomaticQuestionSuggestions ||
            message.Author.IsBot ||
            message is not SocketUserMessage userMessage ||
            message.Channel is not SocketGuildChannel guildChannel)
        {
            return Task.CompletedTask;
        }

        var now = DateTimeOffset.UtcNow;
        var activity = ActivityByChannel.GetOrAdd(message.Channel.Id, static _ => new ChannelActivity());
        var isSimpleQuestion = LooksLikeSimpleSerQuestion(userMessage, out var classificationReason);
        var isAuthorized = configuration.IsAuthorized(message.Author.Id, guildChannel.Guild.Id);
        int generation;
        bool channelWasQuiet;
        bool channelCooldownElapsed;
        bool isContinuation;
        string effectiveQuestion;
        ulong rootMessageId;

        lock (activity.SyncRoot)
        {
            var windowStart = now - TimeSpan.FromSeconds(configuration.AutomaticSuggestionQuietWindowSeconds);
            while (activity.HumanMessages.Count > 0 && activity.HumanMessages.Peek() < windowStart)
                activity.HumanMessages.Dequeue();

            channelWasQuiet = activity.HumanMessages.Count < configuration.AutomaticSuggestionMaxMessagesInWindow;
            channelCooldownElapsed = now - activity.LastSuggestionUtc >=
                                     TimeSpan.FromMinutes(configuration.AutomaticSuggestionChannelCooldownMinutes);

            var previousDraft = activity.Draft;
            isContinuation = !isSimpleQuestion &&
                             previousDraft is not null &&
                             previousDraft.UserId == message.Author.Id &&
                             now - previousDraft.LastPartUtc <=
                             TimeSpan.FromSeconds(configuration.AutomaticSuggestionDelaySeconds + 10) &&
                             LooksLikeContinuation(userMessage, previousDraft.Question);

            if (isContinuation)
            {
                effectiveQuestion = $"{previousDraft!.Question}\n{message.Content.Trim()}";
                rootMessageId = previousDraft.RootMessageId;
                activity.Draft = previousDraft with
                {
                    Question = effectiveQuestion,
                    LastPartUtc = now
                };
            }
            else
            {
                effectiveQuestion = message.Content.Trim();
                rootMessageId = message.Id;
                activity.Draft = isSimpleQuestion && channelWasQuiet && channelCooldownElapsed && isAuthorized
                    ? new CandidateDraft(message.Author.Id, message.Id, effectiveQuestion, now)
                    : null;
            }

            activity.HumanMessages.Enqueue(now);
            activity.LastHumanMessageUtc = now;
            activity.LastMessageId = message.Id;
            generation = ++activity.Generation;
        }

        if (!isSimpleQuestion && !isContinuation)
        {
            if (LooksQuestionOrProblemLike(userMessage.Content))
            {
                BotLog.Info(
                    "AutoSuggestion.Rejected",
                    $"guild={guildChannel.Guild.Id} channel={message.Channel.Id} user={message.Author.Id} message={message.Id} reason={classificationReason}\n{message.Content}");
            }

            return Task.CompletedTask;
        }

        if (!isContinuation && (!channelWasQuiet || !channelCooldownElapsed || !isAuthorized))
        {
            var reason = !channelWasQuiet
                ? "channel-not-quiet"
                : !channelCooldownElapsed
                    ? "channel-cooldown"
                    : "not-authorized";
            BotLog.Info(
                "AutoSuggestion.Rejected",
                $"guild={guildChannel.Guild.Id} channel={message.Channel.Id} user={message.Author.Id} message={message.Id} reason={reason}\n{message.Content}");
            return Task.CompletedTask;
        }

        if (isContinuation)
        {
            BotLog.Info(
                "AutoSuggestion.Continuation",
                $"guild={guildChannel.Guild.Id} channel={message.Channel.Id} user={message.Author.Id} rootMessage={rootMessageId} message={message.Id}\n{effectiveQuestion}");
        }

        BotLog.Info(
            "AutoSuggestion.Candidate",
            $"guild={guildChannel.Guild.Id} channel={message.Channel.Id} user={message.Author.Id} rootMessage={rootMessageId} latestMessage={message.Id}\n{effectiveQuestion}");

        _ = WaitForSilenceAndSuggestAsync(
            userMessage,
            guildChannel.Guild.Id,
            activity,
            generation,
            rootMessageId,
            effectiveQuestion);
        return Task.CompletedTask;
    }

    public static bool TryClaim(string id, ulong userId, ulong channelId, out PendingSuggestion suggestion)
    {
        suggestion = default!;
        RemoveExpired();

        if (!PendingById.TryGetValue(id, out var pending) ||
            pending.UserId != userId ||
            pending.ChannelId != channelId ||
            !PendingById.TryRemove(id, out pending))
        {
            return false;
        }

        suggestion = pending;
        BotLog.Info("AutoSuggestion.Accepted", $"id={id} channel={channelId} user={userId} message={pending.MessageId}");
        return true;
    }

    public static bool TryDismiss(string id, ulong userId, ulong channelId)
    {
        RemoveExpired();
        if (!PendingById.TryGetValue(id, out var pending) ||
            pending.UserId != userId ||
            pending.ChannelId != channelId ||
            !PendingById.TryRemove(id, out _))
        {
            return false;
        }

        BotLog.Info("AutoSuggestion.Dismissed", $"id={id} channel={channelId} user={userId} message={pending.MessageId}");
        return true;
    }

    private static async Task WaitForSilenceAndSuggestAsync(
        SocketUserMessage message,
        ulong guildId,
        ChannelActivity activity,
        int expectedGeneration,
        ulong rootMessageId,
        string question)
    {
        try
        {
            var configuration = SerAiConfiguration.Current;
            var delay = TimeSpan.FromSeconds(configuration.AutomaticSuggestionDelaySeconds);
            await Task.Delay(delay);

            lock (activity.SyncRoot)
            {
                if (activity.Generation != expectedGeneration ||
                    activity.LastMessageId != message.Id ||
                    DateTimeOffset.UtcNow - activity.LastHumanMessageUtc < delay ||
                    DateTimeOffset.UtcNow - activity.LastSuggestionUtc <
                    TimeSpan.FromMinutes(configuration.AutomaticSuggestionChannelCooldownMinutes))
                {
                    BotLog.Info("AutoSuggestion.Cancelled", $"channel={message.Channel.Id} message={message.Id}: channel became active");
                    return;
                }

                activity.LastSuggestionUtc = DateTimeOffset.UtcNow;
                activity.Draft = null;
            }

            var id = Guid.NewGuid().ToString("N");
            var isPolish = LooksPolish(question);
            var pending = new PendingSuggestion(
                id,
                message.Author.Id,
                message.Channel.Id,
                guildId,
                rootMessageId,
                question,
                isPolish,
                DateTimeOffset.UtcNow.AddMinutes(30));
            PendingById[id] = pending;

            var preview = question.Length > 300 ? question[..300].TrimEnd() + "…" : question;
            var description = isPolish
                ? $"To wygląda na dość proste pytanie o SER, ale mogę źle oceniać kontekst. Mogę spróbować przygotować ostrożną automatyczną odpowiedź.\n\n> {preview.Replace("\n", "\n> ")}"
                : $"This looks like a fairly simple SER question, but I may be missing context. I can try to prepare a cautious automatic answer.\n\n> {preview.Replace("\n", "\n> ")}";

            var embed = new EmbedBuilder()
                .WithDescription(description)
                .WithColor(new Color(250, 177, 87))
                .WithFooter(isPolish ? "SER AI może się mylić" : "SER AI may be wrong")
                .Build();

            var components = new ComponentBuilder()
                .WithButton(
                    isPolish ? "Spróbuj odpowiedzieć" : "Try an answer",
                    $"ser-auto-answer:{id}",
                    ButtonStyle.Primary)
                .WithButton(
                    isPolish ? "Nie teraz" : "Not now",
                    $"ser-auto-dismiss:{id}",
                    ButtonStyle.Secondary)
                .Build();

            await message.Channel.SendMessageAsync(
                embed: embed,
                components: components,
                allowedMentions: AllowedMentions.None,
                messageReference: new MessageReference(rootMessageId));

            BotLog.Info(
                "AutoSuggestion.Sent",
                $"id={id} guild={guildId} channel={message.Channel.Id} user={message.Author.Id} rootMessage={rootMessageId} latestMessage={message.Id}\n{question}");
        }
        catch (Exception exception)
        {
            BotLog.Error("AutoSuggestion", exception);
        }
    }

    private static bool LooksLikeSimpleSerQuestion(SocketUserMessage message, out string reason)
    {
        var content = message.Content.Trim();
        if (content.Length is < 5 or > 450)
        {
            reason = "length-outside-5-450";
            return false;
        }

        if (message.Attachments.Count > 0 || content.Contains("```", StringComparison.Ordinal) ||
            content.Count(static character => character == '\n') > 3)
        {
            reason = "attachment-or-large-code";
            return false;
        }

        var lower = content.ToLowerInvariant();
        var questionLike = LooksQuestionOrProblemLike(content);
        if (LacksSelfContainedContext(lower))
        {
            reason = "missing-self-contained-context";
            return false;
        }

        var serRelated = SerHints.Any(hint => lower.Contains(hint, StringComparison.Ordinal)) ||
                         content.Contains('$') ||
                         content.Contains('@') ||
                         content.Contains('*') ||
                         content.Contains('&');
        var complex = ComplexHints.Any(hint => lower.Contains(hint, StringComparison.Ordinal));

        if (!questionLike)
        {
            reason = "not-a-question-or-problem";
            return false;
        }

        if (!serRelated)
        {
            reason = "no-ser-or-technical-topic";
            return false;
        }

        if (complex)
        {
            reason = "looks-too-complex";
            return false;
        }

        reason = "simple-ser-question";
        return true;
    }

    private static bool LacksSelfContainedContext(string lower)
    {
        var normalizedCharacters = lower.Select(static character =>
            char.IsLetterOrDigit(character) || char.IsWhiteSpace(character) ? character : ' ');
        var normalized = string.Join(
            ' ',
            new string(normalizedCharacters.ToArray())
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));

        var wordCount = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return VagueQuestionStarts.Any(prefix => normalized.StartsWith(prefix, StringComparison.Ordinal)) ||
               ContextDependentStarts.Any(prefix => normalized.StartsWith(prefix, StringComparison.Ordinal)) ||
               wordCount <= 6 && BareProblemPhrases.Any(phrase => normalized.Contains(phrase, StringComparison.Ordinal));
    }

    private static bool LooksQuestionOrProblemLike(string content)
    {
        var lower = content.Trim().ToLowerInvariant();
        return content.Contains('?') ||
               QuestionStarts.Any(prefix => lower.StartsWith(prefix, StringComparison.Ordinal)) ||
               ProblemHints.Any(hint => lower.Contains(hint, StringComparison.Ordinal));
    }

    private static bool LooksLikeContinuation(SocketUserMessage message, string previousQuestion)
    {
        var content = message.Content.Trim();
        if (content.Length is < 2 or > 250 ||
            previousQuestion.Length + content.Length + 1 > 450 ||
            message.Attachments.Count > 0 ||
            content.Contains("```", StringComparison.Ordinal) ||
            content.Count(static character => character == '\n') > 2)
        {
            return false;
        }

        var lower = content.ToLowerInvariant();
        return ContinuationStarts.Any(prefix => lower.StartsWith(prefix, StringComparison.Ordinal)) ||
               SerHints.Any(hint => lower.Contains(hint, StringComparison.Ordinal)) ||
               ProblemHints.Any(hint => lower.Contains(hint, StringComparison.Ordinal));
    }

    private static bool LooksPolish(string content)
    {
        var lower = content.ToLowerInvariant();
        return lower.Any(static character => "ąćęłńóśźż".Contains(character)) ||
               PolishQuestionStarts.Any(prefix => lower.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static void RemoveExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in PendingById)
        {
            if (pair.Value.ExpiresUtc <= now)
                PendingById.TryRemove(pair.Key, out _);
        }
    }

    private static readonly string[] QuestionStarts =
    [
        "jak ", "czy ", "co ", "czemu ", "dlaczego ", "gdzie ", "który ", "która ", "które ",
        "how ", "can ", "does ", "do ", "what ", "why ", "where ", "which ", "is ", "are "
    ];

    private static readonly string[] PolishQuestionStarts =
    [
        "jak ", "czy ", "co ", "czemu ", "dlaczego ", "gdzie ", "który ", "która ", "które "
    ];

    private static readonly string[] ContinuationStarts =
    [
        "with ", "using ", "and ", "but ", "also ", "for ", "where ", "when ", "that ",
        "z ", "używając ", "uzywajac ", "i ", "ale ", "też ", "tez ", "dla ", "gdzie ",
        "kiedy ", "który ", "ktory ", "żeby ", "zeby ", "wartość ", "wartosc "
    ];

    private static readonly string[] VagueQuestionStarts =
    [
        "can you help", "could you help", "would you help", "can someone help", "can anyone help",
        "please help", "help please", "help with", "need help", "i need help", "anyone help",
        "do you know whats wrong", "does anyone know whats wrong", "any idea whats wrong",
        "what is wrong", "whats wrong", "why is this not working", "why isnt this working",
        "why doesnt it work", "why does it not work", "why doesnt my", "why does my",
        "mozesz pomoc", "możesz pomóc", "czy mozesz pomoc", "czy możesz pomóc",
        "pomoz prosze", "pomóż proszę", "wiesz co jest nie tak", "co jest nie tak",
        "dlaczego to nie dziala", "dlaczego to nie działa"
    ];

    private static readonly string[] ContextDependentStarts =
    [
        "so ", "what about this", "what about that", "how about this", "how about that",
        "is this right", "is this wrong", "does this work", "will this work", "why does it fail",
        "and this", "about your answer", "you said", "the bot said",
        "a to", "a co z tym", "czy to jest dobrze", "czy to zadziala", "powiedziales"
    ];

    private static readonly string[] BareProblemPhrases =
    [
        "not working", "doesnt work", "does not work", "it fails", "has an error", "got an error",
        "nie dziala", "nie działa", "mam blad", "mam błąd", "jest problem"
    ];

    private static readonly string[] SerHints =
    [
        "ser ", "ser?", "skrypt", "script", "metod", "method", "event", "zdarzeni", "flag",
        "zmienn", "variable", "keyword", "słowo kluczowe", "labapi", "exiled", "scp:sl",
        "custom role", "customrole", "crole", "ucr", "rola", "role", "komend", "command",
        "gracz", "player", "plugin", "kod", "code", "jail", "heal", "lecz", "spawn", "property", "właściwo"
    ];

    private static readonly string[] ProblemHints =
    [
        "nie działa", "nie dziala", "nie odpala", "nie wykonuje", "wyrzuca błąd", "wyrzuca blad",
        "błąd", "blad", "error", "problem", "pomocy", "pomóż", "pomoz", "help", "not working",
        "doesn't work", "does not work", "fails", "failed"
    ];

    private static readonly string[] ComplexHints =
    [
        "cały projekt", "cały system", "pełny plugin", "architektur", "zaprojektuj", "zaimplementuj",
        "przepisz", "stack trace", "crash dump", "kilka błędów", "many errors", "whole project",
        "full plugin", "architecture", "implement", "rewrite", "database", "docker"
    ];

    private sealed class ChannelActivity
    {
        public object SyncRoot { get; } = new();
        public Queue<DateTimeOffset> HumanMessages { get; } = new();
        public DateTimeOffset LastHumanMessageUtc { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset LastSuggestionUtc { get; set; } = DateTimeOffset.MinValue;
        public ulong LastMessageId { get; set; }
        public int Generation { get; set; }
        public CandidateDraft? Draft { get; set; }
    }

    private sealed record CandidateDraft(
        ulong UserId,
        ulong RootMessageId,
        string Question,
        DateTimeOffset LastPartUtc);
}

internal sealed record PendingSuggestion(
    string Id,
    ulong UserId,
    ulong ChannelId,
    ulong GuildId,
    ulong MessageId,
    string Question,
    bool IsPolish,
    DateTimeOffset ExpiresUtc);
