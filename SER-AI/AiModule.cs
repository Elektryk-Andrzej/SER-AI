using System.Text;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using JetBrains.Annotations;
using SER.Code.Extensions;
using SER.Code.Helpers;
using SER.Code.MethodSystem;
using SER.Code.Plugin;
using SER.Code.Plugin.Commands.HelpSystem;
using SER.Code.ScriptSystem;

#pragma warning disable CS1998 // Async method lacks 'await' operators and will run synchronously

namespace SER_AI;

// 1. Define the Modal
// ReSharper disable once ClassNeverInstantiated.Global
public class AskModal : IModal
{
    public string Title { get; set; } = "Ask about SER";
    
    [ModalTextInput(
        "ask_prompt",
        TextInputStyle.Paragraph,
        "Enter your question here...",
        maxLength: 3000,
        minLength: 1
    )]
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    public string Question { get; set; } = string.Empty;
}

// public class AskModalAdv : AskModal
// {
//     [ModalTextInput(
//         "model",
//         TextInputStyle.Short,
//         "Enter model",
//         maxLength: 50
//     )]
//     public string? Model { get; set; }
// }

public sealed class AiModule : InteractionModuleBase<SocketInteractionContext>
{
    [SlashCommand("ask", "Open the SER assistant interface")]
    [IntegrationType(ApplicationIntegrationType.UserInstall, ApplicationIntegrationType.GuildInstall)]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm, InteractionContextType.PrivateChannel)]
    [UsedImplicitly]
    public async Task OpenAskModal()
    {
        try
        {
            if (!SerAiConfiguration.Current.IsAuthorized(Context.User.Id, Context.Guild?.Id))
            {
                await RespondAsync("This bot is not enabled for this server or user.", ephemeral: true);
                return;
            }

            await RespondWithModalAsync<AskModal>("ask_modal_input");
        }
        catch (Exception ex)
        {
            BotLog.Error("Discord.AskModal", ex);
        }
    }
    
    /*[SlashCommand("askadv", "Open the SER assistant interface with advanced options")]
    [IntegrationType(ApplicationIntegrationType.UserInstall)]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm, InteractionContextType.PrivateChannel)]
    [UsedImplicitly]
    public async Task OpenAskModalAdv()
    {
        await RespondWithModalAsync<AskModalAdv>("ask_modal_input_adv");
    }

    [ModalInteraction("ask_modal_input_adv")]
    [UsedImplicitly]
    public async Task HandleAdvModalSubmit(AskModalAdv modal)
    {
        await HandleModalSubmit(modal);
    }*/
    
    [ModalInteraction("ask_modal_input")]
    [UsedImplicitly]
    public async Task HandleModalSubmit(AskModal modal)
    {
        if (modal == null)
        {
            BotLog.Error("Discord.AskModal", "Modal payload was null.");
            return;
        }

        var configuration = SerAiConfiguration.Current;
        if (!configuration.IsAuthorized(Context.User.Id, Context.Guild?.Id))
        {
            await RespondAsync("This bot is not enabled for this server or user.", ephemeral: true);
            return;
        }

        var question = modal.Question.Trim();
        if (question.Length == 0)
        {
            await RespondAsync("Question cannot be empty.", ephemeral: true);
            return;
        }

        if (question.Length > configuration.MaxQuestionCharacters)
        {
            await RespondAsync($"Question is too long. The limit is {configuration.MaxQuestionCharacters} characters.", ephemeral: true);
            return;
        }

        BotLog.Info(
            "Discord.AI.Question",
            $"guild={Context.Guild?.Id.ToString() ?? "dm"} channel={Context.Channel.Id} user={Context.User.Id}\n{question}");

        var isLimitExempt = DiscordAiUsageStore.IsLimitExempt(Context.User);
        var session = DiscordConversationStore.GetOrCreate(
            Context.User.Id,
            Context.Channel.Id,
            configuration.IsOwner(Context.User.Id));

        if (!session.Gate.Wait(0))
        {
            await RespondAsync("Your previous request is still being processed. Please wait for it to finish.", ephemeral: true);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var elapsed = now - session.LastRequestUtc;
        if (elapsed < DiscordConversationStore.RequestCooldown)
        {
            session.Gate.Release();
            var waitSeconds = Math.Max(1, (int)Math.Ceiling((DiscordConversationStore.RequestCooldown - elapsed).TotalSeconds));
            await RespondAsync($"Please wait {waitSeconds} seconds before sending another request.", ephemeral: true);
            return;
        }

        if (session.Turns >= DiscordConversationStore.MaxTurns)
        {
            session.Gate.Release();
            await RespondAsync($"This conversation reached its {DiscordConversationStore.MaxTurns}-turn limit. Use `/ser-reset` to start a new one.", ephemeral: true);
            return;
        }

        if (!await DiscordConversationStore.GlobalRequestGate.WaitAsync(0))
        {
            session.Gate.Release();
            await RespondAsync("The public AI queue is currently full. Please try again in a moment.", ephemeral: true);
            return;
        }

        if (!DiscordAiUsageStore.CanBeginRequest(Context.User.Id, isLimitExempt, out var usage))
        {
            DiscordConversationStore.GlobalRequestGate.Release();
            session.Gate.Release();
            var resetUtc = DiscordAiUsageStore.GetResetUtc(usage.ReachedLimit);
            var period = usage.ReachedLimit.ToString().ToLowerInvariant();
            var limitEmbed = new EmbedBuilder()
                .WithTitle($"{char.ToUpperInvariant(period[0])}{period[1..]} usage limit reached")
                .WithDescription(
                    $"You cannot start another AI request until this limit resets " +
                    $"<t:{resetUtc.ToUnixTimeSeconds()}:R>.")
                .AddField("Your allowance", DiscordAiUsageStore.FormatAllowanceDisplay(usage))
                .WithColor(new Color(237, 66, 69))
                .Build();
            await RespondAsync(embed: limitEmbed, ephemeral: true);
            return;
        }

        var lastStatusUpdateUtc = DateTime.MinValue;
        var deferred = false;

        try
        {
            await DeferAsync();
            deferred = true;
            session.LastRequestUtc = now;
            session.LastActivityUtc = now;
            var aiResponse = await session.AiService.ProcessMessageAsync(question, async status =>
            {
                BotLog.Info("Discord.AI.Status", $"channel={Context.Channel.Id} user={Context.User.Id}: {status}");
                await UpdateStatusAsync(status);
            });
            var content = aiResponse.Content;
            session.Turns++;
            session.LastActivityUtc = DateTimeOffset.UtcNow;
            usage = DiscordAiUsageStore.RecordUsage(Context.User.Id, aiResponse.Usage, isLimitExempt);

            if (content == "INVALID")
            {
                await UpdateStatusAsync("Your question does not seem to be related to SER.", false);
                return;
            }

            BotLog.Info(
                "Discord.AI.Answer",
                $"guild={Context.Guild?.Id.ToString() ?? "dm"} channel={Context.Channel.Id} user={Context.User.Id} model={configuration.AiModel} usage={DiscordAiUsageStore.FormatAllowance(usage)}\n{content}");

            if (content.Length > configuration.MaxResponseCharacters)
            {
                content = content[..configuration.MaxResponseCharacters].TrimEnd() +
                          "\n\n[Response truncated to stay within the public bot limit.]";
            }

            await ModifyOriginalResponseAsync(m => m.Content = "Final answer below.");

            var currentBatch = new List<Embed>();
            int currentBatchSize = 0;
            const int maxTotalEmbedSize = 6000;
            const int maxEmbedCount = 10;

            var embeds = BuildEmbedsFromContent(content, aiResponse.HasAutomaticallyVerifiedSerCode).ToList();
            foreach (var embed in embeds)
            {
                int embedLength = (embed.Description?.Length ?? 0) +
                                  embed.Fields.Sum(f => f.Name.Length + f.Value.Length) +
                                  (embed.Title?.Length ?? 0) +
                                  (embed.Footer?.Text.Length ?? 0) +
                                  (embed.Author?.Name.Length ?? 0);

                if (currentBatch.Count >= maxEmbedCount || (currentBatchSize + embedLength) > maxTotalEmbedSize)
                {
                    if (currentBatch.Count > 0)
                    {
                        await Context.Channel.SendMessageAsync(
                            embeds: [.. currentBatch],
                            allowedMentions: AllowedMentions.None);
                        currentBatch.Clear();
                        currentBatchSize = 0;
                    }
                }

                currentBatch.Add(embed);
                currentBatchSize += embedLength;
            }

            if (currentBatch.Count > 0)
            {
                await Context.Channel.SendMessageAsync(
                    embeds: [.. currentBatch],
                    components: BuildSessionComponents(),
                    allowedMentions: AllowedMentions.None);
            }
        }
        catch (Exception ex)
        {
            BotLog.Error("Discord.AI.Request", ex);
            if (deferred)
                await UpdateStatusAsync("The request could not be completed. Check the bot log for details.", false);
        }
        finally
        {
            DiscordConversationStore.GlobalRequestGate.Release();
            session.Gate.Release();
        }

        async Task UpdateStatusAsync(string text, bool addTimeStamp = true)
        {
            var now = DateTime.UtcNow;
            if (now - lastStatusUpdateUtc < TimeSpan.FromSeconds(1))
                return;

            lastStatusUpdateUtc = now;
            if (addTimeStamp)
            {
                text = $"{text} | <t:{(int)DateTime.UtcNow.Subtract(new DateTime(1970, 1, 1)).TotalSeconds}:R>";
            }
                
            await ModifyOriginalResponseAsync(m => m.Content = text);
        }
    }
    
    private IEnumerable<Embed> BuildEmbedsFromContent(
        string content,
        bool hasAutomaticallyVerifiedSerCode = false)
    {
        const int embedDescriptionLimit = 2000;

        if (string.IsNullOrWhiteSpace(content))
            yield break;

        var sbText = new StringBuilder();
        var sbCode = new StringBuilder();

        bool inSerCodeBlock = false;
        bool inRegularCodeBlock = false;
        bool currentCodeBlockIsAutomaticallyVerified = false;
        bool authorAdded = false;

        Embed BuildAnswerEmbed(string description, Color color, string? footer = null)
        {
            var builder = new EmbedBuilder()
                .WithDescription(description)
                .WithColor(color);

            if (!string.IsNullOrWhiteSpace(footer))
                builder.WithFooter(footer);

            if (!authorAdded)
            {
                builder.WithAuthor(new EmbedAuthorBuilder
                {
                    Name = $"Answering {Context.User.GlobalName}",
                    IconUrl = Context.User.GetAvatarUrl() ?? Context.User.GetDefaultAvatarUrl()
                });
                authorAdded = true;
            }

            return builder.Build();
        }

        IEnumerable<Embed> FlushTextEmbed()
        {
            var text = sbText.ToString().Trim();
            sbText.Clear();

            if (string.IsNullOrWhiteSpace(text))
                yield break;

            foreach (var chunk in SplitForEmbedDescription(text, embedDescriptionLimit))
            {
                yield return BuildAnswerEmbed(chunk, new Color(88, 101, 242));
            }
        }

        IEnumerable<Embed> FlushCodeEmbed()
        {
            var code = sbCode.ToString().TrimEnd();
            sbCode.Clear();
            var footer = currentCodeBlockIsAutomaticallyVerified
                ? "This SER snippet is syntactically correct"
                : null;
            currentCodeBlockIsAutomaticallyVerified = false;

            if (string.IsNullOrWhiteSpace(code))
                yield break;

            // Ensure it's a fenced code block in the embed.
            // If the model already produced fences, keep as-is.
            var fenced = code.Contains("```", StringComparison.Ordinal)
                ? code
                : $"```\n{code}```";

            foreach (var chunk in SplitFencedCodeForEmbed(fenced, embedDescriptionLimit))
            {
                yield return BuildAnswerEmbed(chunk, new Color(87, 242, 135), footer);
            }
        }
        
        // We parse line-by-line to:
        // 1) split on '---' (as Discord markdown doesn't support it),
        // 2) isolate only SER code blocks into their own embed,
        // 3) keep every other fenced code block inside the normal answer embed.
        var lines = content.Replace("\r\n", "\n").Split('\n');
        foreach (var line in lines)
        {
            if (inSerCodeBlock)
            {
                sbCode.AppendLine(line);

                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    // Closing fence
                    inSerCodeBlock = false;
                    foreach (var e in FlushCodeEmbed()) yield return e;
                }

                continue;
            }

            if (inRegularCodeBlock)
            {
                sbText.AppendLine(line);

                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                    inRegularCodeBlock = false;

                continue;
            }

            // If '---' is used, split into 2 embeds (treat as separator).
            if (line.Trim() == "---")
            {
                foreach (var e in FlushTextEmbed()) yield return e;
                continue;
            }

            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (line.Trim()[3..].Trim().Equals("ser", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var e in FlushTextEmbed()) yield return e;

                    inSerCodeBlock = true;
                    currentCodeBlockIsAutomaticallyVerified = hasAutomaticallyVerifiedSerCode;
                    sbCode.AppendLine(line);
                }
                else
                {
                    inRegularCodeBlock = true;
                    sbText.AppendLine(line);
                }

                continue;
            }

            sbText.AppendLine(line);
        }

        if (inSerCodeBlock)
        {
            // If the assistant forgot to close the fence, close it so we don't leak formatting.
            currentCodeBlockIsAutomaticallyVerified = false;
            sbCode.Append("```");
            foreach (var e in FlushCodeEmbed()) yield return e;
        }

        if (inRegularCodeBlock)
        {
            // Keep incomplete non-SER blocks safe inside the normal answer embed too.
            sbText.Append("```");
        }

        foreach (var e in FlushTextEmbed()) yield return e;
        
        yield return new EmbedBuilder()
            .WithDescription(
                $"- SER AI can make mistakes.\n" +
                $"- Use only for simple questions.\n" +
                $"- Running on SER version {typeof(MainPlugin).CreateInstance<MainPlugin>().Version.ToString(3)}.")
            .WithColor(new Color(250, 177, 87))
            .WithFooter("SER AI", "https://cdn.discordapp.com/avatars/1137291666445840535/00c0f57b0affaf9a0f5a1877444e098e.webp")
            .Build();
    }

    private static IEnumerable<string> SplitForEmbedDescription(string text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text))
            yield break;

        int idx = 0;
        text = text.Trim();

        while (idx < text.Length)
        {
            int remaining = text.Length - idx;
            if (remaining <= limit)
            {
                yield return text[idx..];
                yield break;
            }
            
            int end = idx + limit;

            // Prefer splitting on paragraph/newline boundaries.
            int split = text.LastIndexOf("\n\n", end, limit, StringComparison.Ordinal);
            if (split <= idx)
                split = text.LastIndexOf('\n', end, limit);
            if (split <= idx)
                split = text.LastIndexOf(' ', end, limit);
            if (split <= idx)
                split = end;

            var chunk = text.Substring(idx, split - idx).TrimEnd();
            if (!string.IsNullOrWhiteSpace(chunk))
                yield return chunk;

            idx = split;

            while (idx < text.Length && char.IsWhiteSpace(text[idx]))
                idx++;
        }
    }

    private static IEnumerable<string> SplitFencedCodeForEmbed(string fenced, int limit)
    {
        // Try to preserve the first fence line (```lang) for each chunk.
        // Minimal, robust approach: if too long, split the *inside* of the fence.
        if (string.IsNullOrWhiteSpace(fenced))
            yield break;

        fenced = fenced.Replace("\r\n", "\n");

        // If it already fits, return as-is.
        if (fenced.Length <= limit)
        {
            yield return fenced;
            yield break;
        }

        // Extract opening fence line if present.
        string openFence;
        string body;
        const string fence = "```";

        if (fenced.StartsWith(fence, StringComparison.Ordinal))
        {
            var firstNewline = fenced.IndexOf('\n');
            if (firstNewline == -1)
            {
                // Degenerate case: just split raw.
                foreach (var c in SplitForEmbedDescription(fenced, limit)) yield return c;
                yield break;
            }

            openFence = fenced[..firstNewline].TrimEnd();
            body = fenced[(firstNewline + 1)..];

            // Remove the last closing fence if present.
            var lastFenceIdx = body.LastIndexOf(fence, StringComparison.Ordinal);
            if (lastFenceIdx >= 0)
                body = body[..lastFenceIdx];

            body = body.Trim('\n');
        }
        else
        {
            openFence = "```";
            body = fenced;
        }

        // Now split body so that: openFence + "\n" + chunk + "\n```" <= limit
        var overhead = openFence.Length + 1 + 1 + fence.Length; // rough: openFence + \n + \n + ```
        var bodyLimit = Math.Max(64, limit - overhead);

        foreach (var chunk in SplitForEmbedDescription(body, bodyLimit))
        {
            yield return $"{openFence}\n{chunk}\n```";
        }
    }
    [SlashCommand("ser-reset", "Clear your SER AI conversation in this channel")]
    [IntegrationType(ApplicationIntegrationType.UserInstall, ApplicationIntegrationType.GuildInstall)]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm, InteractionContextType.PrivateChannel)]
    [UsedImplicitly]
    public async Task ResetSession()
    {
        if (!SerAiConfiguration.Current.IsAuthorized(Context.User.Id, Context.Guild?.Id))
        {
            await RespondAsync("This bot is not enabled for this server or user.", ephemeral: true);
            return;
        }

        DiscordConversationStore.Reset(Context.User.Id, Context.Channel.Id);
        await RespondAsync("Your SER AI conversation was cleared.", ephemeral: true);
    }

    [SlashCommand("ser-session", "Show the current SER AI conversation status")]
    [IntegrationType(ApplicationIntegrationType.UserInstall, ApplicationIntegrationType.GuildInstall)]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm, InteractionContextType.PrivateChannel)]
    [UsedImplicitly]
    public async Task SessionStatus()
    {
        if (!SerAiConfiguration.Current.IsAuthorized(Context.User.Id, Context.Guild?.Id))
        {
            await RespondAsync("This bot is not enabled for this server or user.", ephemeral: true);
            return;
        }

        if (!DiscordConversationStore.TryGet(Context.User.Id, Context.Channel.Id, out var session) || session is null)
        {
            await RespondAsync("No active conversation. Use `/ask` to start one.", ephemeral: true);
            return;
        }

        var usage = DiscordAiUsageStore.GetSnapshot(
            Context.User.Id,
            DiscordAiUsageStore.IsLimitExempt(Context.User));
        var statusEmbed = new EmbedBuilder()
            .WithTitle("SER AI session")
            .WithDescription(
                $"**Conversation:** {session.Turns}/{DiscordConversationStore.MaxTurns} turns\n" +
                $"**Messages retained:** {session.AiService.MessageCount}\n" +
                $"**Model:** `{SerAiConfiguration.Current.AiModel}`\n" +
                $"**Last activity:** <t:{session.LastActivityUtc.ToUnixTimeSeconds()}:R>")
            .AddField("Usage limits", DiscordAiUsageStore.FormatAllowanceDisplay(usage))
            .WithColor(new Color(88, 101, 242))
            .Build();
        await RespondAsync(embed: statusEmbed, ephemeral: true);
    }

    [SlashCommand("ser-log-status", "Test file logging and show the active log path (owner only)")]
    [IntegrationType(ApplicationIntegrationType.UserInstall, ApplicationIntegrationType.GuildInstall)]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm, InteractionContextType.PrivateChannel)]
    [UsedImplicitly]
    public async Task LogStatus()
    {
        if (!SerAiConfiguration.Current.IsOwner(Context.User.Id))
        {
            BotLog.Warning("Discord.LogStatus", $"Denied for user={Context.User.Id}");
            await RespondAsync("This diagnostic command is available only to an ID in OwnerUserIds.", ephemeral: true);
            return;
        }

        var status = BotLog.ProbeAndGetStatus();
        BotLog.Info("Discord.LogStatus", $"Requested by user={Context.User.Id}\n{status}");
        await RespondAsync($"```text\n{status}\n```", ephemeral: true);
    }

    [SlashCommand("ser-knowledge-status", "Show grounded knowledge source and cache status (owner only)")]
    [IntegrationType(ApplicationIntegrationType.UserInstall, ApplicationIntegrationType.GuildInstall)]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm, InteractionContextType.PrivateChannel)]
    [UsedImplicitly]
    public async Task KnowledgeStatus()
    {
        if (!SerAiConfiguration.Current.IsOwner(Context.User.Id))
        {
            await RespondAsync("This diagnostic command is available only to an ID in OwnerUserIds.", ephemeral: true);
            return;
        }

        var status = string.Join(
            '\n',
            SerDocumentationStore.GetStatus(),
            LabApiKnowledgeStore.GetStatus(),
            ScpSlWikiKnowledgeStore.GetStatus());
        await RespondAsync($"```text\n{status}\n```", ephemeral: true);
    }

    [SlashCommand("ser-knowledge-refresh", "Refresh the official generated SER documentation cache (owner only)")]
    [IntegrationType(ApplicationIntegrationType.UserInstall, ApplicationIntegrationType.GuildInstall)]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm, InteractionContextType.PrivateChannel)]
    [UsedImplicitly]
    public async Task RefreshKnowledge()
    {
        if (!SerAiConfiguration.Current.IsOwner(Context.User.Id))
        {
            await RespondAsync("This command is available only to an ID in OwnerUserIds.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        try
        {
            await SerDocumentationStore.ForceRefreshAsync();
            await ModifyOriginalResponseAsync(properties => properties.Content = SerDocumentationStore.GetStatus());
        }
        catch (Exception exception)
        {
            BotLog.Error("Discord.KnowledgeRefresh", exception);
            await ModifyOriginalResponseAsync(properties => properties.Content =
                "The refresh failed and any previous cache was retained. Check the bot log for details.");
        }
    }

    [SlashCommand("ser-tutorial-pull", "Pull one official SER documentation page into the local cache (owner only)")]
    [IntegrationType(ApplicationIntegrationType.UserInstall, ApplicationIntegrationType.GuildInstall)]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm, InteractionContextType.PrivateChannel)]
    [UsedImplicitly]
    public async Task PullTutorial(
        [Summary(description: "Documentation title, slug, or official SER documentation URL")]
        string tutorial)
    {
        if (!SerAiConfiguration.Current.IsOwner(Context.User.Id))
        {
            await RespondAsync("This command is available only to an ID in OwnerUserIds.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var result = await SerDocumentationStore.PullTutorialAsync(tutorial);
        await ModifyOriginalResponseAsync(properties => properties.Content = result);
    }

    [ComponentInteraction("ser-ask-again")]
    [UsedImplicitly]
    public async Task AskAgain()
    {
        if (!SerAiConfiguration.Current.IsAuthorized(Context.User.Id, Context.Guild?.Id))
        {
            await RespondAsync("This bot is not enabled for this server or user.", ephemeral: true);
            return;
        }

        await RespondWithModalAsync<AskModal>("ask_modal_input");
    }

    [ComponentInteraction("ser-auto-answer:*")]
    [UsedImplicitly]
    public async Task GenerateAutomaticSuggestionAnswer(string suggestionId)
    {
        if (!AutomaticQuestionSuggestions.TryClaim(
                suggestionId,
                Context.User.Id,
                Context.Channel.Id,
                out var suggestion))
        {
            await RespondAsync("This suggestion expired, was already used, or belongs to another user.", ephemeral: true);
            return;
        }

        if (!SerAiConfiguration.Current.IsAuthorized(Context.User.Id, Context.Guild?.Id))
        {
            await RespondAsync("This bot is not enabled for this server or user.", ephemeral: true);
            return;
        }

        var cautiousPrompt = suggestion.IsPolish
            ? $"""
              To pytanie zostało automatycznie wykryte jako potencjalnie prosty problem SER. Odpowiedz krótko i ostrożnie. Nie zakładaj, że rozumiesz brakujący kontekst; jeśli odpowiedź zależy od wersji, konfiguracji albo dodatkowego kodu, powiedz to wyraźnie i poproś o potrzebne informacje. Nie przedstawiaj przypuszczeń jako faktów.

              Pytanie użytkownika:
              {suggestion.Question}
              """
            : $"""
              This question was automatically detected as a potentially simple SER problem. Answer briefly and cautiously. Do not assume missing context; if the answer depends on a version, configuration, or additional code, say so explicitly and ask for the needed information. Do not present guesses as facts.

              User question:
              {suggestion.Question}
              """;

        BotLog.Info(
            "AutoSuggestion.Generate",
            $"id={suggestionId} guild={suggestion.GuildId} channel={suggestion.ChannelId} user={suggestion.UserId}\n{suggestion.Question}");

        await HandleModalSubmit(new AskModal { Question = cautiousPrompt });

        try
        {
            void UpdateSuggestionMessage(MessageProperties properties)
            {
                properties.Content = suggestion.IsPolish
                    ? "Ostrożna automatyczna odpowiedź została wygenerowana poniżej."
                    : "A cautious automatic answer was generated below.";
                properties.Components = new ComponentBuilder().Build();
            }

            if (Context.Interaction is SocketMessageComponent component)
                await component.Message.ModifyAsync(UpdateSuggestionMessage);
            else
                await ModifyOriginalResponseAsync(UpdateSuggestionMessage);
        }
        catch (Exception exception)
        {
            BotLog.Error("AutoSuggestion.UpdateMessage", exception);
        }
    }

    [ComponentInteraction("ser-auto-dismiss:*")]
    [UsedImplicitly]
    public async Task DismissAutomaticSuggestion(string suggestionId)
    {
        if (!AutomaticQuestionSuggestions.TryDismiss(suggestionId, Context.User.Id, Context.Channel.Id))
        {
            await RespondAsync("This suggestion expired, was already used, or belongs to another user.", ephemeral: true);
            return;
        }

        if (Context.Interaction is SocketMessageComponent component)
        {
            await component.UpdateAsync(properties =>
            {
                properties.Content = "Suggestion dismissed.";
                properties.Components = new ComponentBuilder().Build();
            });
            return;
        }

        await RespondAsync("Suggestion dismissed.", ephemeral: true);
    }

    [ComponentInteraction("ser-reset-session")]
    [UsedImplicitly]
    public async Task ResetSessionButton()
    {
        DiscordConversationStore.Reset(Context.User.Id, Context.Channel.Id);
        await RespondAsync("Your SER AI conversation was cleared.", ephemeral: true);
    }

    private MessageComponent BuildSessionComponents() => new ComponentBuilder()
        .WithButton("Ask again", "ser-ask-again", ButtonStyle.Primary)
        .WithButton("Reset session", "ser-reset-session", ButtonStyle.Secondary)
        .Build();
}

// Your logic remains the same, just remove the tryAGI attributes
public static class DocumentationTools
{
    private static readonly string[] CRoleMethods =
    [
        "CRole.Register",
        "CRole.CreateChanceSpawnSystem",
        "CRole.CreateProceduralSpawnSystem"
    ];

    public static string GetCRoleHelp()
    {
        var sections = new List<string>(CRoleMethods.Length);
        foreach (var method in CRoleMethods)
        {
            DocsProvider.GetGeneralOutput(
                new ArraySegment<string>([method]), 
                new SerAiSender(),
                out var response
            );
            sections.Add(response);
        }

        return string.Join("\n\n", sections);
    }

    public static string GetExternalFrameworkMethods()
    {
        return MethodIndex.FrameworkDependentMethods.Select(kvp =>
            $"""
             -- {kvp.Key.ToString()} framework methods --
             {kvp.Value.Select(m => $"> {m.Name}").JoinStrings("\n")}
             """)
            .JoinStrings("\n\n");
    }
    
    public static string LanguageSpecification()
    {
        return SerLanguageSpecification.LoadRequired();
    }
    
    public static async Task<string> ScriptVerification(string content)
    {
        return (await ScriptVerificationQueue.VerifyAsync(content)).Result;
    }

    internal static Task<string> VerifyScriptCoreAsync(string content)
    {
        BotLog.Info("ScriptVerification", $"Verifying script:\n{content}");
        try
        {
            if (Script.VerifyForExternalTool(content) is { } error)
            {
                BotLog.Warning("ScriptVerification", error);
                return Task.FromResult(error);
            }

            BotLog.Info("ScriptVerification", "Script verified successfully.");
            return Task.FromResult("Script verified successfully.");
        }
        catch (Exception e)
        {
            BotLog.Error("ScriptVerification", e);
            return Task.FromResult("Script verification failed due to external factors.");
        }
    }

    public static string GetExamples()
    {
        var examples = ExampleHandler.GetAllExamples();

        StringBuilder sb = new();
        foreach (var (name, content) in examples)
        {
            sb.AppendLine($"--- start of script {name} ---");
            sb.AppendLine(content);
            sb.AppendLine($"--- end of script {name} ---");
            sb.AppendLine();
        }
        
        return sb.ToString();
    }
}
