using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner.Native;

/// <summary>Strict immutable data. Parsing and record integrity do not grant run or receipt authority.</summary>
public sealed class NativeDocument
{
    internal NativeDocument(string schema, JsonElement data)
    { Schema = schema; Data = data.Clone(); Identity = CanonicalJson.Hash(Data); }
    public string Schema { get; }
    public JsonElement Data { get; }
    public string Identity { get; }
    public string Json => CanonicalJson.Canonical(Data);
    public bool IsLegacy => false;
    public string GenerateOriginAvailability => Schema is "chdl.trace.map.v4" or "chdl.trace.context.v4" ? "Available" : "Unavailable";
}

/// <summary>Admitted current model/context. Execution independently refreshes the trusted host.</summary>
public sealed class NativeRunPlan
{
    internal NativeRunPlan(NativeModelSnapshot snapshot, LoadedModel model, JsonElement context, NativeDocument map)
    { Snapshot = snapshot; Model = model; Context = context.Clone(); ContextIdentity = CanonicalJson.Hash(context); Map = map; }
    public NativeModelSnapshot Snapshot { get; }
    public LoadedModel Model { get; }
    public JsonElement Context { get; }
    public string ContextIdentity { get; }
    public NativeDocument Map { get; }
}

/// <summary>One operation's primary reply plus explicitly separate run artifacts.</summary>
public sealed class NativeReply
{
    internal NativeReply(NativeDocument primary, NativeDocument? map = null, NativeDocument? archive = null, NativeDocument? receipt = null, NativeBackendEvidence? backendEvidence = null)
    { Primary = primary; Map = map; Archive = archive; Receipt = receipt; BackendEvidence = backendEvidence; }
    public NativeDocument Primary { get; }
    public NativeDocument? Map { get; }
    public NativeDocument? Archive { get; }
    public NativeDocument? Receipt { get; }
    /// <summary>Separate execution evidence; existing strict v4 wire documents are unchanged.</summary>
    public NativeBackendEvidence? BackendEvidence { get; }
}

/// <summary>Immutable evidence bound to an owned run and, for queries, its exact response.</summary>
public sealed class NativeBackendEvidence
{
    internal NativeBackendEvidence(JsonElement data) { Data = data.Clone(); Identity = CanonicalJson.Hash(Data); }
    public JsonElement Data { get; }
    public string Identity { get; }
    public string Json => CanonicalJson.Canonical(Data);
    internal NativeBackendEvidence ForResponse(JsonElement request, NativeDocument response) => new(JsonSerializer.SerializeToElement(new {
        schema = "chdl.kernels.m21.m17-response-evidence.v1", runEvidenceIdentity = Identity,
        runEvidence = Data, requestIdentity = CanonicalJson.Hash(request), responseIdentity = response.Identity
    }));
}

/// <summary>Existing finite trace caps; callers can only select smaller request limits.</summary>
public static class NativeConsumerLimits
{
    public const int RequestBytes=65536,NativeArtifactBytes=16777216,MapBytes=16777216,ArchiveBytes=1048576,
        ResponseBytes=131072,ContextBytes=65536,ReceiptBytes=32768,Frames=2048,Samples=32768,Signals=512,QuerySignals=32,
        QueryRecords=256,Work=10000000,OperationMilliseconds=30000,SourceExcerptUtf16=512,RetainedRuns=16,StoreBytes=67108864,
        CombinedElements=65536,Width=4096,Instances=1024,HierarchyDepth=16,Storage=8192,Processes=1024,ExpressionDepth=64,
        MaximumClockEdges=8192;
}
