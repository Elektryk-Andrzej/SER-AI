using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using EventHandler = SER.Code.EventSystem.EventHandler;

namespace SER_AI;

/// <summary>Inspect event handlers without loading LabAPI's server-only YAML converters.</summary>
internal static class ToolingEventCatalog
{
    public static void Initialize()
    {
        var assembly = typeof(LabApi.Events.Handlers.PlayerEvents).Assembly;
        using var stream = File.OpenRead(assembly.Location);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var events = new List<EventInfo>();
        foreach (var handle in metadata.TypeDefinitions)
        {
            var definition = metadata.GetTypeDefinition(handle);
            if (metadata.GetString(definition.Namespace) != "LabApi.Events.Handlers") continue;
            var name = metadata.GetString(definition.Name);
            var type = assembly.GetType("LabApi.Events.Handlers." + name, throwOnError: true)!;
            events.AddRange(type.GetEvents(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
                                          BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        }
        if (events.Count == 0)
            throw new InvalidDataException("No LabAPI event handlers were found in the deployed assembly.");
        EventHandler.Clear();
        EventHandler.AvailableEvents = events;
        EventHandler.LoadOptionalProjectMerEventsForTooling();
        EventHandler.LoadOptionalUcrEventsForTooling();
        BotLog.Info("Tooling.Events", $"Loaded {events.Count} LabAPI events without starting the game server.");
    }
}
