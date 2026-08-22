using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Xunit;

namespace SER_AI.Tests;

public sealed class FreeSpecialistServiceTests
{
    [Fact]
    public async Task DebuggingScoutReceivesOnlyIsolatedBoundedMessages()
    {
        var client = new RecordingChatClient((_, _, _) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "FINDINGS\nUseful clue"))
            {
                ModelId = "example/free-model"
            }));
        var configuration = CreateConfiguration();
        var service = new FreeSpecialistService(client, configuration);
        var oversizedTask = "error " + new string('x', FreeSpecialistService.MaxTaskCharacters + 500);

        var result = await service.ConsultAsync(FreeSpecialistKind.Debugging, oversizedTask);

        Assert.Contains("Useful clue", result);
        Assert.Equal(2, client.Messages.Count);
        Assert.Equal(ChatRole.System, client.Messages[0].Role);
        Assert.Equal(ChatRole.User, client.Messages[1].Role);
        Assert.DoesNotContain("conversation history", client.Messages[1].Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(client.Messages[1].Text.Length < FreeSpecialistService.MaxTaskCharacters + 2_000);
        Assert.Empty(client.Options.Tools ?? []);
        Assert.Equal(500, client.Options.MaxOutputTokens);
    }

    [Fact]
    public async Task ProviderFailureReturnsNonThrowingUnavailableBriefing()
    {
        var client = new RecordingChatClient((_, _, _) =>
            throw new HttpRequestException("rate limited"));
        var service = new FreeSpecialistService(client, CreateConfiguration());

        var result = await service.ConsultAsync(FreeSpecialistKind.Debugging, "Why does this event not run?");

        Assert.Contains("unavailable", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do not retry", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CallBudgetRejectsThirdCallAndResetsPerTurn()
    {
        var budget = new FreeSpecialistCallBudget();
        budget.Reset(2);

        Assert.True(budget.TryConsume());
        Assert.True(budget.TryConsume());
        Assert.False(budget.TryConsume());

        budget.Reset(2);
        Assert.True(budget.TryConsume());
    }

    [Fact]
    public void TrimmingBoundsUntrustedPayloads()
    {
        var result = FreeSpecialistService.Trim(new string('z', 20_000), 1_000);

        Assert.True(result.Length <= 1_020);
        Assert.EndsWith("[truncated]", result, StringComparison.Ordinal);
    }

    private static SerAiConfiguration CreateConfiguration() => new()
    {
        FreeSpecialistModel = "openrouter/free",
        FreeSpecialistTimeoutSeconds = 20
    };

    private sealed class RecordingChatClient(
        Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> handler) : IChatClient
    {
        public List<ChatMessage> Messages { get; private set; } = [];
        public ChatOptions Options { get; private set; } = new();

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Messages = messages.ToList();
            Options = options ?? new ChatOptions();
            return handler(messages, options, cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
