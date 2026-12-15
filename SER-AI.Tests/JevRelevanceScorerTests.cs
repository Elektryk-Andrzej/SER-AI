using System.Net;
using System.Text.Json;
using SER.Code.Plugin.Commands.HelpSystem;
using Xunit;

namespace SER_AI.Tests;

public sealed class JevRelevanceScorerTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => action(request, token);
    }
    private static SerSearchCandidate Candidate(string name) => new(new(name, SerSymbolKind.Method, name, "Description", name), 0, false);
    private static string Response(IEnumerable<string> keys) => JsonSerializer.Serialize(new {
        answers = keys.ToDictionary(k => k, _ => new { type = "score", score = 1.5, confidence = .5,
            legend = JevRelevanceScorer.Criteria.Select((v, i) => (v, i)).ToDictionary(x => x.i.ToString(), x => x.v),
            probabilities = new Dictionary<string, double> { ["0"] = 0, ["1"] = .5, ["2"] = .5 } }),
        usage = new { input_tokens = 25, output_tokens = 12 }
    });

    [Fact]
    public async Task UsesIndependentScoreQuestionsAndBoundedBatches()
    {
        var calls = 0;
        using var client = new HttpClient(new Handler(async (request, token) => {
            Interlocked.Increment(ref calls);
            Assert.Equal("https://api.typesafe.ai/v1/systemone", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("test-key", request.Headers.Authorization.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("repair wounds", body.RootElement.GetProperty("state").GetProperty("query").GetString());
            var questions = body.RootElement.GetProperty("questions").EnumerateObject().ToArray();
            Assert.InRange(questions.Length, 1, 2);
            foreach (var question in questions) {
                Assert.Equal("score", question.Value.GetProperty("type").GetString());
                Assert.NotEmpty(question.Value.GetProperty("instructions").GetProperty("candidate").GetProperty("name").GetString()!);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response(questions.Select(q => q.Name))) };
        }));
        var scorer = new JevRelevanceScorer(client, new SerAiConfiguration { JevApiKey = "test-key", JevBatchSize = 2 });
        var result = await scorer.ScoreAsync("repair wounds", [Candidate("a"), Candidate("b"), Candidate("c")], default);
        Assert.Equal(2, calls); Assert.Equal(3, result.Count);
        Assert.All(result, score => Assert.Equal(.75, score.Relevance));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("probabilities")]
    [InlineData("status")]
    [InlineData("json")]
    [InlineData("unknown")]
    public async Task BadHttpResponsesReturnLocalFinderResults(string failure)
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(
            failure == "status" ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK) {
            Content = new StringContent(failure switch {
                "missing" => Response([]), "unknown" => Response(["other"]), "json" => "not json",
                "probabilities" => Response(["candidate_0"]).Replace("1.5", "0.1"), _ => "{}"
            })
        })));
        var symbol = Candidate("heal").Symbol;
        var result = await new SerSymbolFinder([symbol]).FindAsync("heal", new JevRelevanceScorer(client, new SerAiConfiguration()));
        Assert.False(result.UsedScorer); Assert.Same(symbol, result.Results.Single().Symbol);
    }

    [Fact]
    public void UnconfiguredSearchPassesNullScorer() => Assert.Null(SerFindTool.CreateScorer(new SerAiConfiguration()));

    [Fact]
    public async Task AdapterDeadlineCancelsHttp()
    {
        using var client = new HttpClient(new Handler(async (_, token) => {
            await Task.Delay(10000, token); return new HttpResponseMessage();
        }));
        var scorer = new JevRelevanceScorer(client, new SerAiConfiguration { JevTimeoutSeconds = 1 });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scorer.ScoreAsync("heal", [Candidate("heal")], default));
    }

    [Fact]
    public async Task HttpCancellationPropagatesThroughFinder()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(async (_, token) => {
            cancellation.Cancel(); await Task.Delay(10000, token); return new HttpResponseMessage();
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SerSymbolFinder([Candidate("heal").Symbol])
            .FindAsync("heal", new JevRelevanceScorer(client, new SerAiConfiguration()), cancellationToken: cancellation.Token));
    }
}
