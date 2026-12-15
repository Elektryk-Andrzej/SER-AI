using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace SER_AI;

internal static partial class LabApiKnowledgeStore
{
    private const int MaxOutputCharacters = 12_000;
    private static readonly Lazy<LabApiIndex> Index = new(BuildIndex, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string Search(string query)
    {
        if (!SerAiConfiguration.Current.EnableLabApiKnowledge)
            return "Deployed LabAPI knowledge is disabled by configuration.";
        if (string.IsNullOrWhiteSpace(query))
            return "A non-empty LabAPI search query is required.";

        var index = Index.Value;
        if (index.Entries.Count == 0)
            return "No public LabAPI symbols could be extracted from the deployed assembly.";

        var normalizedQuery = Normalize(query);
        var terms = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var results = index.Entries
            .Select(entry => new { Entry = entry, Score = Score(entry, normalizedQuery, terms) })
            .Where(result => result.Score > 0)
            .OrderByDescending(result => result.Score)
            .ThenBy(result => result.Entry.TypeName, StringComparer.Ordinal)
            .ThenBy(result => result.Entry.Display, StringComparer.Ordinal)
            .Take(12)
            .ToList();

        var output = new StringBuilder();
        output.AppendLine("Authoritative deployed LabAPI symbol data:");
        output.AppendLine($"Assembly: {index.AssemblyName} {index.Version}");
        output.AppendLine($"Path: {index.AssemblyPath}");
        output.AppendLine("Signatures are extracted by reflection from the installed DLL; examples and behavior still require source-level reasoning.");

        if (results.Count == 0)
        {
            output.AppendLine($"No public symbol matched '{query}'.");
            return output.ToString();
        }

        foreach (var result in results)
        {
            output.AppendLine();
            output.AppendLine($"- {result.Entry.Kind}: {result.Entry.Display}");
        }

        return Trim(output.ToString());
    }

    public static string DescribeType(string typeName)
    {
        if (!SerAiConfiguration.Current.EnableLabApiKnowledge)
            return "Deployed LabAPI knowledge is disabled by configuration.";
        if (string.IsNullOrWhiteSpace(typeName))
            return "A LabAPI type name is required.";

        var index = Index.Value;
        var type = index.Types
            .OrderByDescending(candidate =>
                candidate.FullName?.Equals(typeName, StringComparison.OrdinalIgnoreCase) == true ? 100 :
                candidate.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase) ? 90 :
                candidate.FullName?.EndsWith('.' + typeName, StringComparison.OrdinalIgnoreCase) == true ? 80 :
                candidate.FullName?.Contains(typeName, StringComparison.OrdinalIgnoreCase) == true ? 30 : 0)
            .FirstOrDefault(candidate =>
                candidate.Name.Contains(typeName, StringComparison.OrdinalIgnoreCase) ||
                candidate.FullName?.Contains(typeName, StringComparison.OrdinalIgnoreCase) == true);

        if (type is null)
            return $"No public type in deployed LabAPI {index.Version} matched '{typeName}'. Use labapi_search for discovery.";

        var output = new StringBuilder();
        output.AppendLine("Authoritative deployed LabAPI type data:");
        output.AppendLine($"Assembly: {index.AssemblyName} {index.Version}");
        output.AppendLine($"Type: {FormatTypeDeclaration(type)}");
        if (type.BaseType is not null && type.BaseType != typeof(object))
            output.AppendLine($"Base type: {FormatTypeName(type.BaseType)}");

        var interfaces = type.GetInterfaces().Select(FormatTypeName).Order(StringComparer.Ordinal).ToList();
        if (interfaces.Count > 0)
            output.AppendLine($"Interfaces: {string.Join(", ", interfaces)}");

        output.AppendLine();
        output.AppendLine("Public members:");
        foreach (var member in GetDeclaredPublicMembers(type).Take(160))
            output.AppendLine($"- {member.Kind}: {member.Display}");

        return Trim(output.ToString());
    }

    public static string GetStatus()
    {
        if (!SerAiConfiguration.Current.EnableLabApiKnowledge)
            return "LabAPI knowledge disabled";
        var index = Index.Value;
        return $"LabAPI {index.Version}: {index.Types.Count} public types, {index.Entries.Count} indexed symbols ({index.AssemblyPath})";
    }

    private static LabApiIndex BuildIndex()
    {
        try
        {
            var assembly = LoadLabApiAssembly();
            var types = GetLoadableTypes(assembly)
                .Where(static type => type.IsPublic || type.IsNestedPublic)
                .OrderBy(static type => type.FullName, StringComparer.Ordinal)
                .ToList();
            var entries = new List<LabApiEntry>();
            foreach (var type in types)
            {
                var typeDisplay = FormatTypeDeclaration(type);
                entries.Add(new LabApiEntry("type", type.FullName ?? type.Name, typeDisplay, Normalize(typeDisplay)));
                try
                {
                    entries.AddRange(GetDeclaredPublicMembers(type));
                }
                catch (Exception exception)
                {
                    BotLog.Warning("Knowledge.LabApi.Type", $"type={type.FullName} error={exception.Message}");
                }
            }

            var result = new LabApiIndex(
                assembly.GetName().Name ?? "LabApi",
                assembly.GetName().Version?.ToString() ?? "unknown",
                assembly.Location,
                types,
                entries);
            BotLog.Info("Knowledge.LabApi.Index", $"types={types.Count} symbols={entries.Count} version={result.Version} path={result.AssemblyPath}");
            return result;
        }
        catch (Exception exception)
        {
            BotLog.Error("Knowledge.LabApi.Index", exception);
            return new LabApiIndex("LabApi", "unavailable", string.Empty, [], []);
        }
    }

    private static Assembly LoadLabApiAssembly()
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => assembly.GetName().Name?.Equals("LabApi", StringComparison.OrdinalIgnoreCase) == true);
        if (loaded is not null)
            return loaded;

        foreach (var path in GetAssemblyCandidates())
        {
            if (File.Exists(path))
                return Assembly.LoadFrom(path);
        }

        return Assembly.Load("LabApi");
    }

    private static IEnumerable<string> GetAssemblyCandidates()
    {
        foreach (var root in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var directory = new DirectoryInfo(root);
            for (var i = 0; i < 6 && directory is not null; i++, directory = directory.Parent)
            {
                yield return Path.Combine(directory.FullName, "LabApi.dll");
                yield return Path.Combine(directory.FullName, "references", "LabApi.dll");
            }
        }

        foreach (var envVar in new[] { "SL_REFERENCES", "SL_DEV_REFERENCES" })
        {
            var envPath = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(envPath))
                yield return Path.Combine(envPath, "LabApi.dll");
        }
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            foreach (var loaderException in exception.LoaderExceptions.Where(static item => item is not null))
                BotLog.Warning("Knowledge.LabApi.Loader", loaderException!.Message);
            return exception.Types.Where(static type => type is not null).Select(static type => type!);
        }
    }

    private static IEnumerable<LabApiEntry> GetDeclaredPublicMembers(Type type)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var constructor in type.GetConstructors(flags))
            yield return CreateEntry(type, "constructor", $"{FormatTypeName(type)}({FormatParameters(constructor.GetParameters())})");

        foreach (var method in type.GetMethods(flags).Where(static method => !method.IsSpecialName))
        {
            var generic = method.IsGenericMethodDefinition
                ? $"<{string.Join(", ", method.GetGenericArguments().Select(static argument => argument.Name))}>"
                : string.Empty;
            yield return CreateEntry(
                type,
                "method",
                $"{FormatTypeName(method.ReturnType)} {type.FullName}.{method.Name}{generic}({FormatParameters(method.GetParameters())})");
        }

        foreach (var property in type.GetProperties(flags))
        {
            var accessors = $"{{ {(property.CanRead ? "get; " : string.Empty)}{(property.CanWrite ? "set; " : string.Empty)}}}";
            var indexParameters = property.GetIndexParameters();
            var name = indexParameters.Length == 0
                ? property.Name
                : $"this[{FormatParameters(indexParameters)}]";
            yield return CreateEntry(type, "property", $"{FormatTypeName(property.PropertyType)} {type.FullName}.{name} {accessors}");
        }

        foreach (var eventInfo in type.GetEvents(flags))
            yield return CreateEntry(type, "event", $"event {FormatTypeName(eventInfo.EventHandlerType!)} {type.FullName}.{eventInfo.Name}");

        foreach (var field in type.GetFields(flags))
        {
            var prefix = field.IsLiteral ? "const " : field.IsInitOnly ? "readonly " : string.Empty;
            yield return CreateEntry(type, field.IsLiteral ? "enum/constant" : "field", $"{prefix}{FormatTypeName(field.FieldType)} {type.FullName}.{field.Name}");
        }
    }

    private static LabApiEntry CreateEntry(Type type, string kind, string display) =>
        new(kind, type.FullName ?? type.Name, display, Normalize(display));

    private static string FormatTypeDeclaration(Type type)
    {
        var kind = type.IsEnum ? "enum" : type.IsInterface ? "interface" : type.IsValueType ? "struct" : "class";
        return $"public {kind} {type.FullName ?? type.Name}";
    }

    private static string FormatParameters(IEnumerable<ParameterInfo> parameters) => string.Join(
        ", ",
        parameters.Select(parameter =>
        {
            var modifier = parameter.ParameterType.IsByRef
                ? parameter.IsOut ? "out " : parameter.IsIn ? "in " : "ref "
                : string.Empty;
            var parameterType = parameter.ParameterType.IsByRef
                ? parameter.ParameterType.GetElementType()!
                : parameter.ParameterType;
            var optional = parameter.HasDefaultValue ? $" = {FormatDefaultValue(parameter.DefaultValue)}" : string.Empty;
            return $"{modifier}{FormatTypeName(parameterType)} {parameter.Name}{optional}";
        }));

    private static string FormatDefaultValue(object? value) => value switch
    {
        null => "null",
        string text => $"\"{text}\"",
        bool boolean => boolean ? "true" : "false",
        _ => value.ToString() ?? "default"
    };

    private static string FormatTypeName(Type type)
    {
        if (type.IsArray)
            return FormatTypeName(type.GetElementType()!) + "[]";
        if (type.IsGenericParameter)
            return type.Name;
        if (!type.IsGenericType)
            return type.FullName ?? type.Name;

        var name = (type.GetGenericTypeDefinition().FullName ?? type.Name).Split('`')[0];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(FormatTypeName))}>";
    }

    private static int Score(LabApiEntry entry, string query, IReadOnlyList<string> terms)
    {
        var score = entry.SearchText.Equals(query, StringComparison.Ordinal) ? 100 : 0;
        score += entry.SearchText.Contains(query, StringComparison.Ordinal) ? 35 : 0;
        foreach (var term in terms)
        {
            if (entry.SearchText.Contains(term, StringComparison.Ordinal))
                score += term.Length >= 5 ? 8 : 4;
        }

        return score;
    }

    private static string Normalize(string value)
    {
        var spaced = CamelCaseBoundaryRegex().Replace(value, "$1 $2");
        return NonWordRegex().Replace(spaced.ToLowerInvariant(), " ").Trim();
    }

    private static string Trim(string value) => value.Length <= MaxOutputCharacters
        ? value
        : value[..MaxOutputCharacters].TrimEnd() + "\n[truncated]";

    [GeneratedRegex("([a-z0-9])([A-Z])", RegexOptions.Compiled)]
    private static partial Regex CamelCaseBoundaryRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}_]+", RegexOptions.Compiled)]
    private static partial Regex NonWordRegex();

    private sealed record LabApiIndex(
        string AssemblyName,
        string Version,
        string AssemblyPath,
        List<Type> Types,
        List<LabApiEntry> Entries);

    private sealed record LabApiEntry(string Kind, string TypeName, string Display, string SearchText);
}
