using System.ClientModel;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using SER.Code.Plugin.Commands.HelpSystem;
using SER.Code.ScriptSystem;

namespace SER_AI;

public class AiService
{
    private const int MaxConversationMessages = 32;
    private const int MaxConversationCharacters = 20_000;
    private readonly IChatClient _innerClient;
    private readonly FreeSpecialistService? _freeSpecialists;
    private readonly FreeSpecialistCallBudget _freeSpecialistCallBudget = new();
    private readonly List<ChatMessage> _messages = [];
    private readonly List<AIFunction> _tools = [];

    public AiService(string apiKey, string endpoint, string model = "openai/gpt-5.6-luna")
    {
        var clientOptions = new OpenAIClientOptions { Endpoint = new Uri(endpoint) };
        var openAIClient = new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions);
        
        _innerClient = openAIClient.GetChatClient(model).AsIChatClient();
        var configuration = SerAiConfiguration.Current;
        if (configuration.EnableFreeSpecialists)
        {
            _freeSpecialists = new FreeSpecialistService(
                apiKey,
                endpoint,
                configuration.FreeSpecialistModel,
                configuration);
        }

        // Detailed SER knowledge is loaded through tools on demand so normal
        // conversation turns do not repeatedly pay for the full specification.
        AddSystemMessage(SerLanguageSpecification.BuildSystemPrompt());
        
        InitializeTools();
    }

    public void ResetHistory()
    {
        _messages.Clear();
        AddSystemMessage(SerLanguageSpecification.BuildSystemPrompt());
    }

    public int MessageCount => _messages.Count;

    public void AddSystemMessage(string message)
    {
        _messages.Add(new ChatMessage(ChatRole.System, message));
    }

    private void InitializeTools()
    {
        _tools.Add(SerFindTool.CreateAiFunction());
        // Simple tools
        _tools.Add(AIFunctionFactory.Create(() => RunTool("serhelp_methods", null, DocsProvider.GetMethodList), "serhelp_methods", "Access all available SER methods."));
        _tools.Add(AIFunctionFactory.Create(() => RunTool("serhelp_events", null, DocsProvider.GetEventsHelpPage), "serhelp_events", "Access all available LabAPI events."));
        _tools.Add(AIFunctionFactory.Create(() => RunTool("serhelp_keywords", null, DocsProvider.GetKeywordHelpPage), "serhelp_keywords", "Access all available SER keywords."));
        _tools.Add(AIFunctionFactory.Create(() => RunTool("serhelp_enums", null, DocsProvider.GetEnumHelpPage), "serhelp_enums", "Access all available SER/LabAPI/EXILED/NWAPI enums."));
        _tools.Add(AIFunctionFactory.Create(() => RunTool("serhelp_properties", null, DocsProvider.GetPropertiesHelpPage), "serhelp_properties", "Access all available SER property accessors."));
        _tools.Add(AIFunctionFactory.Create(() => RunTool("serhelp_variables", null, DocsProvider.GetVariableList), "serhelp_variables", "Access all available SER variables."));
        _tools.Add(AIFunctionFactory.Create(() => RunTool("serhelp_flags", null, DocsProvider.GetFlagHelpPage), "serhelp_flags", "Access all available SER flags."));
        _tools.Add(AIFunctionFactory.Create(() => RunTool("serhelp_crole", "CRole.*", DocumentationTools.GetCRoleHelp),
            "serhelp_crole",
            "Authoritative help for SER Custom Roles and CRole methods. Always use this tool when the user asks about custom roles, UCR, CRole, role registration, or custom-role spawn systems."));

        // Tools with parameters
        _tools.Add(AIFunctionFactory.Create((string input) =>
        {
            return RunTool("serhelp", input, () =>
            {
                DocsProvider.GetGeneralOutput(
                    new ArraySegment<string>(input.Split(' ')),
                    new SerAiSender(),
                    out var response
                );
                return response;
            });
        }, "serhelp", "Get information about a given input (method, enum, keyword, event etc)."));

        _tools.Add(AIFunctionFactory.Create((string type) =>
        {
            return RunTool("serhelp_properties_type", type, () =>
            {
                DocsProvider.GetPropertiesForType(type, out var response);
                return response;
            });
        }, "serhelp_properties_type", "Get properties of a specified SER or C# type."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("A SER concept, implementation goal, method, variable, or tutorial topic to search for.")] string query) =>
                RunToolAsync("serdocs_search", query, () => SerDocumentationStore.SearchAsync(query)),
            "serdocs_search",
            "Search the official generated ScriptedEventsReloaded documentation. Use this for teaching flow and practical patterns, then confirm deployed syntax with serhelp and ScriptVerification."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("A page title, slug, or URL returned by serdocs_search.")] string page) =>
                RunToolAsync("serdocs_page", page, () => SerDocumentationStore.GetPageAsync(page)),
            "serdocs_page",
            "Retrieve one official generated ScriptedEventsReloaded documentation page. Generated reference is current upstream guidance; deployed serhelp remains authoritative for the installed version."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("A LabAPI wrapper, event, type, member, or natural-language API concept.")] string query) =>
                RunTool("labapi_search", query, () => LabApiKnowledgeStore.Search(query)),
            "labapi_search",
            "Search public symbols extracted directly from the deployed LabApi.dll. This is authoritative for the installed API version and exact signatures."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("A simple or fully-qualified LabAPI type name.")] string type) =>
                RunTool("labapi_type", type, () => LabApiKnowledgeStore.DescribeType(type)),
            "labapi_type",
            "Inspect the public members of an exact type from the deployed LabApi.dll."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("An SCP:SL role, item, status effect, location, or game mechanic.")] string query) =>
                RunToolAsync("scpsl_wiki_search", query, () => ScpSlWikiKnowledgeStore.SearchAsync(query)),
            "scpsl_wiki_search",
            "Search the official SCP: Secret Laboratory wiki for current game-mechanics context. Do not use it as SER or LabAPI syntax documentation."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("The code to check for issues in.")] string code_to_verify) =>
                RunToolAsync("ScriptVerification", code_to_verify, () => DocumentationTools.ScriptVerification(code_to_verify)),
            "ScriptVerification", 
            "Verify if a script is valid."
        ));

        if (_freeSpecialists is not null)
            InitializeFreeSpecialistTools();
    }

    private void InitializeFreeSpecialistTools()
    {
        _tools.Add(AIFunctionFactory.Create(
            ([Description("A focused ambiguous or synthesis-heavy SER catalog discovery task. Include relevant identifiers or desired behavior, not the full conversation.")] string task) =>
                RunFreeSpecialistAsync("free_ser_catalog_specialist", FreeSpecialistKind.SerCatalog, task),
            "free_ser_catalog_specialist",
            "Optional free advisory scout that highlights likely SER methods, events, keywords, enums, properties, variables, and flags. Use only when catalog discovery is genuinely ambiguous; use serhelp directly for exact known lookups."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("A focused SER implementation goal whose tutorial flow or pattern needs synthesis.")] string task) =>
                RunFreeSpecialistAsync("free_ser_tutorial_specialist", FreeSpecialistKind.SerTutorial, task),
            "free_ser_tutorial_specialist",
            "Optional free advisory scout for synthesizing official SER tutorial patterns and implementation order. Do not call for simple facts or exact syntax; confirm suggestions with current serhelp and ScriptVerification."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("A focused cross-domain question about deployed LabAPI types, members, signatures, or SER integration.")] string task) =>
                RunFreeSpecialistAsync("free_labapi_specialist", FreeSpecialistKind.LabApi, task),
            "free_labapi_specialist",
            "Optional free advisory scout for ambiguous or cross-domain LabAPI analysis. Use labapi_search/labapi_type directly when the exact type or member is already known."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("A focused SCP:SL gameplay-mechanics question relevant to solving the user's SER issue.")] string task) =>
                RunFreeSpecialistAsync("free_scpsl_specialist", FreeSpecialistKind.ScpSl, task),
            "free_scpsl_specialist",
            "Optional free advisory scout for synthesis-heavy SCP:SL roles, items, effects, locations, and mechanics. Do not call for unrelated conversation or a simple known wiki lookup."));

        _tools.Add(AIFunctionFactory.Create(
            ([Description("A focused debugging task containing only the relevant SER code, exact error text, observed behavior, and expected behavior.")] string task) =>
                RunFreeSpecialistAsync("free_ser_debugging_specialist", FreeSpecialistKind.Debugging, task),
            "free_ser_debugging_specialist",
            "Optional free second-opinion scout for difficult SER debugging or code review. Do not call for routine code generation, and verify every suggestion with authoritative tools."));
    }

    public async Task<AiResponse> ProcessMessageAsync(string userMessage, Func<string, Task> statusUpdateCallback)
    {
        BotLog.Info("AI.Request", userMessage);
        _freeSpecialistCallBudget.Reset(
            _freeSpecialists is null ? 0 : SerAiConfiguration.Current.FreeSpecialistMaxCallsPerRequest);
        var originalUserMessage = new ChatMessage(ChatRole.User, userMessage);
        _messages.Add(originalUserMessage);

        var scopedClient = new ChatClientBuilder(_innerClient)
            .Use(inner => new StatusUpdatingChatClient(inner, statusUpdateCallback))
            .UseFunctionInvocation()
            .Build();

        var options = new ChatOptions
        {
            Tools = _tools.Cast<AITool>().ToList(),
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoning_split"] = true }
        };

        await statusUpdateCallback("Working on it...");
        var automaticCorrectionAttempted = false;
        ChatMessage? automaticCorrectionInstruction = null;
        long inputTokens = 0;
        long outputTokens = 0;

        while (true)
        {
            var responseHistoryStart = _messages.Count;
            var response = await scopedClient.GetResponseAsync(_messages, options);
            AddUsage(response.Usage, ref inputTokens, ref outputTokens);
            var content = ExtractContent(response);

            // Tool calls and their often-large results are useful for producing
            // this answer, but retaining them would bill the same reference data
            // again on every later turn. Keep only the terminal answer.
            _messages.Add(new ChatMessage(ChatRole.Assistant, content));

            if (content == "INVALID")
            {
                if (automaticCorrectionInstruction is not null)
                    _messages.Remove(automaticCorrectionInstruction);
                TrimHistory();
                BotLog.Info("AI.Response", content);
                return new AiResponse(content, false, new AiTokenUsage(inputTokens, outputTokens));
            }

            // Handle formatting issues
            if (content.Contains("| --") || content.Contains("|--"))
            {
                await statusUpdateCallback("Fixing formatting...");
                _messages.Add(new ChatMessage(ChatRole.System, "DO NOT USE MARKDOWN TABLES!"));
                TrimHistory();
                continue;
            }

            var configuration = SerAiConfiguration.Current;
            var hasAutomaticallyVerifiedSerCode = false;
            if (configuration.EnableAutomaticSerCodeVerification)
            {
                await statusUpdateCallback("Automatically verifying SER code...");
                var verification = await AiAnswerScriptVerifier.VerifyAsync(content);
                if (verification.Blocks.Count > 0)
                {
                    BotLog.Info(
                        "AI.AutomaticScriptVerification",
                        $"blocks={verification.Blocks.Count} " +
                        $"valid={verification.Blocks.Count(block => block.Verification.Disposition == ScriptVerificationDisposition.Valid)} " +
                        $"invalid={verification.Blocks.Count(block => block.Verification.Disposition == ScriptVerificationDisposition.Invalid)} " +
                        $"inconclusive={verification.Blocks.Count(block => block.Verification.Disposition == ScriptVerificationDisposition.Inconclusive)} " +
                        $"correctionAttempted={automaticCorrectionAttempted}");
                    if (verification.AllValid)
                    {
                        hasAutomaticallyVerifiedSerCode = true;
                    }
                    else if (verification.HasInvalid &&
                             configuration.EnableAutomaticSerCodeCorrection &&
                             !automaticCorrectionAttempted)
                    {
                        automaticCorrectionAttempted = true;
                        await statusUpdateCallback("Correcting rejected SER code...");
                        automaticCorrectionInstruction = new ChatMessage(
                            ChatRole.System,
                            AiAnswerScriptVerifier.BuildCorrectionInstruction(verification));
                        var originalUserMessageIndex = _messages.IndexOf(originalUserMessage);
                        if (originalUserMessageIndex < 0)
                        {
                            _messages.Add(automaticCorrectionInstruction);
                            _messages.Add(originalUserMessage);
                        }
                        else
                        {
                            var messagesAfterOriginalRequest = _messages.Count - originalUserMessageIndex - 1;
                            if (messagesAfterOriginalRequest > 0)
                                _messages.RemoveRange(originalUserMessageIndex + 1, messagesAfterOriginalRequest);
                            _messages.Insert(originalUserMessageIndex, automaticCorrectionInstruction);
                        }
                        continue;
                    }
                    else
                    {
                        content = AiAnswerScriptVerifier.QuarantineFailures(content, verification);
                        hasAutomaticallyVerifiedSerCode = verification.Blocks.Any(
                            block => block.Verification.Disposition == ScriptVerificationDisposition.Valid);
                        _messages.RemoveRange(responseHistoryStart, _messages.Count - responseHistoryStart);
                        _messages.Add(new ChatMessage(ChatRole.Assistant, content));
                    }
                }
            }

            if (automaticCorrectionInstruction is not null)
                _messages.Remove(automaticCorrectionInstruction);
            TrimHistory();
            BotLog.Info("AI.Response", content);
            return new AiResponse(content, hasAutomaticallyVerifiedSerCode, new AiTokenUsage(inputTokens, outputTokens));
        }
    }

    private static void AddUsage(UsageDetails? usage, ref long inputTokens, ref long outputTokens)
    {
        if (usage is null)
            return;

        var input = Math.Max(0, usage.InputTokenCount ?? 0);
        var output = Math.Max(0, usage.OutputTokenCount ?? 0);
        var total = Math.Max(0, usage.TotalTokenCount ?? 0);
        if (total > input + output)
            output += total - input - output;

        inputTokens = SaturatingAdd(inputTokens, input);
        outputTokens = SaturatingAdd(outputTokens, output);
    }

    private static long SaturatingAdd(long left, long right) =>
        left > long.MaxValue - right ? long.MaxValue : left + right;

    private static string RunTool(string name, string? arguments, Func<string> action)
    {
        BotLog.Info("AI.Tool.Call", $"{name}{(string.IsNullOrWhiteSpace(arguments) ? string.Empty : $"\nArguments:\n{arguments}")}");
        try
        {
            var result = action();
            BotLog.Info("AI.Tool.Result", $"{name}\n{result}");
            return result;
        }
        catch (Exception exception)
        {
            BotLog.Error($"AI.Tool.{name}", exception);
            throw;
        }
    }

    private static async Task<string> RunToolAsync(string name, string? arguments, Func<Task<string>> action)
    {
        BotLog.Info("AI.Tool.Call", $"{name}{(string.IsNullOrWhiteSpace(arguments) ? string.Empty : $"\nArguments:\n{arguments}")}");
        try
        {
            var result = await action();
            BotLog.Info("AI.Tool.Result", $"{name}\n{result}");
            return result;
        }
        catch (Exception exception)
        {
            BotLog.Error($"AI.Tool.{name}", exception);
            throw;
        }
    }

    private Task<string> RunFreeSpecialistAsync(string toolName, FreeSpecialistKind kind, string task)
    {
        if (_freeSpecialists is null)
            return Task.FromResult("Free specialists are disabled. Continue with authoritative tools.");

        if (!_freeSpecialistCallBudget.TryConsume())
        {
            BotLog.Warning(
                "AI.FreeSpecialist.Limit",
                $"tool={toolName} maxCalls={SerAiConfiguration.Current.FreeSpecialistMaxCallsPerRequest}");
            return Task.FromResult(
                "The free-specialist limit for this user turn has been reached. Continue with the specialist briefings already returned and the authoritative tools.");
        }

        return RunToolAsync(toolName, task, () => _freeSpecialists.ConsultAsync(kind, task));
    }

    private void TrimHistory()
    {
        while (_messages.Count > MaxConversationMessages || GetConversationCharacterCount() > MaxConversationCharacters)
        {
            var removableIndex = _messages.FindIndex(message => message.Role != ChatRole.System);
            if (removableIndex < 0)
                return;

            _messages.RemoveAt(removableIndex);
        }
    }

    private int GetConversationCharacterCount() => _messages
        .Where(message => message.Role != ChatRole.System)
        .Sum(message => ExtractMessageText(message).Length);

    private static string ExtractContent(ChatResponse response)
    {
        // Function-calling models often emit a conversational preamble before
        // requesting a tool. The Discord UI displays that as short progress
        // updates, not as part of the final answer. Prefer the terminal assistant
        // message so tool-call narration cannot leak into the answer embeds.
        var message = response.Messages.LastOrDefault(candidate =>
            candidate.Role == ChatRole.Assistant &&
            !candidate.Contents.OfType<FunctionCallContent>().Any());
        var terminalText = ExtractMessageText(message);
        if (!string.IsNullOrWhiteSpace(terminalText))
            return terminalText;

        // Check for reasoning/refusal content in the final message as a fallback.
        if (message?.AdditionalProperties != null)
        {
            if (message.AdditionalProperties.TryGetValue("reasoning_content", out var rc)) return rc?.ToString() ?? "";
            if (message.AdditionalProperties.TryGetValue("reasoning", out var r)) return r?.ToString() ?? "";
            if (message.AdditionalProperties.TryGetValue("refusal", out var refusal)) return $"REFUSAL: {refusal}";
        }

        return response.Text ?? string.Empty;
    }

    private static string ExtractMessageText(ChatMessage? message) => message is null
        ? string.Empty
        : string.Concat(message.Contents.OfType<TextContent>().Select(static content => content.Text));

    private static string FormatInterimStatus(string text)
    {
        var lines = new List<string>();
        var inCodeBlock = false;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inCodeBlock = !inCodeBlock;
                continue;
            }

            if (!inCodeBlock && !string.IsNullOrWhiteSpace(line))
                lines.Add(line.Trim());
        }

        var singleLine = string.Join(' ', lines).Trim();
        if (singleLine.Length > 280)
            singleLine = singleLine[..280].TrimEnd() + "...";
        return singleLine;
    }

    private static string DescribeToolProgress(string toolName) => toolName switch
    {
        "ScriptVerification" => "Checking SER syntax...",
        "serdocs_search" or "serdocs_page" => "Looking up SER tutorial context...",
        "labapi_search" or "labapi_type" => "Checking deployed LabAPI details...",
        "scpsl_wiki_search" => "Looking up SCP:SL game mechanics...",
        "free_ser_catalog_specialist" => "Asking the free SER catalog scout...",
        "free_ser_tutorial_specialist" => "Asking the free SER tutorial scout...",
        "free_labapi_specialist" => "Asking the free LabAPI scout...",
        "free_scpsl_specialist" => "Asking the free SCP:SL scout...",
        "free_ser_debugging_specialist" => "Asking the free debugging scout...",
        _ when toolName.StartsWith("serhelp", StringComparison.Ordinal) => "Looking up current SER help...",
        _ => "Checking supporting information..."
    };

    private class StatusUpdatingChatClient(IChatClient innerClient, Func<string, Task> statusCallback) 
        : DelegatingChatClient(innerClient)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null, 
            CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(chatMessages, options, cancellationToken);
            
            foreach (var message in response.Messages)
            {
                var calls = message.Contents.OfType<FunctionCallContent>().ToList();
                if (calls.Count == 0)
                    continue;

                // Show the model's brief pre-tool narration if it gave one, but
                // never render code fences or tool arguments in the temporary
                // Discord response.
                var interimText = FormatInterimStatus(ExtractMessageText(message));
                if (!string.IsNullOrWhiteSpace(interimText))
                    await statusCallback(interimText);

                foreach (var call in calls)
                {
                    var arg = call.Arguments?.Values.FirstOrDefault()?.ToString() ?? "";
                    BotLog.Info("AI.Tool.Requested", $"{call.Name}{(string.IsNullOrEmpty(arg) ? string.Empty : $"\n{arg}")}");
                    await statusCallback(DescribeToolProgress(call.Name));
                }
            }
            
            return response;
        }
    }
}

public sealed record AiResponse(string Content, bool HasAutomaticallyVerifiedSerCode, AiTokenUsage Usage);

public readonly record struct AiTokenUsage(long InputTokens, long OutputTokens)
{
    public long TotalTokens => InputTokens > long.MaxValue - OutputTokens
        ? long.MaxValue
        : InputTokens + OutputTokens;
}
