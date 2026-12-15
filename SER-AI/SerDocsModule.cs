using System.Text.RegularExpressions;
using Discord;
using Discord.Interactions;
using JetBrains.Annotations;
using SER.Code.Plugin;
using SER.Code.Plugin.Commands.HelpSystem;

namespace SER_AI;

/// <summary>Direct Discord access to the authoritative help bundled with the installed SER version.</summary>
public sealed partial class SerDocsModule : InteractionModuleBase<SocketInteractionContext>
{
    private const int EmbedDescriptionLimit = 3_800;
    private const int MaxEmbedPages = 8;
    private static readonly Color DocumentationColor = new(88, 101, 242);

    [SlashCommand("ser-docs", "Look up a method, event, enum, keyword, flag, or other SER symbol")]
    [IntegrationType(ApplicationIntegrationType.UserInstall, ApplicationIntegrationType.GuildInstall)]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm, InteractionContextType.PrivateChannel)]
    [UsedImplicitly]
    public async Task Lookup(
        [Summary(description: "A SER symbol or help topic, for example Player.Kill or events")]
        string query)
    {
        if (!SerAiConfiguration.Current.IsAuthorized(Context.User.Id, Context.Guild?.Id))
        {
            await RespondAsync("This bot is not enabled for this server or user.", ephemeral: true);
            return;
        }

        query = query.Trim();
        if (query.Length == 0)
        {
            await RespondAsync("Enter a SER method, event, enum, keyword, flag, or other help topic.", ephemeral: true);
            return;
        }

        if (query.Length > 200)
        {
            await RespondAsync("The documentation query must be 200 characters or fewer.", ephemeral: true);
            return;
        }

        await DeferAsync();
        BotLog.Info(
            "Discord.SerDocs.Query",
            $"guild={Context.Guild?.Id.ToString() ?? "dm"} channel={Context.Channel.Id} user={Context.User.Id} query={query}");

        try
        {
            DocsProvider.GetGeneralOutput(
                new ArraySegment<string>(query.Split(' ', StringSplitOptions.RemoveEmptyEntries)),
                new SerAiSender(),
                out var response);

            var pages = BuildPages(response).ToList();
            var wasTruncated = pages.Count > MaxEmbedPages;
            if (wasTruncated)
                pages = pages.Take(MaxEmbedPages).ToList();

            if (pages.Count == 0)
            {
                await ModifyOriginalResponseAsync(properties =>
                {
                    properties.Content = null;
                    properties.Embed = BuildNotFoundEmbed(query);
                    properties.Components = BuildDocumentationLink();
                });
                return;
            }

            var version = GetSerVersion();
            var embeds = pages
                .Select((page, index) => BuildResultEmbed(
                    query,
                    page,
                    index + 1,
                    pages.Count,
                    version,
                    wasTruncated && index == pages.Count - 1))
                .ToList();

            await ModifyOriginalResponseAsync(properties =>
            {
                properties.Content = null;
                properties.Embed = embeds[0];
                properties.Components = BuildDocumentationLink();
            });

            foreach (var embed in embeds.Skip(1))
                await FollowupAsync(embed: embed, allowedMentions: AllowedMentions.None);

            BotLog.Info(
                "Discord.SerDocs.Result",
                $"user={Context.User.Id} query={query} characters={response?.Length ?? 0} pages={embeds.Count} truncated={wasTruncated}");
        }
        catch (Exception exception)
        {
            BotLog.Error("Discord.SerDocs", exception);
            await ModifyOriginalResponseAsync(properties =>
            {
                properties.Content = null;
                properties.Embed = new EmbedBuilder()
                    .WithTitle("SER documentation lookup failed")
                    .WithDescription("The installed SER help provider could not complete this lookup. Please try again later.")
                    .WithColor(new Color(237, 66, 69))
                    .Build();
            });
        }
    }

    internal static IEnumerable<string> BuildPages(string? response)
    {
        var remaining = Normalize(response);
        while (remaining.Length > 0)
        {
            if (remaining.Length <= EmbedDescriptionLimit)
            {
                yield return remaining;
                yield break;
            }

            var splitAt = FindSplitPoint(remaining, EmbedDescriptionLimit);
            yield return remaining[..splitAt].TrimEnd();
            remaining = remaining[splitAt..].TrimStart();
        }
    }

    private static string Normalize(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
            return string.Empty;

        var normalized = response.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        normalized = ColorTagRegex().Replace(normalized, string.Empty);
        normalized = SimpleRichTextTagRegex().Replace(normalized, match =>
            match.Groups[1].Success || match.Groups[3].Success ? "**" : "*");
        return normalized;
    }

    private static int FindSplitPoint(string value, int limit)
    {
        var minimumUsefulSplit = limit / 2;
        var paragraph = value.LastIndexOf("\n\n", limit - 2, StringComparison.Ordinal);
        if (paragraph >= minimumUsefulSplit)
            return paragraph + 2;

        var line = value.LastIndexOf('\n', limit - 1);
        if (line >= minimumUsefulSplit)
            return line + 1;

        var space = value.LastIndexOf(' ', limit - 1);
        return space >= minimumUsefulSplit ? space + 1 : limit;
    }

    private static Embed BuildResultEmbed(
        string query,
        string description,
        int page,
        int pageCount,
        string version,
        bool wasTruncated)
    {
        var footer = $"Installed SER {version} • Page {page}/{pageCount}";
        if (wasTruncated)
            footer += " • Additional output omitted";

        return new EmbedBuilder()
            .WithAuthor("SER Documentation")
            .WithTitle(Truncate(query, 240))
            .WithDescription(description)
            .WithColor(DocumentationColor)
            .WithFooter(footer)
            .Build();
    }

    private static Embed BuildNotFoundEmbed(string query) => new EmbedBuilder()
        .WithAuthor("SER Documentation")
        .WithTitle("No documentation found")
        .WithDescription(
            $"SER returned no help for **{EscapeMarkdown(Truncate(query, 180))}**. " +
            "Check the spelling or try a broader topic such as `methods`, `events`, `keywords`, `enums`, `variables`, or `flags`.")
        .WithColor(new Color(250, 177, 87))
        .WithFooter($"Installed SER {GetSerVersion()}")
        .Build();

    private static MessageComponent BuildDocumentationLink() => new ComponentBuilder()
        .WithButton(
            "Open official SER docs",
            style: ButtonStyle.Link,
            url: SerAiConfiguration.Current.SerDocumentationUrl)
        .Build();

    private static string GetSerVersion() =>
        typeof(MainPlugin).Assembly.GetName().Version?.ToString(4) ?? "unknown";

    private static string Truncate(string value, int limit) =>
        value.Length <= limit ? value : value[..(limit - 1)].TrimEnd() + "…";

    private static string EscapeMarkdown(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("*", "\\*", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal)
        .Replace("`", "\\`", StringComparison.Ordinal)
        .Replace("~", "\\~", StringComparison.Ordinal);

    [GeneratedRegex(@"</?color(?:=[^>]+)?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ColorTagRegex();

    [GeneratedRegex(@"<(?:/(?:(b)|(i))|(?:(b)|(i)))>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SimpleRichTextTagRegex();
}
