using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Runner.Cases;
using CSharpHDL.Traces;
using CSharpHDL.Traces.Capture;
using CSharpHDL.ManagedKernels;

namespace CSharpHDL.Runner.Worker;

// These fixed fault controls are trusted qualification configuration, never serialized run authority.
public enum RunnerWorkerQualification { None, HoldAfterStart, IgnoreStopAfterStart, CrashAfterStart, TruncateAfterStart, FloodAfterStart, HoldBeforePublication, CrashSupervisorAfterStart, FloodErrorAfterStart, InterruptBeforeCommit }

public sealed class LocalRunnerOptions
{
    public required string StoreRoot { get; init; }
    public required string SourceRoot { get; init; }
    public required string DotnetPath { get; init; }
    public JsonElement Policy { get; init; } = RunnerLimits.Defaults.Data;
    public RunnerWorkerQualification Qualification { get; init; }
    public int QualificationRetentionOffsetHours { get; init; }
    // Explicit separate closed M07 envelope in trusted worker configuration; M06 request schemas remain closed.
    public JsonElement? TraceCaptureRequest { get; init; }
    public NativeCaptureQualification TraceQualification { get; init; }
    public bool EnableM07Cases { get; init; }
    // Trusted local configuration only, transported separately from the closed M06 request.
    public KernelExecutionSelection? ExecutionSelection { get; init; }
    [JsonIgnore] public RunnerLimits Limits => new(Policy);
    [JsonIgnore] internal long UtcTicks => DateTime.UtcNow.AddHours(QualificationRetentionOffsetHours).Ticks;
    internal void Validate()
    {
        foreach (string path in new[] { StoreRoot, SourceRoot, DotnetPath })
            if (!Path.IsPathFullyQualified(path)) throw WorkerData.Error("InvalidResource", "Trusted absolute resource paths are required.");
        if (QualificationRetentionOffsetHours is not (0 or 25)) throw WorkerData.Error("InvalidOptions", "Only the labeled retention-age qualification offset is supported.");
        if (RunnerIdentity.BuiltSdk != RunnerIdentity.Sdk || Environment.Version.ToString() != "10.0.14") throw WorkerData.Error("MissingPrerequisite", "Selected stable worker SDK/runtime profile unavailable.");
        // A genuine framework may use an apphost. Bind to the executable of the actually loaded runtime,
        // rather than mistaking that apphost for dotnet or trusting an arbitrary configured executable.
        string? root = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()).Parent?.Parent?.Parent?.FullName;
        string host = Path.Combine(root ?? "", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (root is null || Path.GetFileName(DotnetPath) != Path.GetFileName(host) || !File.Exists(host) || !File.Exists(DotnetPath) || WorkerData.FileHash(host) != WorkerData.FileHash(DotnetPath))
            throw WorkerData.Error("MissingPrerequisite", "The explicitly configured .NET host must match the current selected host.");
        _ = Limits;
        _ = RunnerExecutionEvidence.SelectionIdentity(ExecutionSelection);
        _ = WorkerData.Encode(this);
        if (!Enum.IsDefined(TraceQualification) || TraceCaptureRequest is null && TraceQualification != NativeCaptureQualification.None) throw WorkerData.Error("InvalidOptions", "Trace qualification requires explicit capture.");
        if (TraceCaptureRequest is { } trace && TraceWire.Parse(trace).Schema != "chdl.trace.capture-request.v1") throw WorkerData.Error("InvalidOptions", "Known separate trace capture envelope required.");
        if (Limits.RunnerBudget("maxStoreBytes") < WorkerData.EmergencyReserve(Limits) + 16_384)
            throw WorkerData.Error("ResourceLimit", "Store policy cannot reserve bounded nonpassing terminal metadata.");
    }
    internal RunnerRegistry Registry() => EnableM07Cases ? TraceCases.Register(new FileRunnerSourceCatalog(SourceRoot)) : BuiltInRunnerCases.Register(RunnerRegistry.BuiltIn, new FileRunnerSourceCatalog(SourceRoot));
    public RunnerRegistry RegistryForMetadata() => Registry();
}

internal static class WorkerData
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    internal static readonly string TransportIdentity = RunnerJson.Hash(RunnerJson.Parse(JsonSerializer.Serialize(new[]
    {
        typeof(WorkerData).Assembly.GetCustomAttributesData().Single(a => a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments.Count == 2 &&
            a.ConstructorArguments[0].Value as string == "CSharpHDL.Runner.InputFingerprint.v1").ConstructorArguments[1].Value!.ToString()!,
        RunnerIdentity.InputFingerprint, BuiltInRunnerCases.ImplementationIdentity
    })));
    internal static RunnerContractException Error(string code, string message) => new(code, message);
    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    internal static string FileHash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
    internal static JsonElement Element<T>(T value) => RunnerJson.Parse(JsonSerializer.Serialize(value, Json));
    internal static T Read<T>(JsonElement value) => JsonSerializer.Deserialize<T>(value.GetRawText(), Json) ?? throw Error("Incomplete", "Missing typed worker record.");
    internal static string Encode(LocalRunnerOptions value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Json));
        if (bytes.Length > 20_480) throw Error("PayloadLimit", "Worker configuration exceeds its fixed budget.");
        return Convert.ToBase64String(bytes);
    }
    internal static LocalRunnerOptions Decode(string value)
    {
        if (value.Length > 27_308) throw Error("PayloadLimit", "Worker configuration exceeds its fixed budget.");
        return Read<LocalRunnerOptions>(RunnerJson.Parse(Convert.FromBase64String(value), 20_480));
    }
    internal static bool Alive(int? pid, long? ticks)
    {
        if (pid is null || ticks is null || pid < 1) return false;
        try { using var process = Process.GetProcessById(pid.Value); return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == ticks; }
        catch (ArgumentException) { return false; } catch (InvalidOperationException) { return false; }
    }
    internal static (int Pid, long Ticks) Self() { using var p = Process.GetCurrentProcess(); return (p.Id, p.StartTime.ToUniversalTime().Ticks); }
    internal static long Milliseconds(long start) => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    internal static long EmergencyReserve(RunnerLimits limits) => 65_536 * (limits.RunnerBudget("maxConcurrentRuns") + limits.RunnerBudget("maxQueuedRuns") + 1);
    internal static bool Terminal(RunRecord record) => record.Outcome is not null;
    internal static string Lifecycle(string outcome) => outcome switch { "Passed" or "AssertionFailed" => "Completed", "Canceled" => "Canceled", "TimedOut" => "TimedOut", _ => "Failed" };
    internal static string Intent(RunnerRequest request) => RunnerJson.Hash(RunnerJson.Parse(JsonSerializer.Serialize(new
    { context = request.Data.GetProperty("expectedContext"), parameters = request.Parameters, seed = request.Seed, generator = request.Data.GetProperty("generator"), limits = request.Limits.Data })));
}

internal sealed class StoreMarker
{
    public int Version { get; set; } = 1;
    public Guid Scope { get; set; }
    public string Transport { get; set; } = "";
    public string SourceResource { get; set; } = "";
    public JsonElement Policy { get; set; }
    public string? ExecutionSelectionIdentity { get; set; }
    public long Sequence { get; set; }
}

internal sealed class RunRecord
{
    public Guid RunId { get; set; }
    public Guid AttemptId { get; set; }
    public Guid? OriginAttemptId { get; set; }
    public Guid Scope { get; set; }
    public Guid Token { get; set; }
    public string RequestIdentity { get; set; } = "";
    public string KeyHash { get; set; } = "";
    public string IntentIdentity { get; set; } = "";
    public long Sequence { get; set; }
    public long CreatedUtcTicks { get; set; }
    public long StartedTimestamp { get; set; }
    public long StopTimestamp { get; set; }
    public string Lifecycle { get; set; } = "Queued";
    public string? Outcome { get; set; }
    public string? StopCause { get; set; }
    public string? AbortCode { get; set; }
    public int? SupervisorPid { get; set; }
    public long? SupervisorStartTicks { get; set; }
    public int? NativePid { get; set; }
    public int NativeLaunchCount { get; set; }
    public long? NativeStartTicks { get; set; }
    public bool NativeExitConfirmed { get; set; }
    public bool NativeForceTerminated { get; set; }
    public RunnerExecutionCheckpoint? Progress { get; set; }
    public string? ResultHash { get; set; }
    public string? InputHash { get; set; }
    public string? NativeTraceRequestHash { get; set; }
    public string? NativeTraceHash { get; set; }
    public RunnerNativeCaptureState? NativeTraceState { get; set; }
    public string? NativeTraceCode { get; set; }
    public string? ExecutionEvidenceHash { get; set; }
    public RunnerWorkerQualification Qualification { get; set; }
}

internal sealed record WorkerEnvelope(Guid Scope, Guid RunId, Guid AttemptId, Guid Token, string RequestIdentity, JsonElement Payload);
