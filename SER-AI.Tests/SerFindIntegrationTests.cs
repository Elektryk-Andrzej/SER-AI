using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;
using SER.Code.Plugin.Commands.HelpSystem;
using Xunit;

namespace SER_AI.Tests;

public sealed class SerFindIntegrationTests
{
    private sealed class UnreadableVariable : SER.Code.VariableSystem.Bases.Variable
    {
        public override string Name => "offlineProbe";
        public override string FriendlyName => "offline test variable";
        public override SER.Code.ValueSystem.Value BaseValue => throw new InvalidOperationException("Discovery read a live value.");
    }

    [Fact]
    public async Task OfflineCatalogueAndBothToolFacadesUseBuiltSerRecords()
    {
        typeof(Program).GetMethod("CommonInitialize", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
        var variables = (System.Collections.IDictionary)typeof(SER.Code.VariableSystem.VariableIndex)
            .GetField("_globalVariables", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        variables.Add(('$', "offlineProbe"), new UnreadableVariable());
        IReadOnlyList<SerSymbol> catalogue;
        try
        {
            catalogue = SerSymbolCatalogue.Capture();
            Assert.Contains(catalogue, s => s.Name == "$offlineProbe");
        }
        finally { variables.Remove(('$', "offlineProbe")); }
        foreach (var kind in Enum.GetValues<SerSymbolKind>()) Assert.Contains(catalogue, s => s.Kind == kind);
        Assert.Equal(catalogue.Count, catalogue.Select(s => s.Id).Distinct().Count());
        Assert.Contains(catalogue, s => !s.Available && s.RequiresIntegration != null);
        var query = catalogue.First(s => s.Kind == SerSymbolKind.Method && s.Available).Name;
        var expected = await SerFindTool.FindAsync(query, 3);
        Assert.Equal(expected, await SerMcpTools.SerFind(query, 3));
        var function = SerFindTool.CreateAiFunction();
        Assert.Equal("ser_find", function.Name);
        var actual = await function.InvokeAsync(new AIFunctionArguments { ["query"] = query, ["limit"] = 3 });
        var text = actual is JsonElement json ? json.GetString() : actual?.ToString();
        Assert.Equal(expected, text);
        using var result = JsonDocument.Parse(expected);
        Assert.False(result.RootElement.GetProperty("UsedScorer").GetBoolean());
        Assert.Equal(query, result.RootElement.GetProperty("Results")[0].GetProperty("Symbol").GetProperty("Name").GetString());
    }
}
