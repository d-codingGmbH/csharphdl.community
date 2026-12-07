using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog;

namespace CSharpHDL.Eda;

/// <summary>Neutral actual-current inputs. The trusted facade supplies original
/// compilation/source refresh; serialized material never supplies current authority.</summary>
public sealed record BoardEdaInput(HardwareModel CurrentModel,
    IReadOnlyDictionary<string, IrSourceFile> CurrentSources,
    IReadOnlyDictionary<string, string> OriginalBuffers,
    IReadOnlyDictionary<string, string> Buffers,
    VerilogEmission ExpandedExport, string SourceProducerFingerprint,
    string BoardPlanJson, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> Files);

public sealed record BoardEdaInstalledRoots(string OssRoot, string OssArchive, string OpenStaRoot);
public sealed class BoardEdaException(string code, string message) : Exception(message)
{ public string Code { get; } = code; }

/// <summary>Issued only by the actual trusted functional gate. Parsing a report
/// or computing InputBinding never creates this live prerequisite.</summary>
public sealed class BoardEdaFunctionalPrerequisite
{
    private sealed record Seal(string Input, string Report, Func<CancellationToken,bool> Validate);
    private static readonly ConditionalWeakTable<BoardEdaFunctionalPrerequisite, Seal> Live = new();
    private BoardEdaFunctionalPrerequisite(string report, string input)
    { ReportJson = report; InputIdentity = input; Identity = BoardEdaData.Hash(report); }
    public string ReportJson { get; }
    public string InputIdentity { get; }
    public string Identity { get; }
    internal static BoardEdaFunctionalPrerequisite Create(string reportJson, string inputIdentity, Func<CancellationToken,bool> validateOwned, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validateOwned);
        cancellationToken.ThrowIfCancellationRequested();
        BoardEdaData.Require(validateOwned(cancellationToken), "R1FunctionalOwnership");
        cancellationToken.ThrowIfCancellationRequested();
        BoardEdaData.Limit(reportJson, 16_777_216); BoardEdaData.HashShape(inputIdentity);
        var value = new BoardEdaFunctionalPrerequisite(reportJson, inputIdentity);
        Live.Add(value, new(inputIdentity, value.Identity, validateOwned)); return value;
    }
    internal bool Owned(string input,CancellationToken cancellationToken) => Live.TryGetValue(this, out var seal) && seal.Input == input &&
        seal.Report == Identity && BoardEdaData.Hash(ReportJson) == seal.Report && seal.Validate(cancellationToken);
    public static string InputBinding(string contentHash, string configurationHash, string sourceProducerFingerprint,
        IReadOnlyDictionary<string, string> originalBuffers, IReadOnlyDictionary<string, string> generatedBuffers)
    {
        foreach (string hash in new[] { contentHash, configurationHash, sourceProducerFingerprint }) BoardEdaData.HashShape(hash);
        return BoardEdaData.Identity(new { schema = "chdl.r1.functional-input.v1", profile = "m17-v1", schemaVersion = 4,
            semantics = "m17-semantics-v1", frontend = "m17-frontend-v1", contentHash, configurationHash,
            sourceProducerFingerprint, originals = BoardEdaData.SourceInventory(originalBuffers), generated = BoardEdaData.SourceInventory(generatedBuffers) });
    }
}

public static class BoardEdaInputBinding
{ public static string Identity(BoardEdaInput input) => BoardEdaData.Binding(input); }

public sealed record BoardEdaStageResult(string Stage, string Code, int? ExitCode, bool TerminationConfirmed,
    long ElapsedMilliseconds, string StdoutSha256, string StderrSha256, IReadOnlyList<EdaJobArtifact> Artifacts);

public sealed class BoardEdaRunResult
{
    internal BoardEdaRunResult(string code, string report, string workRoot, IReadOnlyList<BoardEdaStageResult> stages)
    { Code = code; ReportJson = report; WorkRoot = workRoot; Stages = stages; }
    public string Code { get; }
    public string ReportJson { get; }
    public string WorkRoot { get; }
    public IReadOnlyList<BoardEdaStageResult> Stages { get; }
    public bool Success => Code == "R1BuildVerified" && BoardEdaJobs.ValidateOwnedResult(this);
}

internal static class BoardEdaData
{
    internal const int JsonBytes = 16_777_216;
    internal const long OwnedBytes = 536_870_912;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static BoardEdaException Error(string code) => new(code, "Source-bound R1 EDA boundary: " + code + ".");
    internal static void Require([DoesNotReturnIf(false)] bool condition, string code) { if (!condition) throw Error(code); }
    internal static void Limit(string text, int max)
    { Require(text is not null && text.Length <= max && Utf8.GetByteCount(text) <= max, "R1InputLimit"); }
    internal static string Hash(string text) { Limit(text, 134_217_728); return Hash(Utf8.GetBytes(text)); }
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static void HashShape(string value) => Require(value is not null && value.Length == 64 &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "R1Hash");
    internal static string Json(object value, int max = JsonBytes)
    {
        string text = BoardEdaJson.Serialize(value,max); Limit(text, max);
        return BoardEdaJson.Canonical(CanonicalJson.Parse(text, max),max);
    }
    internal static JsonElement Parse(string text, int max = JsonBytes)
    { Limit(text, max); return CanonicalJson.Parse(text, max); }
    internal static string Identity(object value) => Hash(Json(value));
    internal static object[] SourceInventory(IReadOnlyDictionary<string, string> sources)
    {
        Require(sources is not null && sources.Count <= 64, "R1SourceLimit"); long bytes = 0;
        var rows = new List<object>(sources.Count);
        foreach (var pair in sources.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            EdaOfflinePlanner.CheckPath(pair.Key); Limit(pair.Value, 1_048_576);
            int length = Utf8.GetByteCount(pair.Value); bytes = checked(bytes + length);
            Require(bytes <= 16_777_216, "R1SourceLimit");
            rows.Add(new { path = pair.Key, sha256 = Hash(pair.Value), bytes = length });
        }
        return rows.ToArray();
    }
    internal static string Binding(BoardEdaInput input)
    {
        var generated = input.Buffers.Where(p => !input.OriginalBuffers.ContainsKey(p.Key))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        foreach (var pair in input.OriginalBuffers)
            Require(input.Buffers.TryGetValue(pair.Key, out string? actual) && actual == pair.Value, "R1OriginalBuffer");
        return BoardEdaFunctionalPrerequisite.InputBinding(IrIdentity.Hash(CanonicalIr.Serialize(input.CurrentModel)),
            input.CurrentModel.ConfigurationHash, input.SourceProducerFingerprint, input.OriginalBuffers, generated);
    }
}
