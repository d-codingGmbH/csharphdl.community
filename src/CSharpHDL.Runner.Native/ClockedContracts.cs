using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner.Clocked;

/// <summary>Immutable data; neither parsing nor a matching hash grants owned-run authority.</summary>
public sealed class ClockedDocument
{
    internal ClockedDocument(JsonElement data)
    { Data = data.Clone(); Schema = data.GetProperty("schema").GetString()!; Identity = CanonicalJson.Hash(data); }
    public string Schema { get; }
    public JsonElement Data { get; }
    public string Identity { get; }
    public string Json => CanonicalJson.Canonical(Data);
}

public sealed class ClockedRunPlan
{
    internal ClockedRunPlan(NativeModelSnapshot snapshot, LoadedModel model, JsonElement context)
    { Snapshot = snapshot; Model = model; Context = context.Clone(); ContextIdentity = CanonicalJson.Hash(context); }
    internal NativeModelSnapshot Snapshot { get; }
    public LoadedModel Model { get; }
    public JsonElement Context { get; }
    public string ContextIdentity { get; }
}

public sealed class ClockedReply
{
    internal ClockedReply(ClockedDocument primary, ClockedDocument? archive = null) { Primary = primary; Archive = archive; }
    public ClockedDocument Primary { get; }
    public ClockedDocument? Archive { get; }
}

public sealed class ClockedContractException(string code, string message, string outcome = "InvalidRequest") : Exception(message)
{ public string Code { get; } = code; public string Outcome { get; } = outcome; }

public static class ClockedConsumerLimits
{
    public const int RequestBytes = 65536, ReplyBytes = 131072, ArchiveBytes = 1048576,
        Frames = 4096, Samples = 32768, Signals = 512, QuerySignals = 32,
        RetainedRuns = 4, StoreBytes = 4194304, OperationMilliseconds = 30000;
}
