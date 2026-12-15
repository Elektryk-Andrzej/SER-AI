using System.ComponentModel;
using ModelContextProtocol.Server;
using SER.Code.Plugin.Commands.HelpSystem;

namespace SER_AI;

/// <summary>Read-only MCP facade for the SER help system bundled in SER.dll.</summary>
[McpServerToolType]
public static class SerMcpTools
{
    [McpServerTool(Name = "ser_find"), Description("Find SER methods, events, event variables, enums, properties, keywords, variables and flags by name or purpose. Returns canonical SER records.")]
    public static Task<string> SerFind(string query, int limit = 10, CancellationToken cancellationToken = default)
        => SerFindTool.FindAsync(query, limit, cancellationToken);

    [McpServerTool, Description("Lists all available SER methods.")]
    public static string ListMethods() => Run("list_methods", null, DocsProvider.GetMethodList);

    [McpServerTool, Description("Lists all available LabAPI events exposed by SER.")]
    public static string ListEvents() => Run("list_events", null, DocsProvider.GetEventsHelpPage);

    [McpServerTool, Description("Lists all SER keywords.")]
    public static string ListKeywords() => Run("list_keywords", null, DocsProvider.GetKeywordHelpPage);

    [McpServerTool, Description("Lists all SER, LabAPI, EXILED and NWAPI enums.")]
    public static string ListEnums() => Run("list_enums", null, DocsProvider.GetEnumHelpPage);

    [McpServerTool, Description("Lists all SER property accessors.")]
    public static string ListProperties() => Run("list_properties", null, DocsProvider.GetPropertiesHelpPage);

    [McpServerTool, Description("Lists all available SER variables.")]
    public static string ListVariables() => Run("list_variables", null, DocsProvider.GetVariableList);

    [McpServerTool, Description("Lists all available SER flags.")]
    public static string ListFlags() => Run("list_flags", null, DocsProvider.GetFlagHelpPage);

    [McpServerTool, Description("Returns SER help for a method, enum, keyword, event, flag, or other SER symbol.")]
    public static string SerHelp([Description("SER help query, for example a method or keyword name.")] string input)
    {
        return Run("serhelp", input, () =>
        {
            DocsProvider.GetGeneralOutput(
                new ArraySegment<string>(input.Split(' ', StringSplitOptions.RemoveEmptyEntries)),
                new SerAiSender(), 
                out var response
            );
            return response;
        });
    }

    [McpServerTool, Description("Returns authoritative SER Custom Role and CRole help. Use this before answering questions about custom roles, UCR, CRole registration, or custom-role spawn systems.")]
    public static string CRoleHelp()
    {
        return Run("crole_help", "CRole.*", DocumentationTools.GetCRoleHelp);
    }

    [McpServerTool, Description("Returns the available property accessors for a SER or C# type.")]
    public static string PropertiesForType([Description("Fully qualified or SER type name.")] string type)
    {
        return Run("properties_for_type", type, () =>
        {
            DocsProvider.GetPropertiesForType(type, out var response);
            return response;
        });
    }

    [McpServerTool, Description("Checks a SER script and returns the first verification error, if any.")]
    public static async Task<string> VerifyScript([Description("Complete SER script to verify.")] string code)
    {
        BotLog.Info("MCP.Tool.Call", $"verify_script\n{code}");
        try
        {
            var result = await DocumentationTools.ScriptVerification(code);
            BotLog.Info("MCP.Tool.Result", $"verify_script\n{result}");
            return result;
        }
        catch (Exception exception)
        {
            BotLog.Error("MCP.Tool.verify_script", exception);
            throw;
        }
    }

    private static string Run(string name, string? arguments, Func<string> action)
    {
        BotLog.Info("MCP.Tool.Call", $"{name}{(string.IsNullOrWhiteSpace(arguments) ? string.Empty : $"\n{arguments}")}");
        try
        {
            var result = action();
            BotLog.Info("MCP.Tool.Result", $"{name}\n{result}");
            return result;
        }
        catch (Exception exception)
        {
            BotLog.Error($"MCP.Tool.{name}", exception);
            throw;
        }
    }
}
