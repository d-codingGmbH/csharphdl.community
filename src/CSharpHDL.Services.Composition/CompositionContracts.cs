using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Composition;

/// <summary>Operator-owned registrations. No wire request supplies a path, assembly, source buffer or schedule.</summary>
public sealed class CompositionProjectOptions
{
    public required string WorkspaceRoot { get; init; }
    public required string ProjectPath { get; init; }
    public required string SelectionBundlePath { get; init; }
    public required string CompilerInputsPath { get; init; }
    public required string ScenarioCatalogPath { get; init; }
    public required string WorkspaceStatePath { get; init; }
    public string SelectionKind { get; init; } = "composition";
    internal bool Sustained => SelectionKind == "sustained-composition";
}

internal sealed record CompositionWorkspaceState(string OwnerId, string Generation, bool Dirty);
internal sealed record CompositionCurrentFile(string Path, string PhysicalPath, string Text, string Sha256, int Bytes,
    string? BaselineSha256, string OriginalLanguage, string? BaselineMigrationMapSha256)
{
    public bool EditedSinceBaseline => BaselineSha256 is not null && BaselineSha256 != Sha256;
}
internal sealed record CompositionScenario(string Id, IReadOnlyDictionary<string, RuntimeValue> Seeds,
    IReadOnlyList<RuntimeInputEvent> Events, string Identity);
internal sealed record CompositionDomainBinding(string DomainId, string ClockId, string Role);
internal sealed record CompositionPosition(int FrameOrdinal, int SampleOrdinal, string TimeFs, string Phase, int Delta,
    string InstanceId, string StorageId, string? DomainId, string? ClockId);

internal static class CompositionData
{
    internal const int SustainedModelBytes = 33_554_432;
    internal const int SustainedStorage = 8192;
    internal const int SustainedHistoryFrames = 32768;
    internal const int SustainedScenarioBytes = 4_194_304;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal static void Need(bool value, string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest)
        => ServiceWire.Require(value, code, message, outcome);
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string HashObject(object value) => CanonicalJson.Hash(JsonSerializer.SerializeToElement(value, Json));
    internal static void Closed(JsonElement value, params string[] fields)
        => Need(value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == fields.Length &&
            fields.All(name => value.TryGetProperty(name, out _)), "RequestShape", "Closed complete typed data required.");
    internal static string Text(JsonElement value, string name, int maximum = 192)
    {
        Need(value.TryGetProperty(name, out var row) && row.ValueKind == JsonValueKind.String, "RequestShape", "A typed string field is required.");
        string text = row.GetString()!;
        Need(text.Length is > 0 && text.Length <= maximum && !text.Any(char.IsControl), "RequestShape", "A bounded nonempty string is required."); return text;
    }
    internal static string? NullableText(JsonElement value, string name, int maximum = 192)
    { Need(value.TryGetProperty(name, out var row), "RequestShape", "An explicit nullable field is required."); return row.ValueKind == JsonValueKind.Null ? null : Text(value, name, maximum); }
    internal static int Number(JsonElement value, string name, int minimum, int maximum)
    { Need(value.TryGetProperty(name, out var row) && row.TryGetInt32(out int n) && n >= minimum && n <= maximum, "RequestShape", "A bounded integer field is required."); return row.GetInt32(); }
    internal static string Decimal(JsonElement value, string name)
    {
        string text = Text(value, name, 39);
        Need(UInt128.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n.ToString(CultureInfo.InvariantCulture) == text,
            "UnsignedEncoding", "Canonical UInt128 decimal text is required."); return text;
    }
    internal static string[] Ids(JsonElement value, string name, int maximum = 64)
    {
        Need(value.TryGetProperty(name, out var rows) && rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() is > 0 && rows.GetArrayLength() <= maximum,
            "SelectionLimit", "A finite nonempty identity selection is required.");
        var ids = rows.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : "").ToArray();
        Need(ids.All(v => v.Length is > 0 and <= 192 && !v.Any(char.IsControl)) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Length,
            "Selection", "Distinct bounded actual identities required."); return ids;
    }
    internal static byte[] Read(string path, int maximum)
    {
        TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); long expected = file.Length;
        Need(expected is > 0 && expected <= maximum, "InputLimit", "Trusted input exceeds its finite bound.", TraceOperationResult.ResourceLimit);
        var bytes = new byte[checked((int)expected) + 1]; int at = 0, count;
        while (at < bytes.Length && (count = file.Read(bytes, at, bytes.Length - at)) != 0) at += count;
        Need(at == expected && file.Length == expected && new FileInfo(path).Length == expected, "SourceChanged", "Input changed during bounded read.", TraceOperationResult.Stale);
        return bytes.AsSpan(0, at).ToArray();
    }
    internal static string FileHash(string path, int maximum = 67108864)
    {
        TraceFileBoundary.RejectLinks(path);
        using var file = File.OpenRead(path);
        long expected = file.Length;
        Need(expected is > 0 && expected <= maximum, "InputLimit", "Trusted input exceeds its finite bound.", TraceOperationResult.ResourceLimit);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        long bytes = 0;
        int count;
        while ((count = file.Read(buffer)) != 0)
        {
            bytes += count;
            Need(bytes <= expected, "SourceChanged", "Input changed during bounded read.", TraceOperationResult.Stale);
            hash.AppendData(buffer[..count]);
        }
        Need(bytes == expected && file.Length == expected && new FileInfo(path).Length == expected, "SourceChanged", "Input changed during bounded read.", TraceOperationResult.Stale);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    internal static string Relative(string value) => IrIdentity.RelativePath(value);
    internal static string WorkspacePath(string root, string relative)
    {
        string path = Path.GetFullPath(Path.Combine(root, Relative(relative)));
        Need(path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal), "ForeignWorkspace", "Selection must remain in its trusted workspace.", TraceOperationResult.ForeignContext);
        TraceFileBoundary.RejectLinks(path); return path;
    }
    internal static CompositionWorkspaceState State(string path)
    {
        var value = CanonicalJson.Parse(Read(path, 4096), 4096); Closed(value, "schema", "ownerId", "generation", "dirty");
        Need(Text(value, "schema") == "chdl.services.m32.workspace-state.v1", "WorkspaceState", "The exact M32 workspace-state schema is required.");
        string generation = Decimal(value, "generation"); Need(generation != "0" && value.GetProperty("dirty").ValueKind is JsonValueKind.True or JsonValueKind.False,
            "WorkspaceState", "A positive generation and typed dirty state are required.");
        return new(Text(value, "ownerId"), generation, value.GetProperty("dirty").GetBoolean());
    }
    internal static RuntimeLimits RuntimeLimits(bool sustained = false)
        => new(maxCanonicalChars: sustained ? SustainedModelBytes : 2097152, maxEvents: 8192, maxTimestamps: 4096, maxObservations: 16384,
            maxObservationBits: 268435456, maxWork: 1000000000, deltaBudget: 32);
    internal static ServiceContractException Map(Exception error) => error switch
    {
        ServiceContractException e => e,
        ProtocolContractException e => new(e.Code, "Malformed bounded service data.", e.Code == "PayloadLimit" ? TraceOperationResult.ResourceLimit : TraceOperationResult.InvalidRequest),
        TraceContractException e => new(e.Code, "Trusted source boundary rejected access.", e.Outcome),
        OperationCanceledException => new("Canceled", "The owning operation was canceled.", TraceOperationResult.Canceled),
        InvalidIrException e => new(e.Findings.Any(f => f.Code == "ResourceLimit") ? "ResourceLimit" : "CurrentSourceRejected", "Actual current source verification rejected admission.", e.Findings.Any(f => f.Code == "ResourceLimit") ? TraceOperationResult.ResourceLimit : TraceOperationResult.Stale),
        RuntimeException e => new(e.Diagnostic.Code, "Actual native admission or execution rejected the operation.", e.Failure == RuntimeFailure.Canceled ? TraceOperationResult.Canceled : e.Failure == RuntimeFailure.ResourceLimit ? TraceOperationResult.ResourceLimit : TraceOperationResult.Incomplete),
        DecoderFallbackException => new("SourceEncoding", "Actual source requires strict UTF8.", TraceOperationResult.Stale),
        IOException or UnauthorizedAccessException => new("ResourceUnavailable", "A trusted current input is unavailable.", TraceOperationResult.Unavailable),
        _ => new("MalformedSelection", "The closed current selection could not be admitted.", TraceOperationResult.InvalidRequest)
    };
}
