using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Mono.Cecil;
using AssemblyDefinition = Mono.Cecil.AssemblyDefinition;

if (args.Length != 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: Arm64Pack <published-directory>");
    return 2;
}

var root = Path.GetFullPath(args[0]);
var entries = new List<object>();
var converted = 0;
using var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(root);
resolver.AddSearchDirectory(Path.Combine(root, "references"));
try
{
    // Runtime package assets win over older fallback copies. Both paths must
    // agree, including Assembly-CSharp's publicized filename alias.
    foreach (var path in Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly))
    {
        var fallback = Path.Combine(root, "references", Path.GetFileName(path));
        if (File.Exists(fallback)) File.Copy(path, fallback, overwrite: true);
    }
    foreach (var path in Directory.EnumerateFiles(root, "*.dll", SearchOption.AllDirectories).Order())
    {
        var before = Inspect(path);
        if (before is null)
            throw new InvalidDataException($"Unexpected native Windows DLL: {path}");
        if (before.Machine is Machine.Amd64 or Machine.I386 && !before.Portable)
        {
            // These are managed game libraries built with PlatformTarget=x64.
            // Re-emit their IL as AnyCPU; never try to translate native code or
            // invalidate a signed assembly. Originals outside this output stay intact.
            if (!before.IlOnly || before.NativeHeader || before.Signed || before.NativeMethods)
                throw new InvalidDataException($"Cannot make {path} portable: native code or strong-name signature present.");

            var temp = path + ".portable";
            using (var assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { InMemory = true, AssemblyResolver = resolver }))
            {
                assembly.MainModule.Architecture = TargetArchitecture.I386;
                assembly.MainModule.Attributes &= ~(ModuleAttributes.Required32Bit | ModuleAttributes.Preferred32Bit);
                assembly.MainModule.Attributes |= ModuleAttributes.ILOnly;
                assembly.Write(temp);
            }
            var after = Inspect(temp)!;
            if (!after.Portable || before.Identity != after.Identity || before.ApiHash != after.ApiHash)
                throw new InvalidDataException($"Portable rewrite changed the assembly identity or API: {path}");
            File.Move(temp, path, overwrite: true);
            converted++;
        }
        // ReadyToRun encodes the target OS by XORing the PE machine value.
        // Linux ARM64 runtime assemblies use AA64 ^ 7B79 = D11D.
        else if (!before.Portable && before.Machine != Machine.Arm64 && (ushort)before.Machine != 0xD11D)
        {
            throw new InvalidDataException($"Unsupported managed assembly architecture: {path}: {before.Machine}");
        }

        var final = Inspect(path)!;
        entries.Add(new {
            path = Path.GetRelativePath(root, path).Replace('\\', '/'),
            final.Identity,
            originalMachine = before.Machine.ToString(),
            machine = final.Machine.ToString(),
            final.Portable,
            sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
            final.References
        });
    }

    // These directly referenced APIs must be provided by the bot's primary load
    // directory, not an older fallback copy under references/.
    var ser = Inspect(Path.Combine(root, "SER.dll"))!;
    foreach (var name in new[] { "LabApi", "Exiled.API", "Exiled.Loader", "YamlDotNet" })
    {
        var required = ser.References.SingleOrDefault(r => r.Name == name);
        if (required is null) continue;
        var deployed = Inspect(Path.Combine(root, name + ".dll"))!;
        if (Version.Parse(deployed.Version) < Version.Parse(required.Version))
            throw new InvalidDataException($"SER requires {name} {required.Version}, deployed {deployed.Version}.");
    }

    // A leftover signed/architecture-bound DLL in a fallback directory can hide
    // until an uncommon tool runs. Scan the entire package, not just startup deps.
    foreach (var path in Directory.EnumerateFiles(root, "*.so", SearchOption.AllDirectories))
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 20 || bytes[0] != 0x7f || bytes[1] != 'E' || bytes[2] != 'L' || bytes[3] != 'F' ||
            bytes[4] != 2 || bytes[5] != 1 || BitConverter.ToUInt16(bytes, 18) != 183)
            throw new InvalidDataException($"Native library is not Linux ARM64 ELF: {path}");
    }

    File.WriteAllText(Path.Combine(root, "arm64-audit.json"), JsonSerializer.Serialize(new {
        runtime = "linux-arm64",
        convertedAssemblies = converted,
        managedAssemblies = entries,
        note = "Static architecture and identity checks only. Run ./SER-AI self-test on the target to verify execution."
    }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"ARM64 package audit passed: {entries.Count} managed DLLs, {converted} converted to AnyCPU; native .so files are ARM64.");
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception);
    return 1;
}

static AssemblyInfo? Inspect(string path)
{
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    if (!pe.HasMetadata || pe.PEHeaders.CorHeader is null) return null;
    var metadata = pe.GetMetadataReader();
    var definition = metadata.GetAssemblyDefinition();
    var flags = pe.PEHeaders.CorHeader.Flags;
    var machine = pe.PEHeaders.CoffHeader.Machine;
    var nativeMethods = metadata.MethodDefinitions.Any(handle => {
        var method = metadata.GetMethodDefinition(handle);
        return (method.ImplAttributes & System.Reflection.MethodImplAttributes.CodeTypeMask) == System.Reflection.MethodImplAttributes.Native;
    });
    // Compare names and signatures independently of metadata token reordering.
    using var assembly = AssemblyDefinition.ReadAssembly(path);
    var api = string.Join('\n', assembly.MainModule.GetTypes().SelectMany(t =>
        new[] { "T:" + t.FullName }.Concat(t.Methods.Select(m => "M:" + m.FullName)).Concat(t.Fields.Select(f => "F:" + f.FullName)))
        .Order(StringComparer.Ordinal));
    var refs = metadata.AssemblyReferences.Select(h => {
        var reference = metadata.GetAssemblyReference(h);
        return new AssemblyReference(metadata.GetString(reference.Name), reference.Version.ToString());
    }).OrderBy(r => r.Name, StringComparer.Ordinal).ToArray();
    return new AssemblyInfo(
        assembly.FullName, definition.Version.ToString(), machine,
        flags.HasFlag(CorFlags.ILOnly), pe.PEHeaders.CorHeader.ManagedNativeHeaderDirectory.Size != 0,
        flags.HasFlag(CorFlags.StrongNameSigned) || !definition.PublicKey.IsNil, nativeMethods,
        machine == Machine.I386 && flags.HasFlag(CorFlags.ILOnly) && !flags.HasFlag(CorFlags.Requires32Bit) && !flags.HasFlag(CorFlags.Prefers32Bit),
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(api))), refs);
}

record AssemblyReference(string Name, string Version);
record AssemblyInfo(string Identity, string Version, Machine Machine, bool IlOnly, bool NativeHeader, bool Signed, bool NativeMethods, bool Portable, string ApiHash, AssemblyReference[] References);
