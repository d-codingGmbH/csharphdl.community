using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Eda;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Physical;

namespace CSharpHDL.Eda.ToolHost;

internal static class VivadoReferenceMain
{
    private const string ReferencePackage = "chdl.eda.vivado-reference-source.v1";
    private const string LargePackage = "chdl.eda.vivado-reference-source.v2";
    private const int ReferencePackageBytes = 8 * 1024 * 1024;
    private const int LargePackageBytes = 128 * 1024 * 1024;
    private sealed record Source(string Path, byte[] Utf8);
    private sealed record Package(string Schema, string CanonicalIr, string ExportIdentity, Source[] Sources);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<int> RunAsync(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, signal) => { signal.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            switch (args)
            {
                case ["vivado-reference-installation", var launcher, var executable]:
                    Console.WriteLine(JsonSerializer.Serialize(VivadoInstallation.Capture(launcher, executable, cancel.Token), Json));
                    return 0;
                case ["vivado-reference-plan" or "vivado-arty-smoke-plan", var package, var packageSha, var closure]:
                    Console.WriteLine(CanonicalJson.Canonical(Prepare(package, packageSha, closure,
                        args[0] == "vivado-arty-smoke-plan", cancel.Token).Document));
                    return 0;
                case ["vivado-reference-start" or "vivado-arty-smoke-start", var root, var launcher, var executable, var closure, var package, var packageSha]:
                    var plan = Prepare(package, packageSha, closure, args[0] == "vivado-arty-smoke-start", cancel.Token);
                    var result = await VivadoReferenceJob.StartAsync(plan, root, launcher, executable, cancel.Token).ConfigureAwait(false);
                    Console.WriteLine(JsonSerializer.Serialize(result, Json));
                    return result.State switch { "Completed" => 0, "Cancelled" => 130, _ => 42 };
                case ["vivado-reference-status", var root]:
                    Console.WriteLine(JsonSerializer.Serialize(VivadoReferenceJob.Status(root), Json));
                    return 0;
                case ["vivado-reference-cancel", var root, var attempt] when Guid.TryParseExact(attempt, "D", out Guid id):
                    VivadoReferenceJob.Cancel(root, id);
                    return 0;
                default:
                    return 2;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return 130; }
        catch (EdaJobException problem) { Console.Error.WriteLine($"REJECT {problem.Code}"); return 42; }
        catch (InvalidIrException) { Console.Error.WriteLine("REJECT VivadoReferenceCanonicalIr"); return 42; }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or ArgumentException or JsonException or FormatException or InvalidOperationException or ProtocolContractException)
        {
            Console.Error.WriteLine("REJECT VivadoReferenceInputOutput");
            return 42;
        }
        finally { Console.CancelKeyPress -= handler; }
    }

    private static VivadoReferencePlan Prepare(string path, string expected, string closure, bool pack, CancellationToken token)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <1 or > LargePackageBytes) throw PackageSize();
        byte[] data = new byte[(int)input.Length];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            var chunk = data.AsSpan(offset, Math.Min(65_536, data.Length - offset));
            input.ReadExactly(chunk);
            hash.AppendData(chunk);
            offset += chunk.Length;
        }
        if (data.Length > ReferencePackageBytes && !HasLargeSchema(data, token)) throw PackageSize();
        if (input.ReadByte() != -1 || Convert.ToHexStringLower(hash.GetHashAndReset()) != expected)
            throw new EdaJobException("VivadoReferencePackageIdentity", "Reference source package hash differs.");
        var package = JsonSerializer.Deserialize<Package>(data, Json);
        bool large = package?.Schema == LargePackage;
        int sourceLimit = large ? PhysicalVerilogProfile.LargeMaxSources : PhysicalVerilogProfile.MaxSources;
        int sourceFileBytes = large ? NativeLimits.MaximumSourceFileBytes : 1_048_576;
        if (package is not { Schema: ReferencePackage or LargePackage, Sources.Length: > 0, CanonicalIr: not null } ||
            package.Sources.Length > sourceLimit || (large && pack))
            throw new EdaJobException("VivadoReferencePackageShape", "Exact source and canonical IR required.");
        var textEncoding = new UTF8Encoding(false, true);
        var files = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        long sourceBytes = 0;
        foreach (var source in package.Sources)
        {
            token.ThrowIfCancellationRequested();
            if (source is not { Path: not null, Utf8.Length: > 0 } || source.Utf8.Length > sourceFileBytes)
                throw new EdaJobException("VivadoReferencePackageShape", "Exact source and canonical IR required.");
            sourceBytes += source.Utf8.Length;
            if (large && sourceBytes > NativeLimits.MaximumSourceCatalogBytes) throw PackageSize();
            files.Add(source.Path, IrSourceFile.FromText(source.Path, textEncoding.GetString(source.Utf8)));
            raw.Add(source.Path, Sha(source.Utf8));
        }
        var model = CanonicalIr.Deserialize(package.CanonicalIr, token);
        var export = PhysicalVerilogExporter.Export(model, files, raw,
            large ? PhysicalVerilogProfile.LargeId : PhysicalVerilogProfile.Id, token);
        token.ThrowIfCancellationRequested();
        if (large && !export.Success)
            throw new EdaJobException("VivadoPhysicalExport:" + export.Diagnostics[0].Code, "The exact large source model could not enter physical RTL export.");
        return pack
            ? VivadoReferencePlan.PrepareArtySmoke(export, package.ExportIdentity, closure)
            : VivadoReferencePlan.Prepare(export, package.ExportIdentity, closure);
    }

    private static bool HasLargeSchema(ReadOnlySpan<byte> data, CancellationToken token)
    {
        try
        {
            var reader = new Utf8JsonReader(data);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                token.ThrowIfCancellationRequested();
                bool schema = reader.ValueTextEquals("schema"u8);
                if (!reader.Read()) return false;
                if (schema) return reader.TokenType == JsonTokenType.String && reader.GetString() == LargePackage;
                reader.Skip();
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static EdaJobException PackageSize() =>
        new("VivadoReferencePackageSize", "Bounded reference source package required.");

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
