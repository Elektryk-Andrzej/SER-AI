using System.Reflection;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SER.Code.FlagSystem.Flags;
using SER.Code.MethodSystem;
using SER.Code.MethodSystem.Methods.PlayerMethods;
using SER.Code.VariableSystem;
using EventHandler = SER.Code.EventSystem.EventHandler;

namespace SER_AI;

public class Program
{
    private DiscordSocketClient _client = null!;
    private InteractionService _interactionService = null!;
    private bool _commandsRegistered;
    private static readonly Assembly Ser = typeof(SetRoleMethod).Assembly;
    
    public static async Task<int> Main(string[] args)
    {
        var mode = GetMode(args);
#if CONSOLE_MODE
        mode ??= "console";
#else
        // A host startup command commonly omits application arguments. The
        // production-safe default is the Discord service; console and MCP remain
        // explicitly selectable with their mode argument.
        mode ??= "discord";
#endif

        try
        {
            BotLog.Initialize();
            await (mode switch
            {
                "mcp" => InitializeMcpAsync(),
                "console" => InitializeConsole(args),
                "discord" or "bot" => InitializeDiscordFromConfiguration(args),
                "knowledge" => InitializeKnowledgeAsync(args),
                "self-test" => RunSelfTestAsync(args),
                "verify-worker" => RunVerificationWorkerAsync(),
                _ => PrintUsageAsync()
            });
            return 0;
        }
        catch (Exception exception)
        {
            // Hosts often only report the process exit code. Keep the complete
            // exception (including the stack and loader details) in the console
            // so a failed container start is diagnosable from its log.
            BotLog.Error("Startup", exception);
            return 1;
        }
    }

    private static string? GetMode(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            if (args[i].StartsWith("--", StringComparison.Ordinal))
                continue;

            return args[i].TrimStart('-', '/').ToLowerInvariant();
        }

        return null;
    }

    private static Task PrintUsageAsync()
    {
        Console.WriteLine("Usage: SER-AI <console|mcp|discord|knowledge|self-test>");
        Console.WriteLine("  console  interactive AI assistant (requires ser-ai.json)");
        Console.WriteLine("  mcp      local MCP server over stdio");
        Console.WriteLine("  discord  Discord bot (requires ser-ai.json)");
        Console.WriteLine("  knowledge  refresh grounded documentation caches and print status");
        Console.WriteLine("  self-test  check local libraries, SER help, LabAPI and script workers without network calls");
        Console.WriteLine("  --config <path>  optional path to a configuration file");
        return Task.CompletedTask;
    }

    /// <summary>Starts the local SER documentation MCP server over standard input/output.</summary>
    private static async Task InitializeMcpAsync()
    {
        CommonInitialize();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithToolsFromAssembly();

        await builder.Build().RunAsync();
    }
    
    public static Task Initialize(string token)
    {
        CommonInitialize();
        // The method catalogue is permanent model context. Build it after SER
        // registers its methods so a bad deployment fails during startup rather
        // than on a user's first Discord request.
        SerLanguageSpecification.ValidateMethodCatalogAvailable();
        return new Program().MainAsync(token);
    }

    private static Task InitializeDiscordFromConfiguration(string[] args)
    {
        SerAiConfiguration.Initialize(args);
        BotLog.Initialize(SerAiConfiguration.Current.ResolveLogFilePath());
        var token = SerAiConfiguration.Current.RequireDiscordToken();
        SerAiConfiguration.Current.ValidateAiSettings();
        SerLanguageSpecification.ValidateAvailable();
        BotLog.Info("Startup", $"SER language specification loaded from: {SerLanguageSpecification.SourcePath}");
        BotLog.Info("Startup", $"Starting Discord mode using configuration: {SerAiConfiguration.Current.SourcePath}");
        BotLog.Info(
            "Startup",
            $"AI model={SerAiConfiguration.Current.AiModel}, " +
            $"dailyTokenLimit={SerAiConfiguration.Current.DailyTokenLimit}, " +
            $"dailyCostLimitUsd={SerAiConfiguration.Current.DailyCostLimitUsd}, " +
            $"weeklyMultiplier={SerAiConfiguration.Current.WeeklyLimitMultiplier}, " +
            $"monthlyMultiplier={SerAiConfiguration.Current.MonthlyLimitMultiplier}, " +
            $"exemptRoles={SerAiConfiguration.Current.UsageLimitExemptRoleIds.Count}, " +
            $"usageFile={SerAiConfiguration.Current.ResolveUsageFilePath()}");
        BotLog.Info(
            "Startup",
            $"Free specialists: enabled={SerAiConfiguration.Current.EnableFreeSpecialists}, " +
            $"model={SerAiConfiguration.Current.FreeSpecialistModel}, " +
            $"maxCallsPerRequest={SerAiConfiguration.Current.FreeSpecialistMaxCallsPerRequest}, " +
            $"timeout={SerAiConfiguration.Current.FreeSpecialistTimeoutSeconds}s, " +
            "usageAccounting=excluded, failurePolicy=continue-without-specialist");
        BotLog.Info(
            "Startup",
            $"Knowledge: serDocs={SerAiConfiguration.Current.EnableSerDocumentation} " +
            $"({SerAiConfiguration.Current.SerDocumentationUrl}), " +
            $"labApi={SerAiConfiguration.Current.EnableLabApiKnowledge}, " +
            $"scpWiki={SerAiConfiguration.Current.EnableScpSlWikiKnowledge} " +
            $"({SerAiConfiguration.Current.ScpSlWikiApiUrl}), " +
            $"answerSerVerification={SerAiConfiguration.Current.EnableAutomaticSerCodeVerification}, " +
            $"autoCorrection={SerAiConfiguration.Current.EnableAutomaticSerCodeCorrection}, " +
            $"verificationQueueTimeout={SerAiConfiguration.Current.SerDocumentationVerificationTimeoutSeconds}s");
        BotLog.Info(
            "Startup",
            $"Automatic suggestions: enabled={SerAiConfiguration.Current.EnableAutomaticQuestionSuggestions}, " +
            $"delay={SerAiConfiguration.Current.AutomaticSuggestionDelaySeconds}s, " +
            $"quietWindow={SerAiConfiguration.Current.AutomaticSuggestionQuietWindowSeconds}s, " +
            $"maxMessages={SerAiConfiguration.Current.AutomaticSuggestionMaxMessagesInWindow}, " +
            $"cooldown={SerAiConfiguration.Current.AutomaticSuggestionChannelCooldownMinutes}m. " +
            "Discord Message Content Intent must also be enabled in the developer portal.");
        return Initialize(token);
    }

    private static async Task InitializeKnowledgeAsync(string[] args)
    {
        SerAiConfiguration.Initialize(args);
        SerAiConfiguration.Current.ValidateKnowledgeSettings();
        BotLog.Initialize(SerAiConfiguration.Current.ResolveLogFilePath());
        CommonInitialize();

        await SerDocumentationStore.ForceRefreshAsync();
        Console.WriteLine(SerDocumentationStore.GetStatus());
        Console.WriteLine(LabApiKnowledgeStore.GetStatus());
        Console.WriteLine(ScpSlWikiKnowledgeStore.GetStatus());

        if (args.Any(static argument => argument.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase)))
        {
            var serResult = await SerDocumentationStore.SearchAsync("surface camping");
            var labApiResult = LabApiKnowledgeStore.Search("PlayerEvents Hurting");
            var wikiResult = await ScpSlWikiKnowledgeStore.SearchAsync("Spawning Mechanics");
            if (!serResult.Contains("Source:", StringComparison.Ordinal) ||
                !labApiResult.Contains("LabAPI", StringComparison.Ordinal) ||
                !wikiResult.Contains("Source:", StringComparison.Ordinal))
            {
                throw new InvalidDataException("One or more grounded knowledge smoke checks returned no sourced result.");
            }

            Console.WriteLine("Knowledge smoke checks passed: generated SER documentation search, deployed LabAPI search, official SCP:SL wiki search.");
        }
    }

    private static async Task RunSelfTestAsync(string[] args)
    {
        SerAiConfiguration.Initialize(args);
        CommonInitialize();
        SerLanguageSpecification.ValidateAvailable();
        SerLanguageSpecification.ValidateMethodCatalogAvailable();
        foreach (var (name, result) in new[] {
            ("methods", SER.Code.Plugin.Commands.HelpSystem.DocsProvider.GetMethodList()),
            ("events", SER.Code.Plugin.Commands.HelpSystem.DocsProvider.GetEventsHelpPage()),
            ("variables", SER.Code.Plugin.Commands.HelpSystem.DocsProvider.GetVariableList()),
            ("flags", SER.Code.Plugin.Commands.HelpSystem.DocsProvider.GetFlagHelpPage()) })
        {
            if (string.IsNullOrWhiteSpace(result))
                throw new InvalidDataException($"Self-test: SER {name} catalogue is empty.");
            Console.WriteLine($"SELF_TEST_OK SER {name}");
        }

        var catalogue = SER.Code.Plugin.Commands.HelpSystem.SerSymbolCatalogue.Capture();
        if (catalogue.Count == 0 || catalogue.Select(symbol => symbol.Id).Distinct().Count() != catalogue.Count)
            throw new InvalidDataException("Self-test: SER symbol catalogue is empty or contains duplicate IDs.");
        Console.WriteLine($"SELF_TEST_OK {catalogue.Count} searchable SER symbols; " +
                          $"{EventHandler.AvailablePmerEvents.Count} ProjectMER events; {EventHandler.AvailableUcrEvents.Count} UCR events");

        var labApi = LabApiKnowledgeStore.DescribeType("LabApi.Features.Wrappers.Player");
        if (!labApi.Contains("Type: ", StringComparison.Ordinal))
            throw new InvalidDataException($"Self-test: could not inspect LabAPI Player. {labApi}");
        Console.WriteLine($"SELF_TEST_OK {LabApiKnowledgeStore.GetStatus()}");

        // Exercise the actual child process, including its dependency resolver.
        // First startup on a Pi can take considerably longer than a warm request.
        var valid = await ScriptVerificationRunner.VerifyAsync("Reply \"Deployment check\"", TimeSpan.FromSeconds(30));
        if (ScriptVerificationQueue.Classify(valid) != ScriptVerificationDisposition.Valid)
            throw new InvalidDataException($"Self-test: valid script did not verify. {valid}");
        var invalid = await ScriptVerificationRunner.VerifyAsync("DefinitelyNotASerMethod_DeploymentCheck", TimeSpan.FromSeconds(30));
        if (ScriptVerificationQueue.Classify(invalid) != ScriptVerificationDisposition.Invalid ||
            invalid.Contains("verification failed", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Self-test: invalid script did not produce a syntax diagnostic. {invalid}");
        Console.WriteLine("SELF_TEST_OK isolated script worker accepts valid code and rejects invalid code");
        Console.WriteLine("SELF_TEST_PASSED (offline; Discord login and external AI providers were not contacted)");
    }

    private static async Task RunVerificationWorkerAsync()
    {
        CommonInitialize();
        var script = await Console.In.ReadToEndAsync();
        Console.Write(await DocumentationTools.VerifyScriptCoreAsync(script));
    }

    public static async Task InitializeConsole(string[] args)
    {
        SerAiConfiguration.Initialize(args);
        BotLog.Initialize(SerAiConfiguration.Current.ResolveLogFilePath());
        CommonInitialize();
        
        var aiService = AiSettings.CreateService();
        var redirectedInput = Console.IsInputRedirected;
        
        Console.WriteLine("SER console started. Type /exit to quit or /reset to clear history.");
        while (true)
        {
            Console.Write("> ");
            var current = await ReadFullInputAsync();
            if (current is null || current.Equals("/exit", StringComparison.OrdinalIgnoreCase))
                break;

            if (current.Equals("/reset", StringComparison.OrdinalIgnoreCase))
            {
                aiService.ResetHistory();
                Console.WriteLine("History cleared.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(current))
                continue;

            try
            {
                var response = await aiService.ProcessMessageAsync(current, status =>
                {
                    BotLog.Info("AI.Status", status);
                    return Task.CompletedTask;
                });

                Console.WriteLine(response.Content);
            }
            catch (Exception exception)
            {
                BotLog.Error("AI.ConsoleRequest", exception);
            }

            if (redirectedInput)
                break;
        }
    }

    private static async Task<string?> ReadFullInputAsync()
    {
        if (Console.IsInputRedirected)
        {
            return (await Console.In.ReadToEndAsync()).Trim();
        }

        var sb = new StringBuilder();
        string? line = Console.ReadLine();
        if (line == null) return null;
        sb.AppendLine(line);

        // Wait a tiny bit to see if more is coming (paste detection)
        while (true)
        {
            if (Console.KeyAvailable)
            {
                line = Console.ReadLine();
                if (line == null) break;
                sb.AppendLine(line);
                continue;
            }

            await Task.Delay(50);
            if (!Console.KeyAvailable) break;
        }

        return sb.ToString().Trim();
    }

    private static void CommonInitialize()
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
        {
            var requestedAssembly = new AssemblyName(args.Name);
            // Missing localized satellite assemblies are a normal .NET fallback;
            // do not report them as unresolved application dependencies.
            if (requestedAssembly.Name?.EndsWith(".resources", StringComparison.OrdinalIgnoreCase) == true)
                return null;

            var fileName = requestedAssembly.Name + ".dll";
            var searchDirectories = new[]
            {
                AppContext.BaseDirectory,
                Directory.GetCurrentDirectory(),
                Path.Combine(AppContext.BaseDirectory, "references"),
                Path.Combine(Directory.GetCurrentDirectory(), "references"),
                Environment.GetEnvironmentVariable("SL_REFERENCES"),
                Environment.GetEnvironmentVariable("SL_DEV_REFERENCES")
            };

            foreach (var directory in searchDirectories.Where(static path => !string.IsNullOrWhiteSpace(path)))
            {
                var assemblyPath = Path.Combine(directory!, fileName);
                if (File.Exists(assemblyPath))
                    return Assembly.LoadFrom(assemblyPath);

                assemblyPath = assemblyPath.Replace("Core", "Cor", StringComparison.Ordinal);
                if (File.Exists(assemblyPath))
                    return Assembly.LoadFrom(assemblyPath);
            }

            BotLog.Error("AssemblyResolve", $"Unable to resolve assembly: {args.Name}");
            return null;
        };

        UnityPatches.Patch();
        
        MethodIndex.AddAllDefinedMethodsInAssembly(Ser);
        ToolingEventCatalog.Initialize();
        SER.Code.ValueSystem.PropertySystem.ReferencePropertyRegistry.Initialize();
        VariableIndex.Initialize();
        Flag.RegisterFlags(Ser);
    }

    private static string GetInnermostMessage(Exception exception)
    {
        while (exception.InnerException is not null)
            exception = exception.InnerException;
        return exception.Message;
    }

    public async Task MainAsync(string token)
    {
        _ = SerDocumentationStore.WarmAsync();
        var needsMessageContent = SerAiConfiguration.Current.EnableMessageCommands ||
                                  SerAiConfiguration.Current.EnableAutomaticQuestionSuggestions;
        var config = new DiscordSocketConfig
        {
            GatewayIntents = GatewayIntents.AllUnprivileged |
                             (needsMessageContent ? GatewayIntents.MessageContent : GatewayIntents.None)
        };
        _client = new DiscordSocketClient(config);

        // Initialize the Interaction Service
        _interactionService = new InteractionService(_client.Rest);
        var modules = await _interactionService.AddModulesAsync(Assembly.GetEntryAssembly(), null);
        BotLog.Info("Discord", $"Loaded {modules.Count()} interaction module(s).");
        
        _client.Ready += async () =>
        {
            if (_commandsRegistered)
                return;

            try
            {
                if (SerAiConfiguration.Current.RegisterCommandsGlobally)
                    await _interactionService.RegisterCommandsGloballyAsync();

                _commandsRegistered = true;
                BotLog.Info("Discord", "Interaction commands registered.");
            }
            catch (Exception exception)
            {
                BotLog.Error("Discord.CommandRegistration", exception);
            }
        };

        _client.JoinedGuild += async guild =>
        {
            if (!SerAiConfiguration.Current.RegisterCommandsGlobally)
                await _interactionService.AddCommandsToGuildAsync(guild);
        };

        // Route the interaction to the service
        _client.InteractionCreated += async interaction =>
        {
            try
            {
                BotLog.Info("Discord.Interaction", $"type={interaction.Type} user={interaction.User.Id} channel={interaction.ChannelId}");
                var context = new SocketInteractionContext(_client, interaction);
                var result = await _interactionService.ExecuteCommandAsync(context, null);
                if (!result.IsSuccess)
                    BotLog.Warning("Discord.Interaction", $"Execution failed: {result.Error} {result.ErrorReason}");
            }
            catch (Exception exception)
            {
                BotLog.Error("Discord.Interaction", exception);
            }
        };
        
        _client.Log += Log;

        _client.MessageReceived += MessageReceived;

        // A hosted container can briefly start before DNS/egress is ready.
        // Keep the process alive for transient transport failures so the panel
        // does not mark the bot as crashed and stop restarting it.
        var retryDelay = TimeSpan.FromSeconds(5);
        while (true)
        {
            try
            {
                await _client.LoginAsync(TokenType.Bot, token);
                await _client.StartAsync();
                break;
            }
            catch (Exception exception) when (IsTransientDiscordConnectionFailure(exception))
            {
                BotLog.Warning("Discord.Connection", $"Retrying in {retryDelay.TotalSeconds:0}s: {exception}");
                await Task.Delay(retryDelay);
                retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, 60));
            }
        }

        await Task.Delay(-1);
    }

    private static bool IsTransientDiscordConnectionFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or SocketException or TimeoutException or TaskCanceledException)
                return true;
        }

        return false;
    }

    private Task Log(LogMessage msg)
    {
        if (msg.Exception is not null)
            BotLog.Error($"Discord.{msg.Source}", msg.Exception);
        else
            BotLog.Info($"Discord.{msg.Source}", msg.Message);
        return Task.CompletedTask;
    }

    private async Task MessageReceived(SocketMessage message)
    {
        await AutomaticQuestionSuggestions.ObserveAsync(message);

        if (SerAiConfiguration.Current.EnableMessageCommands &&
            message.Author.Id != _client.CurrentUser.Id &&
            message.Content.Equals("!ping", StringComparison.OrdinalIgnoreCase))
        {
            await message.Channel.SendMessageAsync("Pong!");
            BotLog.Info("Discord.MessageCommand", $"!ping user={message.Author.Id} channel={message.Channel.Id}");
        }
    }
}
