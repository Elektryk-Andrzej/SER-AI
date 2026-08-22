using Xunit;

namespace SER_AI.Tests;

public sealed class SerDocumentationStoreTests
{
    private static readonly Uri DocumentationBase =
        new("https://scriptedevents.github.io/ScriptedEventsReloaded/");

    [Fact]
    public void IndexDiscoveryKeepsOnlySameSiteMarkdownPages()
    {
        const string index = """
            - [Full corpus](https://scriptedevents.github.io/ScriptedEventsReloaded/llms-full.txt)
            - [Truth table](https://scriptedevents.github.io/ScriptedEventsReloaded/data/ser-truth-table.json)
            - [Tutorial](https://scriptedevents.github.io/ScriptedEventsReloaded/llms/tutorial/hot-potato.md)
            - [Duplicate](https://scriptedevents.github.io/ScriptedEventsReloaded/llms/tutorial/hot-potato.md)
            - [Outside](https://example.com/llms/unsafe.md)
            """;

        var links = SerDocumentationStore.DiscoverDocumentationLinks(DocumentationBase, index, 1_000);

        var link = Assert.Single(links);
        Assert.Equal("Tutorial", link.Title);
        Assert.EndsWith("/llms/tutorial/hot-potato.md", link.MarkdownUrl, StringComparison.Ordinal);
        Assert.Equal(link.MarkdownUrl, link.CanonicalUrl);
    }

    [Fact]
    public void PublishedRoutesMapToMachineReadableMarkdown()
    {
        var link = SerDocumentationStore.TryMapPublishedRouteToMarkdown(
            DocumentationBase,
            new Uri("https://scriptedevents.github.io/ScriptedEventsReloaded/tutorial/hot-potato/"));

        Assert.NotNull(link);
        Assert.Equal(
            "https://scriptedevents.github.io/ScriptedEventsReloaded/llms/tutorial/hot-potato.md",
            link.MarkdownUrl);
    }

    [Fact]
    public void DocumentationDefaultsTargetGeneratedCorpus()
    {
        var configuration = new SerAiConfiguration();

        Assert.Equal(DocumentationBase.ToString(), configuration.SerDocumentationUrl);
        Assert.Equal(1_000, configuration.SerDocumentationMaxPages);
    }

    [Fact]
    public void RetiredOfficialGitBookUrlMigratesWithoutChangingCustomSources()
    {
        var retired = new SerAiConfiguration
        {
            SerDocumentationUrl = "https://scriptedeventsreloaded.gitbook.io/docs/"
        };
        retired.ValidateKnowledgeSettings();
        Assert.Equal(SerAiConfiguration.DefaultSerDocumentationUrl, retired.SerDocumentationUrl);

        var custom = new SerAiConfiguration
        {
            SerDocumentationUrl = "https://docs.example.test/ser/"
        };
        custom.ValidateKnowledgeSettings();
        Assert.Equal("https://docs.example.test/ser/", custom.SerDocumentationUrl);
    }
}
