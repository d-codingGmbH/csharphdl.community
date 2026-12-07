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
        if (input.Length is <1 or >8_388_608) throw new EdaJobException("VivadoReferencePackageSize", "Bounded reference source package required.");
        byte[] data = new byte[(int)input.Length];
        input.ReadExactly(data);
        if (input.ReadByte() != -1 || Sha(data) != expected) throw new EdaJobException("VivadoReferencePackageIdentity", "Reference source package hash differs.");
        var package = JsonSerializer.Deserialize<Package>(data, Json);
        if (package is not { Schema: "chdl.eda.vivado-reference-source.v1", Sources.Length: >= 1 and <= 64, CanonicalIr: not null } ||
            package.Sources.Any(s => s is null || s.Path is null || s.Utf8 is not { Length: > 0 and <= 1_048_576 }))
            throw new EdaJobException("VivadoReferencePackageShape", "Exact source and canonical IR required.");
        var textEncoding = new UTF8Encoding(false, true);
        var files = package.Sources.ToDictionary(s => s.Path, s => IrSourceFile.FromText(s.Path, textEncoding.GetString(s.Utf8)), StringComparer.Ordinal);
        var raw = package.Sources.ToDictionary(s => s.Path, s => Sha(s.Utf8), StringComparer.Ordinal);
        var model = CanonicalIr.Deserialize(package.CanonicalIr, token);
        var export = PhysicalVerilogExporter.Export(model, files, raw, PhysicalVerilogProfile.Id, token);
        return pack
            ? VivadoReferencePlan.PrepareArtySmoke(export, package.ExportIdentity, closure)
            : VivadoReferencePlan.Prepare(export, package.ExportIdentity, closure);
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
