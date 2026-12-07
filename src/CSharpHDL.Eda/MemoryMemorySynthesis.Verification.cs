using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CSharpHDL.Eda;

public sealed record MemorySynthesisVerificationResult(bool Success, string Code, string ReportJson,
    IReadOnlyDictionary<string, int> CellCounts, string? MappingIdentity);

/// <summary>Bounded pure reconciliation of raw mapped objects with a source-bound
/// plan. A passing report is data; only the separate owned producer grants actual
/// process authority. No DP16KD behavior, startup, timing or device claim is made.</summary>
public static partial class MemorySynthesisVerification
{
    private const int MappedBytes = 67108864, LogBytes = 16777216, OwnedBytes = 134217728;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions ReportOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static MemorySynthesisVerificationResult Verify(MemorySynthesisVerificationInput input,
        CancellationToken cancellationToken = default, long availableOwnedWorkBytes = OwnedBytes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(input.Plan);
            Require(availableOwnedWorkBytes is >= 1 and <= OwnedBytes, "VerificationWorkBytes");
            var budget = new VerificationBudget(cancellationToken);
            Require(input.ContextJson.Length is > 0 and <= 65536 && input.MappedJson.Length > 0 && input.MappedVerilog.Length > 0 && input.StatisticsJson.Length > 0, "MissingMappedArtifact");
            Require((long)input.MappedJson.Length + input.MappedVerilog.Length <= MappedBytes && input.StatisticsJson.Length <= LogBytes, "MappedArtifactLimit");
            Require((long)input.Stdout.Length + input.Stderr.Length <= LogBytes, "SynthesisLogLimit");
            long rawBytes = (long)input.ContextJson.Length + input.MappedJson.Length + input.MappedVerilog.Length + input.StatisticsJson.Length + input.Stdout.Length + input.Stderr.Length;
            // Include original raw buffers, immutable verification snapshots,
            // UTF-16 mapped text and conservative DOM token metadata. Bounds
            // are composed before creating any copies or DOM allocations.
            long owned = checked(rawBytes * 2 + input.MappedVerilog.Length * 2L + StrictUtf8.GetByteCount(input.Plan.PhysicalVerilog) * 2L);
            Require(owned <= availableOwnedWorkBytes, "VerificationWorkBytes");
            var contextBytes = Snapshot(input.ContextJson, budget); var jsonBytes = Snapshot(input.MappedJson, budget);
            var statsBytes = Snapshot(input.StatisticsJson, budget); var verilogBytes = Snapshot(input.MappedVerilog, budget);
            var stdoutBytes = Snapshot(input.Stdout, budget); var stderrBytes = Snapshot(input.Stderr, budget);
            long maximumTokens = (availableOwnedWorkBytes - owned) / 64;
            long tokens = Scan(contextBytes, budget, maximumTokens);
            tokens += Scan(jsonBytes, budget, maximumTokens - tokens);
            tokens += Scan(statsBytes, budget, maximumTokens - tokens);
            using var contextDocument = JsonDocument.Parse(contextBytes, new() { MaxDepth = 64 });
            using var mappedDocument = JsonDocument.Parse(jsonBytes, new() { MaxDepth = 64 });
            using var statisticsDocument = JsonDocument.Parse(statsBytes, new() { MaxDepth = 64 });
            var hashes = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
            { ["mappedJson"] = Hash(jsonBytes), ["statisticsJson"] = Hash(statsBytes), ["mappedVerilog"] = Hash(verilogBytes),
                ["stdout"] = Hash(stdoutBytes), ["stderr"] = Hash(stderrBytes) });
            input.Plan.ValidateVerificationContext(contextDocument.RootElement, hashes);
            var lengths = new Dictionary<string, int>(StringComparer.Ordinal)
            { ["mappedJson"] = jsonBytes.Length, ["statisticsJson"] = statsBytes.Length, ["mappedVerilog"] = verilogBytes.Length,
                ["stdout"] = stdoutBytes.Length, ["stderr"] = stderrBytes.Length };
            foreach (var length in lengths)
                Require(contextDocument.RootElement.GetProperty("artifacts").GetProperty(length.Key).GetProperty("bytes").GetInt64() == length.Value, "RawArtifactBytes");
            budget.Charge();
            var inspected = Inspect(mappedDocument.RootElement, statisticsDocument.RootElement,
                input.Plan.Kernel.ReadPort.CollisionMode!.Value.ToString(), input.Plan.Kernel.Image.ImageWords, budget);
            string mappedVerilog = StrictUtf8.GetString(verilogBytes);
            Require(Regex.IsMatch(mappedVerilog, @"\bmodule\s+chdl_m16_memory\s*\(", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) &&
                mappedVerilog.Contains("DP16KD", StringComparison.Ordinal), "MappedVerilogClosure");
            budget.Charge();
            string contextHash = Hash(contextBytes);
            string identity = Hash(StrictUtf8.GetBytes(JsonSerializer.Serialize(new { planHash = input.Plan.Identity,
                contextHash, artifacts = hashes, counts = inspected.Counts, primitiveId = inspected.PrimitiveId,
                initializationBits = inspected.InitializationBits, controlIdentities = inspected.ControlIdentities }, ReportOptions)));
            string report = JsonSerializer.Serialize(new { schema = "chdl.m16.memory-synthesis-verification.v1", success = true,
                code = "MappedStructureVerified", mappingIdentity = identity, planHash = input.Plan.Identity,
                goalHash = input.Plan.GoalHash, profileHash = input.Plan.ProfileHash, contextHash, artifacts = hashes,
                stage = "MappedSynthesis", units = "ReachablePrimitiveCountsConfigurationAndBitEndpoints",
                cellCounts = inspected.Counts, reachableCells = inspected.Counts.Values.Sum(), primitiveId = inspected.PrimitiveId,
                initializationBitsCompared = inspected.InitializationBits, endpointIdentitiesChecked = inspected.ControlIdentities,
                adapterFlipFlopsChecked = inspected.CheckedFlipFlops, evidenceAuthority = "PureDataReconciliation",
                ownedProducer = false, mappedFunctional = "NotEvaluated", physicalStartup = "NotEvaluated",
                timing = "NotEvaluated", placeRoute = "NotEvaluated", device = "NotEvaluated" }, ReportOptions);
            return new(true, "MappedStructureVerified", report, inspected.Counts, identity);
        }
        catch (VerificationError error) { return Failure(error.Code); }
        catch (EdaJobException error) { return Failure(error.Code); }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        { return Failure("MalformedMappedInput"); }
    }
    private static MemorySynthesisVerificationResult Failure(string code)
    {
        var empty = new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal));
        return new(false, code, JsonSerializer.Serialize(new { schema = "chdl.m16.memory-synthesis-verification.v1", success = false,
            code, evidenceAuthority = "PureDataReconciliation", ownedProducer = false, mappedFunctional = "NotEvaluated",
            physicalStartup = "NotEvaluated", timing = "NotEvaluated", placeRoute = "NotEvaluated", device = "NotEvaluated" }, ReportOptions), empty, null);
    }
    private static byte[] Snapshot(ReadOnlyMemory<byte> bytes, VerificationBudget budget)
    { budget.Charge(); return bytes.ToArray(); }
    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static long Scan(ReadOnlySpan<byte> json, VerificationBudget budget, long maximumTokens)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 64 });
        var objects = new Stack<HashSet<string>?>(); long tokens = 0;
        while (reader.Read())
        {
            budget.Charge(); Require(tokens < maximumTokens, "VerificationWorkBytes"); tokens++;
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject: objects.Push(new(StringComparer.Ordinal)); break;
                case JsonTokenType.StartArray: objects.Push(null); break;
                case JsonTokenType.EndArray: case JsonTokenType.EndObject: objects.Pop(); break;
                case JsonTokenType.PropertyName:
                    Require(reader.ValueSpan.Length <= 4096 && objects.Peek() is { } properties && properties.Add(reader.GetString()!), "DuplicateOrExcessiveJsonKey"); break;
                case JsonTokenType.String: Require(reader.ValueSpan.Length <= 1048576, "NetlistStringLimit"); break;
            }
        }
        Require(tokens > 0 && objects.Count == 0, "MappedJsonShape"); return tokens;
    }
    private static void Require([DoesNotReturnIf(false)] bool condition, string code) { if (!condition) throw new VerificationError(code); }
    private sealed class VerificationError(string code) : Exception(code) { internal string Code { get; } = code; }
    private sealed class VerificationBudget(CancellationToken token)
    {
        private readonly Stopwatch timer = Stopwatch.StartNew(); private long work;
        internal void Charge(long amount = 1)
        {
            token.ThrowIfCancellationRequested();
            Require(amount >= 0 && amount <= 8000000 - work && timer.ElapsedMilliseconds <= 5000, "VerificationWorkLimit"); work += amount;
        }
    }
}
