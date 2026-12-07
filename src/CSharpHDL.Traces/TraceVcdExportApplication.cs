using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;

namespace CSharpHDL.Traces;

public enum TraceExportQualification {None,InterruptBeforeCommit,CancelBeforeCommit,WriterFailure,DiskFull}
public sealed class TraceVcdExportOptions
{
    public required string Root {get;init;}
    public int MaxBytes {get;init;}=2097152;
    public int MaxWork {get;init;}=2000000;
    public int MaxMilliseconds {get;init;}=5000;
    public TimeProvider Clock {get;init;}=TimeProvider.System;
    public TraceExportQualification Qualification {get;init;}
}
public sealed class TraceVcdArtifact
{
    private readonly byte[] bytes;
    internal TraceVcdArtifact(byte[] bytes,TraceDocument sidecar){this.bytes=bytes.ToArray();Sidecar=sidecar;}
    public string ExportId=>Sidecar.Identity;
    public TraceDocument Sidecar {get;}
    public byte[] GetBytes()=>bytes.ToArray();
}
public sealed record TraceVcdExportReply(TraceOperationResult Outcome,TraceVcdArtifact? Artifact,string? Code,string? Diagnostic);

/// <summary>Owned atomic derivative publication. Never alters original run/input/native archive bytes.</summary>
public sealed class TraceVcdExportApplication
{
    private const int MaxStoreBytes=33554432,MaxExports=16;
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    private readonly TraceArtifactStore traces;
    private readonly TraceVcdExportOptions options;
    private readonly string root;
    public TraceVcdExportApplication(TraceArtifactStore traces,TraceVcdExportOptions options)
    {
        this.traces=traces??throw new ArgumentNullException(nameof(traces));this.options=options??throw new ArgumentNullException(nameof(options));
        if(!Path.IsPathFullyQualified(options.Root)||options.MaxBytes is <1 or >2097152||options.MaxWork is <1 or >2000000||options.MaxMilliseconds is <1 or >5000||!Enum.IsDefined(options.Qualification))throw Error("ExportConfiguration","Trusted finite absolute export resource configuration required.");
        root=Path.GetFullPath(options.Root); // No resource access or initialization during construction/metadata.
    }
    public TraceDocument Capabilities()
    {
        var data=JsonNode.Parse(TraceWire.Capabilities().Json)!.AsObject();data.Remove("recordIntegrity");foreach(var op in data["operations"]!.AsArray())if(op!["name"]!.GetValue<string>()=="export")op["supported"]=true;
        data["description"]="Configured bounded owned VCD derivative publication under the independently qualified settled-final profile.";return TraceWire.Parse(CanonicalJson.Seal(CanonicalJson.Parse(data.ToJsonString())));
    }
    public TraceVcdExportReply Export(string json,CancellationToken cancellationToken=default)
    {
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);budget.CancelAfter(options.MaxMilliseconds);var clock=Stopwatch.StartNew();
        void Check(){cancellationToken.ThrowIfCancellationRequested();if(budget.IsCancellationRequested||clock.ElapsedMilliseconds>=options.MaxMilliseconds)throw Error("ExportDeadline","Export exhausted its finite wall-time budget.",TraceOperationResult.ResourceLimit);}
        try
        {
            if(json is null||json.Length>65536)throw Error("RequestLimit","Export request exceeds its finite envelope.",TraceOperationResult.ResourceLimit);
            var request=TraceWire.Parse(json,cancellationToken:budget.Token);if(request.Schema!="chdl.trace.request.v1"||request.Data.GetProperty("operation").GetString()!="export")throw Error("Operation","Explicit closed export request required.",TraceOperationResult.Unsupported);
            var data=request.Data;var mode=Enum.Parse<TraceInspectionMode>(data.GetProperty("sourceMode").GetString()!);var snapshot=traces.Open(data.GetProperty("receiptId").GetString()!,mode,budget.Token);Check();
            var export=data.GetProperty("export");var draft=TraceVcdEncoder.Encode(snapshot,export,options.MaxBytes,options.MaxWork,budget.Token);Check();
            string signature=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{receipt=snapshot.Receipt.Identity,options=export,sourceMode=mode.ToString(),profile=TraceVcdProfile.Id})));
            EnsureRoot();using var held=Lock(true,budget.Token);var state=File.Exists(Path.Combine(root,"export-store.json"))?ReadState():Initialize(snapshot.Origin.OwnerId);Check();
            if(state.OwnerId!=snapshot.Origin.OwnerId)throw Error("ForeignStore","Export resource belongs to a different original owner.",TraceOperationResult.ForeignContext);
            var existing=state.Entries.SingleOrDefault(e=>e.Signature==signature);
            if(existing is not null)return OpenLocked(existing,mode,budget.Token,state.OwnerId);
            if(state.Entries.Count>=MaxExports)throw Error("ExportRetention","Finite retained export count reached; cleanup is explicit.",TraceOperationResult.ResourceLimit);
            byte[] sidecar=Encoding.UTF8.GetBytes(draft.Sidecar.Json);long expiry=DateTimeOffset.Parse(snapshot.Receipt.Data.GetProperty("expiresUtc").GetString()!,System.Globalization.CultureInfo.InvariantCulture).UtcTicks;
            if(expiry<=options.Clock.GetUtcNow().UtcTicks)throw Error("Expired","Original trace expired before export publication.",TraceOperationResult.Unavailable);
            var entry=new Entry{ExportId=draft.Sidecar.Identity,ReceiptId=snapshot.Receipt.Identity,Signature=signature,FileHash=draft.Sidecar.Data.GetProperty("file").GetProperty("sha256").GetString()!,ExpiresUtcTicks=expiry};state.Entries.Add(entry);
            byte[] index=Wrap(state);if(index.Length>65536||Footprint(budget.Token)+draft.Bytes.Length+sidecar.Length+index.Length>MaxStoreBytes)throw Error("ExportStoreBudget","Composed retained/staging/index bytes exceed the finite export resource.",TraceOperationResult.ResourceLimit);
            string stage=Path.Combine(root,"staging",Guid.NewGuid().ToString("N")),final=ObjectPath(entry.ExportId);Directory.CreateDirectory(stage);bool staged=true;
            try
            {
                Check();if(options.Qualification is TraceExportQualification.WriterFailure or TraceExportQualification.DiskFull)throw new IOException("Fixed trusted export writer boundary.");
                WriteNew(Path.Combine(stage,"trace.vcd"),draft.Bytes);Check();WriteNew(Path.Combine(stage,"export.json"),sidecar);
                var current=traces.Open(snapshot.Receipt.Identity,mode,budget.Token);if(current.Archive.Identity!=snapshot.Archive.Identity||current.Map.Identity!=snapshot.Map.Identity)throw Error("TraceChanged","Original trace changed before export publication.",TraceOperationResult.Stale);
                Check();TraceFileBoundary.RejectLinks(final);if(Directory.Exists(final))throw Error("UnpublishedExport","An unindexed candidate requires explicit owned recovery.",TraceOperationResult.Incomplete);
                Directory.Move(stage,final);staged=false;if(options.Qualification==TraceExportQualification.CancelBeforeCommit)throw new OperationCanceledException("Fixed export cancellation before control commit.");if(options.Qualification==TraceExportQualification.InterruptBeforeCommit)throw Error("InterruptedExport","Interrupted before the independent export control-index commit.",TraceOperationResult.Incomplete);
                Check();WriteIndex(index);return new(Enum.Parse<TraceOperationResult>(draft.Sidecar.Data.GetProperty("operationResult").GetString()!),new(draft.Bytes,draft.Sidecar),null,null);
            }
            finally{if(staged&&Directory.Exists(stage))DeleteKnown(stage);}
        }
        catch(TraceContractException e){return Failed(e.Outcome,e.Code,e.Message);}
        catch(OperationCanceledException){return Failed(TraceOperationResult.Canceled,"Canceled","VCD export canceled.");}
        catch(ProtocolContractException e){return Failed(e.Code=="PayloadLimit"?TraceOperationResult.ResourceLimit:TraceOperationResult.IntegrityMismatch,e.Code,"Bounded export data validation failed.");}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){return Failed(TraceOperationResult.Unavailable,"ExportWriteUnavailable","Owned export output could not be written/read completely.");}
        catch(Exception e)when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException or OverflowException){return Failed(TraceOperationResult.InvalidRequest,"ExportData","Malformed bounded export request/control data.");}
        TraceVcdExportReply Failed(TraceOperationResult outcome,string code,string message){if(budget.IsCancellationRequested&&!cancellationToken.IsCancellationRequested){outcome=TraceOperationResult.ResourceLimit;code="ExportDeadline";message="Export exhausted its finite wall-time budget.";}return new(outcome,null,code,message.Length<=512?message:message[..512]);}
    }
    public TraceVcdExportReply Open(string exportId,TraceInspectionMode sourceMode=TraceInspectionMode.CurrentCatalogVerified,CancellationToken cancellationToken=default)
    {
        try{if(!TraceWire.IsHash(exportId)||!Enum.IsDefined(sourceMode))throw Error("ExportSelector","Exact owned export identity/source mode required.");using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(options.MaxMilliseconds);using var held=Lock(false,deadline.Token);var state=ReadState();var entry=state.Entries.SingleOrDefault(e=>e.ExportId==exportId)??throw Error("ExportNotFound","Export is not in the independent owned control index.",TraceOperationResult.NotFound);return OpenLocked(entry,sourceMode,deadline.Token,state.OwnerId);}
        catch(TraceContractException e){return new(e.Outcome,null,e.Code,e.Message);}
        catch(OperationCanceledException){return new(cancellationToken.IsCancellationRequested?TraceOperationResult.Canceled:TraceOperationResult.ResourceLimit,null,"ExportStopped","Export inspection stopped within its finite envelope.");}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ProtocolContractException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException){return new(TraceOperationResult.Unavailable,null,"ExportUnavailable","Owned export control/payload is unavailable or corrupt.");}
    }
    public IReadOnlyList<string> CleanupReceipts(IReadOnlyCollection<string> receiptIds,CancellationToken token=default)
    {
        if(receiptIds.Count>16||receiptIds.Any(id=>!TraceWire.IsHash(id)))throw Error("CleanupSelector","Finite exact original receipt identities required.");
        return CleanupWhere(e=>receiptIds.Contains(e.ReceiptId),token);
    }
    /// <summary>Owned cleanup remains resumable after the source trace was revoked. No original simulation/readmission occurs.</summary>
    public IReadOnlyList<string> CleanupRun(TraceRunKey key,CancellationToken token=default)
    {
        if(key.RunId==Guid.Empty||key.AttemptId==Guid.Empty||!TraceWire.IsHash(key.RequestIdentity))throw Error("CleanupSelector","Exact owned original run/attempt/request required.");
        return CleanupWhere(entry=>
        {
            var sidecar=TraceWire.Parse(Read(Path.Combine(ObjectPath(entry.ExportId),"export.json"),65536));
            if(sidecar.Schema!="chdl.trace.export.v1"||sidecar.Identity!=entry.ExportId||sidecar.Data.GetProperty("receiptId").GetString()!=entry.ReceiptId)throw Error("ExportCommitment","Owned sidecar differs from its independent index; cleanup is preserved for recovery.",TraceOperationResult.IntegrityMismatch);
            var identity=sidecar.Data.GetProperty("identity");return identity.GetProperty("runId").GetString()==key.RunId.ToString("D")&&identity.GetProperty("attemptId").GetString()==key.AttemptId.ToString("D")&&identity.GetProperty("requestIdentity").GetString()==key.RequestIdentity;
        },token);
    }
    public IReadOnlyList<string> CleanupExpired(CancellationToken token=default)=>CleanupWhere(e=>e.ExpiresUtcTicks<=options.Clock.GetUtcNow().UtcTicks,token);
    private IReadOnlyList<string> CleanupWhere(Func<Entry,bool> select,CancellationToken token)
    {
        TraceFileBoundary.RejectLinks(root);if(!Directory.Exists(root))return Array.Empty<string>();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(options.MaxMilliseconds);using var held=Lock(false,deadline.Token);var state=ReadState();var entries=state.Entries.Where(select).ToArray();
        foreach(var entry in entries)
        {
            deadline.Token.ThrowIfCancellationRequested();string directory=ObjectPath(entry.ExportId);TraceFileBoundary.RejectLinks(directory);if(!Directory.Exists(directory))continue;
            foreach(string path in Directory.EnumerateFileSystemEntries(directory)){TraceFileBoundary.RejectLinks(path);if(!File.Exists(path)||Path.GetFileName(path) is not ("trace.vcd" or "export.json"))throw Error("ExportRecovery","Unknown payload state is preserved; cleanup was not applied.",TraceOperationResult.Incomplete);}
        }
        if(entries.Length==0)return Array.Empty<string>();var ids=entries.Select(e=>e.ExportId).ToHashSet(StringComparer.Ordinal);state.Entries.RemoveAll(e=>ids.Contains(e.ExportId));deadline.Token.ThrowIfCancellationRequested();WriteIndex(Wrap(state));
        foreach(var entry in entries){deadline.Token.ThrowIfCancellationRequested();string directory=ObjectPath(entry.ExportId);if(Directory.Exists(directory))DeleteKnown(directory);}
        return Array.AsReadOnly(entries.Select(e=>e.ExportId).ToArray());
    }

    private TraceVcdExportReply OpenLocked(Entry entry,TraceInspectionMode mode,CancellationToken token,Guid owner)
    {
        token.ThrowIfCancellationRequested();if(entry.ExpiresUtcTicks<=options.Clock.GetUtcNow().UtcTicks)throw Error("Expired","Owned export expired with its original trace.",TraceOperationResult.Unavailable);
        string path=ObjectPath(entry.ExportId);var sidecar=TraceWire.Parse(Read(Path.Combine(path,"export.json"),65536));if(sidecar.Schema!="chdl.trace.export.v1"||sidecar.Identity!=entry.ExportId||sidecar.Data.GetProperty("receiptId").GetString()!=entry.ReceiptId)throw Error("ExportCommitment","Export sidecar differs from independent owned index.",TraceOperationResult.IntegrityMismatch);
        byte[] bytes=Read(Path.Combine(path,"trace.vcd"),2097152);var file=sidecar.Data.GetProperty("file");if(Hash(bytes)!=entry.FileHash||file.GetProperty("sha256").GetString()!=entry.FileHash||file.GetProperty("byteLength").GetInt32()!=bytes.Length)throw Error("VcdIntegrity","VCD bytes differ from sidecar/control identity.",TraceOperationResult.IntegrityMismatch);
        var original=traces.Open(entry.ReceiptId,mode,token);if(original.Origin.OwnerId!=owner||CanonicalJson.Canonical(original.Origin.Identity)!=CanonicalJson.Canonical(sidecar.Data.GetProperty("identity"))||CanonicalJson.Canonical(original.Manifest.Data.GetProperty("sourceInstanceMap"))!=CanonicalJson.Canonical(sidecar.Data.GetProperty("sourceInstanceMap"))||CanonicalJson.Canonical(original.Manifest.Data.GetProperty("nativeArchive"))!=CanonicalJson.Canonical(sidecar.Data.GetProperty("nativeArchive")))throw Error("ExportOrigin","Original trace/design/source authority differs from export.",TraceOperationResult.ForeignContext);
        token.ThrowIfCancellationRequested();return new(Enum.Parse<TraceOperationResult>(sidecar.Data.GetProperty("operationResult").GetString()!),new(bytes,sidecar),null,null);
    }
    private void EnsureRoot()
    {
        TraceFileBoundary.RejectLinks(root);if(Directory.Exists(root)&&!File.Exists(Path.Combine(root,"export-store.json"))&&Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedExportRoot","A nonempty unowned directory cannot become an export resource.",TraceOperationResult.ForeignContext);Directory.CreateDirectory(root);
    }
    private FileStream Lock(bool create,CancellationToken token)
    {
        TraceFileBoundary.RejectLinks(root);string path=Path.Combine(root,".lock");TraceFileBoundary.RejectLinks(path);if(!create&&(!Directory.Exists(root)||!File.Exists(path)||!File.Exists(Path.Combine(root,"export-store.json"))))throw Error("ExportUnavailable","Owned export resource is absent.",TraceOperationResult.Unavailable);
        var watch=Stopwatch.StartNew();while(true){token.ThrowIfCancellationRequested();if(watch.ElapsedMilliseconds>=options.MaxMilliseconds)throw Error("ExportLock","Finite export lock budget exhausted.",TraceOperationResult.ResourceLimit);try{return new(path,create?FileMode.OpenOrCreate:FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException){Thread.Sleep(10);}}
    }
    private State Initialize(Guid owner)
    {
        if(Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedExportRoot","Unexpected root state is preserved.",TraceOperationResult.ForeignContext);
        var state=new State{StoreId=Guid.NewGuid(),OwnerId=owner,ResourceBinding=Hash(Encoding.UTF8.GetBytes(root))};WriteIndex(Wrap(state));Directory.CreateDirectory(Path.Combine(root,"objects"));Directory.CreateDirectory(Path.Combine(root,"staging"));return state;
    }
    private State ReadState()
    {
        var value=CanonicalJson.Parse(Read(Path.Combine(root,"export-store.json"),65536),65536);CanonicalJson.VerifyIntegrity(value);
        if(value.EnumerateObject().Count()!=3||value.GetProperty("schema").GetString()!="chdl.trace.export-store.v1")throw Error("ExportStoreVersion","Unknown owned export control version.",TraceOperationResult.Unsupported);
        var payload=value.GetProperty("payload");string[] fields=["version","storeId","ownerId","resourceBinding","entries"];
        if(payload.ValueKind!=JsonValueKind.Object||payload.EnumerateObject().Count()!=fields.Length||fields.Any(f=>!payload.TryGetProperty(f,out _)))throw Error("ExportState","Complete closed export control fields required.",TraceOperationResult.IntegrityMismatch);
        string[] entryFields=["exportId","receiptId","signature","fileHash","expiresUtcTicks"];
        foreach(var entry in payload.GetProperty("entries").EnumerateArray())if(entry.ValueKind!=JsonValueKind.Object||entry.EnumerateObject().Count()!=entryFields.Length||entryFields.Any(f=>!entry.TryGetProperty(f,out _)))throw Error("ExportState","Complete closed export entry fields required.",TraceOperationResult.IntegrityMismatch);
        var state=JsonSerializer.Deserialize<State>(value.GetProperty("payload").GetRawText(),Json)??throw Error("ExportState","Export state absent.");
        if(state.Version!=1||state.StoreId==Guid.Empty||state.OwnerId==Guid.Empty||state.ResourceBinding!=Hash(Encoding.UTF8.GetBytes(root)))throw Error("ForeignExportRoot","Export control resource binding differs.",TraceOperationResult.ForeignContext);
        if(state.Entries.Count>MaxExports||state.Entries.Select(e=>e.ExportId).Distinct(StringComparer.Ordinal).Count()!=state.Entries.Count||state.Entries.Select(e=>e.Signature).Distinct(StringComparer.Ordinal).Count()!=state.Entries.Count||state.Entries.Any(e=>!TraceWire.IsHash(e.ExportId)||!TraceWire.IsHash(e.ReceiptId)||!TraceWire.IsHash(e.Signature)||!TraceWire.IsHash(e.FileHash)||e.ExpiresUtcTicks<1||e.ExpiresUtcTicks>DateTime.MaxValue.Ticks))throw Error("ExportState","Export identities/count/lifetimes are malformed.",TraceOperationResult.IntegrityMismatch);
        return state;
    }
    private string ObjectPath(string id){if(!TraceWire.IsHash(id))throw Error("ExportSelector","Content-bound export ID required.");return Path.Combine(root,"objects",id);}
    private long Footprint(CancellationToken token)
    {
        long total=0;int dirs=0;foreach(string path in Directory.EnumerateFileSystemEntries(root))
        {
            token.ThrowIfCancellationRequested();TraceFileBoundary.RejectLinks(path);string name=Path.GetFileName(path);
            if(name is ".lock" or "export-store.json"){if(!File.Exists(path))throw Error("ExportState","Unexpected control directory.");total+=new FileInfo(path).Length;continue;}
            if(name is not ("objects" or "staging")||!Directory.Exists(path))throw Error("ExportRecovery","Unknown root state is preserved.",TraceOperationResult.Incomplete);
            foreach(string dir in Directory.EnumerateFileSystemEntries(path))
            {
                token.ThrowIfCancellationRequested();TraceFileBoundary.RejectLinks(dir);if(++dirs>MaxExports*2||!Directory.Exists(dir)||name=="objects"&&!TraceWire.IsHash(Path.GetFileName(dir))||name=="staging"&&!Guid.TryParseExact(Path.GetFileName(dir),"N",out _))throw Error("ExportStoreBudget","Unknown/excess candidate directories require explicit recovery.",TraceOperationResult.ResourceLimit);
                foreach(string file in Directory.EnumerateFileSystemEntries(dir)){TraceFileBoundary.RejectLinks(file);if(!File.Exists(file)||Path.GetFileName(file) is not ("trace.vcd" or "export.json"))throw Error("ExportRecovery","Unknown candidate content is preserved.",TraceOperationResult.Incomplete);total+=new FileInfo(file).Length;if(total>MaxStoreBytes)throw Error("ExportStoreBudget","Owned export bytes exceed the finite resource.",TraceOperationResult.ResourceLimit);}
            }
        }
        return total;
    }
    private static byte[] Read(string path,int cap){TraceFileBoundary.RejectLinks(path);using var input=File.OpenRead(path);using var output=new MemoryStream();byte[] buffer=new byte[8192];int n;while((n=input.Read(buffer))>0){if(n>cap-output.Length)throw Error("ExportPayload","Export control/payload exceeds its finite envelope.",TraceOperationResult.ResourceLimit);output.Write(buffer,0,n);}return output.ToArray();}
    private static void WriteNew(string path,byte[] data){TraceFileBoundary.RejectLinks(path);using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);file.Write(data);file.Flush(true);}
    private void WriteIndex(byte[] data){if(data.Length>65536)throw Error("ExportIndexBudget","Export index exceeds its finite envelope.",TraceOperationResult.ResourceLimit);string target=Path.Combine(root,"export-store.json"),temp=target+".tmp."+Guid.NewGuid().ToString("N");TraceFileBoundary.RejectLinks(target);try{WriteNew(temp,data);File.Move(temp,target,true);}finally{if(File.Exists(temp))File.Delete(temp);}}
    private static void DeleteKnown(string path){TraceFileBoundary.RejectLinks(path);var files=Directory.EnumerateFileSystemEntries(path).Take(3).ToArray();if(files.Any(f=>!File.Exists(f)||Path.GetFileName(f) is not ("trace.vcd" or "export.json")))throw Error("ExportRecovery","Unknown stage data is preserved.",TraceOperationResult.Incomplete);foreach(string file in files){TraceFileBoundary.RejectLinks(file);File.Delete(file);}Directory.Delete(path);}
    private static byte[] Wrap(State state)=>Encoding.UTF8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.trace.export-store.v1",payload=state},Json)))));
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static TraceContractException Error(string code,string message,TraceOperationResult outcome=TraceOperationResult.InvalidRequest)=>new(code,message,outcome);
    private sealed class State{public int Version{get;set;}=1;public Guid StoreId{get;set;}public Guid OwnerId{get;set;}public string ResourceBinding{get;set;}="";public List<Entry> Entries{get;set;}=[];}
    private sealed class Entry{public string ExportId{get;set;}="";public string ReceiptId{get;set;}="";public string Signature{get;set;}="";public string FileHash{get;set;}="";public long ExpiresUtcTicks{get;set;}}
}
