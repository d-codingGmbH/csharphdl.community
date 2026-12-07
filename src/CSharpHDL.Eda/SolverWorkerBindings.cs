using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Trusted physical installations selected by the local solver adapter.</summary>
public sealed record SolverWorkerRoots(string Ngspice, string Icarus, string Dotnet, string Python, string PythonSha256);

internal sealed class SolverWorkerBindings
{
    private static readonly JsonElement Profile = ReadProfile();
    private readonly Dictionary<string,string> root;
    private readonly SolverWorkerRoots paths;

    internal static string ProfileSha256 { get; } = CanonicalJson.Hash(Profile);
    internal static JsonElement ProfileDeclaration => Profile;
    internal string ScopeSha256 { get; }
    internal string Ivl => Path.Combine(root["icarus"], "lib/ivl");

    internal SolverWorkerBindings(SolverWorkerRoots roots)
    {
        string Physical(string path) => !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) && !path.Any(char.IsControl)
            ? Path.GetFullPath(path) : throw Error("SolverRegistrationPath");
        paths = roots with {Ngspice=Physical(roots.Ngspice), Icarus=Physical(roots.Icarus),
            Dotnet=Physical(roots.Dotnet), Python=Physical(roots.Python)};
        if (!IsSha256(paths.PythonSha256)) throw Error("SolverRegistrationHash");
        root = new(StringComparer.Ordinal) { ["ngspice"]=paths.Ngspice, ["icarus"]=paths.Icarus, ["dotnet"]=paths.Dotnet };
        ScopeSha256 = CanonicalJson.Hash(JsonSerializer.SerializeToElement(paths, Json));
    }

    internal EdaJobOptions JobOptions(string store, Guid owner) =>
        new(store, owner, paths.Python, paths.PythonSha256, [], new EdaJobPolicy());

    internal void Revalidate(CancellationToken token)
    {
        var host = Profile.GetProperty("host");
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw Error("SolverHostUnavailable");
        using var reader = XmlReader.Create("/System/Library/CoreServices/SystemVersion.plist",
            new XmlReaderSettings { DtdProcessing=DtdProcessing.Ignore, MaxCharactersInDocument=8192 });
        var values = XDocument.Load(reader).Descendants("key")
            .ToDictionary(key => key.Value, key => key.ElementsAfterSelf().FirstOrDefault()?.Value, StringComparer.Ordinal);
        if (values.GetValueOrDefault("ProductVersion") != host.GetProperty("version").GetString() ||
            values.GetValueOrDefault("ProductBuildVersion") != host.GetProperty("build").GetString() ||
            Ecp5JobRegistration.FileHash("/usr/lib/dyld", 16_777_216, token) != Profile.GetProperty("dyldSha256").GetString())
            throw Error("SolverHostUnavailable");
        foreach (var role in Profile.GetProperty("toolFiles").EnumerateObject())
        foreach (var member in role.Value.EnumerateObject())
        {
            var file = Path.Combine(root[role.Name], member.Name);
            if (!File.Exists(file)) throw Error("SolverToolMissing");
            if (Ecp5JobRegistration.FileHash(file, 134_217_728, token) != member.Value.GetString()) throw Error("SolverToolChanged");
        }
        if (!File.Exists(paths.Python)) throw Error("SolverGuardianRuntimeMissing");
        if (Ecp5JobRegistration.FileHash(paths.Python, 134_217_728, token) != paths.PythonSha256)
            throw Error("SolverGuardianRuntimeChanged");
    }

    internal EdaLocalWorker Worker(SolverWorkerKind stage)
    {
        (string role, string binary, string[] arguments) = stage switch
        {
            SolverWorkerKind.CompileHdl => ("icarus", "bin/iverilog", new[] {"-B", Ivl, "-g2001", "-s", "solver_job", "-o", "design.vvp", "input.v"}),
            SolverWorkerKind.RunHdl => ("icarus", "bin/vvp", new[] {"-N", "-M-", "-M", Ivl, "design.vvp"}),
            SolverWorkerKind.RunTransient => ("ngspice", "bin/ngspice", new[] {"-n", "-b", "request.cir"}),
            _ => throw Error("SolverWorkerKind")
        };
        return new(stage.ToString(), Path.Combine(root[role], binary),
            Profile.GetProperty("toolFiles").GetProperty(role).GetProperty(binary).GetString()!, arguments, role);
    }

    internal void ValidateCompiledHdl(string text)
    {
        var declared = Profile.GetProperty("icarusVpiModules").EnumerateArray()
            .Select(name => $":vpi_module \"{Path.Combine(Ivl, name.GetString()!)}\";");
        var observed = text.Split('\n').Where(line => line.StartsWith(":vpi_module ", StringComparison.Ordinal));
        if (!observed.SequenceEqual(declared, StringComparer.Ordinal)) throw Error("SolverHdlCompanions");
    }

    internal static bool IsSha256(string? value) => value is { Length:64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static JsonElement ReadProfile()
    {
        using var stream = typeof(SolverWorkerBindings).Assembly.GetManifestResourceStream("Solver.Profile.v1.json")!;
        using var contents = new MemoryStream();
        stream.CopyTo(contents);
        return CanonicalJson.Parse(contents.ToArray(), 16_384);
    }
}
