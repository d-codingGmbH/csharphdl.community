using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog.Source;

namespace CSharpHDL.Verilog.Artifacts;

// Trusted fixed local qualification, never a client-writable wire option.
public enum VerilogPublicationQualification{None,InterruptBeforeIndexCommit}
public sealed class VerilogArtifactStoreOptions
{
    public required string Root {get;init;}
    public required VerilogSourceFactory Sources {get;init;}
    public string ResourceId {get;init;}="repository";
    public TimeProvider Clock {get;init;}=TimeProvider.System;
    public VerilogPublicationQualification Qualification {get;init;}
}
public sealed class VerilogOwnedArtifact
{
    internal VerilogOwnedArtifact(VerilogEmission emission,VerilogDocument receipt){Emission=emission;Receipt=receipt;}
    public VerilogEmission Emission {get;}
    public VerilogDocument Receipt {get;}
}

/// <summary>Explicit finite local resource. One atomic control-index replacement commits complete immutable closures.</summary>
public sealed class VerilogArtifactStore
{
    private readonly VerilogArtifactStoreOptions options;private readonly string root;
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    public VerilogArtifactStore(VerilogArtifactStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);if(!Path.IsPathFullyQualified(options.Root)||options.Sources is null||options.Clock is null||!Enum.IsDefined(options.Qualification)||options.ResourceId.Length is <1 or >128||options.ResourceId.Any(c=>!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-')))
            throw Error("StoreConfiguration","Explicit trusted local resource/source/clock configuration required.",VerilogStatus.InvalidRequest);
        this.options=options;root=Path.GetFullPath(options.Root); // Passive: no source/store access or creation.
    }
    public VerilogOwnedArtifact Export(VerilogDocument request,CancellationToken cancellationToken=default)
        => Controlled(request,cancellationToken,token=>ExportCore(request,token));
    public VerilogOwnedArtifact Open(string receiptId,VerilogDocument request,CancellationToken cancellationToken=default)
        => Controlled(request,cancellationToken,token=>
        {
            if(!VerilogWire.IsHash(receiptId))throw Error("ReceiptSelector","Exact owned receipt identity required.",VerilogStatus.InvalidRequest);
            if(request.Data.GetProperty("artifactId").ValueKind==JsonValueKind.String&&request.Data.GetProperty("artifactId").GetString()!=receiptId)throw Error("ArtifactContext","Request selects another owned receipt.",VerilogStatus.ForeignContext);
            using var held=Lock(false,token);var state=ReadState(token);var entry=state.Entries.SingleOrDefault(e=>e.ReceiptId==receiptId)??throw Error("NotPublished","Receipt is absent from this owned publication index.",VerilogStatus.Unavailable);
            return OpenLocked(state,entry,request,token);
        });
    public VerilogDocument Inspect(string contentId,VerilogDocument request,CancellationToken cancellationToken=default)
        => Controlled(request,cancellationToken,token=>
        {
            if(!VerilogWire.IsHash(contentId))throw Error("ArtifactSelector","Exact owned content identity required.",VerilogStatus.InvalidRequest);
            if(request.Data.GetProperty("operation").GetString()!="inspect"||request.Data.GetProperty("artifactId").GetString()!=contentId)throw Error("ArtifactContext","Inspection requires the exact selected owned document.",VerilogStatus.ForeignContext);
            using var held=Lock(false,token);var state=ReadState(token);var entry=state.Entries.FirstOrDefault(e=>e.ReceiptId==contentId||e.ManifestId==contentId||e.MapId==contentId)??throw Error("NotPublished","Content is absent from this owned publication index.",VerilogStatus.Unavailable);
            var artifact=OpenLocked(state,entry,request,token);return contentId==entry.ReceiptId?artifact.Receipt:contentId==entry.ManifestId?artifact.Emission.Manifest:artifact.Emission.Map;
        });
    private VerilogOwnedArtifact ExportCore(VerilogDocument request,CancellationToken token)
    {
        if(request.Data.GetProperty("operation").GetString()!="export")throw Error("ExportRequest","Explicit export request required.",VerilogStatus.InvalidRequest);
        var model=options.Sources.Load(request,token);var emission=new VerilogEmitter().Emit(model,request,token);token.ThrowIfCancellationRequested();EnsureRoot();using var held=Lock(true,token);
        var state=File.Exists(Path.Combine(root,"store.json"))?ReadState(token):Initialize();
        foreach(var old in state.Entries.Where(e=>e.ManifestId==emission.Manifest.Identity))return OpenLocked(state,old,request,token);
        var limits=request.Data.GetProperty("configuration").GetProperty("limits");if(state.Entries.Count>=limits.GetProperty("maxOwnedObjects").GetInt32())throw Error("RetentionCount","Owned publication count reached; cleanup is explicit.",VerilogStatus.ResourceLimit);
        int candidates=0;foreach(var path in Directory.EnumerateFileSystemEntries(Path.Combine(root,"objects")))
        {token.ThrowIfCancellationRequested();VerilogFileBoundary.RejectLinks(path);if(!Directory.Exists(path)||!VerilogWire.IsHash(Path.GetFileName(path)))throw Error("RecoveryRequired","Unexpected candidate state is preserved.",VerilogStatus.Incomplete);if(++candidates>=limits.GetProperty("maxOwnedObjects").GetInt32())throw Error("RetentionCount","Retained/uncommitted candidate count reached; explicit recovery/cleanup is required.",VerilogStatus.ResourceLimit);}
        DateTimeOffset now=options.Clock.GetUtcNow().ToUniversalTime(),expires=now.AddSeconds(limits.GetProperty("maxStoreAgeSeconds").GetInt32());
        var receipt=VerilogWire.Create(new{schema="chdl.verilog.receipt.v1",resourceId=options.ResourceId,ownerId=state.OwnerId.ToString("D"),exportId=Guid.NewGuid().ToString("D"),requestIdentity=request.Identity,identity=model.Identity,
            manifest=new{kind="manifest",id=emission.Manifest.Identity,sha256=emission.Manifest.Identity,byteLength=emission.Manifest.Json.Length},artifactSetHash=emission.Manifest.Data.GetProperty("artifactSetHash").GetString(),publicationComplete=true,publishedUtc=now.ToString("O",CultureInfo.InvariantCulture),expiresUtc=expires.ToString("O",CultureInfo.InvariantCulture)});
        var payload=emission.Files.ToDictionary(f=>f.Path,f=>f.GetBytes(),StringComparer.Ordinal);payload.Add("map.json",VerilogFileBoundary.Utf8(emission.Map.Json));payload.Add("manifest.json",VerilogFileBoundary.Utf8(emission.Manifest.Json));payload.Add("receipt.json",VerilogFileBoundary.Utf8(receipt.Json));
        var entry=new Entry{ReceiptId=receipt.Identity,ManifestId=emission.Manifest.Identity,MapId=emission.Map.Identity,ExpiresUtcTicks=expires.UtcTicks};state.Entries.Add(entry);byte[] index=Wrap(state);
        if(index.Length>65536||Footprint(token)+payload.Values.Sum(v=>(long)v.Length)+index.Length>limits.GetProperty("maxStoreBytes").GetInt64())throw Error("StoreBytes","Composed store/staging/index reserve exceeds the selected byte budget.",VerilogStatus.ResourceLimit);
        string stage=Path.Combine(root,"staging",Guid.NewGuid().ToString("N")),final=ObjectPath(receipt.Identity);VerilogFileBoundary.RejectLinks(stage);Directory.CreateDirectory(stage);bool staged=true;
        try
        {
            foreach(var pair in payload){token.ThrowIfCancellationRequested();VerilogFileBoundary.WriteNew(Path.Combine(stage,pair.Key),pair.Value);}
            options.Sources.Revalidate(model,token);VerilogBundleReader.Verify(stage,emission,token);token.ThrowIfCancellationRequested();VerilogFileBoundary.RejectLinks(final);
            if(File.Exists(final)||Directory.Exists(final))throw Error("UnpublishedCollision","Existing candidate is preserved for explicit recovery.",VerilogStatus.Incomplete);
            Directory.Move(stage,final);staged=false;
            if(options.Qualification==VerilogPublicationQualification.InterruptBeforeIndexCommit)throw Error("InterruptedPublication","Interrupted before atomic owned-index commit; complete candidate remains untrusted.",VerilogStatus.Incomplete);
            token.ThrowIfCancellationRequested();WriteIndex(index);return new(emission,receipt);
        }
        finally{if(staged&&Directory.Exists(stage))DeleteKnown(stage,payload.Keys.ToHashSet(StringComparer.Ordinal));}
    }
    private VerilogOwnedArtifact OpenLocked(State state,Entry entry,VerilogDocument request,CancellationToken token)
    {
        if(entry.ExpiresUtcTicks<=options.Clock.GetUtcNow().UtcTicks)throw Error("Expired","Owned publication expired; cleanup is explicit.",VerilogStatus.Unavailable);
        string directory=ObjectPath(entry.ReceiptId);byte[] bytes=VerilogFileBoundary.Read(Path.Combine(directory,"receipt.json"),32768,token);
        if(VerilogFileBoundary.Hash(bytes)!=entry.ReceiptId)throw Error("ReceiptCommitment","Receipt differs from the independent owned index.");var receipt=VerilogWire.Parse(bytes,token);
        if(receipt.Schema!="chdl.verilog.receipt.v1"||receipt.Data.GetProperty("ownerId").GetGuid()!=state.OwnerId||receipt.Data.GetProperty("resourceId").GetString()!=options.ResourceId||receipt.Data.GetProperty("manifest").GetProperty("sha256").GetString()!=entry.ManifestId||DateTimeOffset.ParseExact(receipt.Data.GetProperty("expiresUtc").GetString()!,"O",CultureInfo.InvariantCulture).UtcTicks!=entry.ExpiresUtcTicks)
            throw Error("OwnedCommitment","Receipt owner/context/manifest/lifetime differs from the owned index.");
        var export=VerilogBundleReader.ExportRequest(request);var model=options.Sources.Load(export,token);
        if(CanonicalJson.Canonical(receipt.Data.GetProperty("identity"))!=CanonicalJson.Canonical(model.Identity))throw Error("ForeignContext","Receipt differs from the actual current model/options.",VerilogStatus.ForeignContext);
        var emission=new VerilogEmitter().Emit(model,export,token);
        if(emission.Manifest.Identity!=entry.ManifestId||emission.Map.Identity!=entry.MapId||receipt.Data.GetProperty("artifactSetHash").GetString()!=emission.Manifest.Data.GetProperty("artifactSetHash").GetString())throw Error("EmissionCommitment","Published closure differs from actual current reconstruction.");
        VerilogBundleReader.Verify(directory,emission,token);options.Sources.Revalidate(model,token);return new(emission,receipt);
    }
    public IReadOnlyList<string> CleanupExpired(CancellationToken cancellationToken=default)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(30000);var token=deadline.Token;
        try
        {
            using var held=Lock(false,token);var state=ReadState(token);var expired=state.Entries.Where(e=>e.ExpiresUtcTicks<=options.Clock.GetUtcNow().UtcTicks).ToArray();var allowed=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
            foreach(var e in expired)
            {
                string directory=ObjectPath(e.ReceiptId);var manifest=VerilogWire.Parse(VerilogFileBoundary.Read(Path.Combine(directory,"manifest.json"),65536,token),token);
                if(manifest.Identity!=e.ManifestId)throw Error("CleanupCommitment","Changed closure is preserved for explicit recovery.",VerilogStatus.Incomplete);
                var names=manifest.Data.GetProperty("files").EnumerateArray().Select(f=>f.GetProperty("path").GetString()!).Concat(new[]{"map.json","manifest.json","receipt.json"}).ToHashSet(StringComparer.Ordinal);ValidateKnown(directory,names);allowed[directory]=names;
            }
            if(expired.Length==0)return Array.Empty<string>();state.Entries.RemoveAll(e=>expired.Any(x=>x.ReceiptId==e.ReceiptId));token.ThrowIfCancellationRequested();WriteIndex(Wrap(state));
            foreach(var pair in allowed){token.ThrowIfCancellationRequested();DeleteKnown(pair.Key,pair.Value);}return Array.AsReadOnly(expired.Select(e=>e.ReceiptId).ToArray());
        }
        catch(OperationCanceledException){throw Error("Canceled","Explicit cleanup canceled; committed revocations remain authoritative.",cancellationToken.IsCancellationRequested?VerilogStatus.Canceled:VerilogStatus.ResourceLimit);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or ProtocolContractException){throw Error("CleanupState","Unverified cleanup state is preserved for explicit recovery.",VerilogStatus.Incomplete);}
    }
    private T Controlled<T>(VerilogDocument request,CancellationToken user,Func<CancellationToken,T> action)
    {
        ArgumentNullException.ThrowIfNull(request);if(request.Schema!="chdl.verilog.request.v1"||request.Data.GetProperty("resourceId").GetString()!=options.ResourceId)throw Error("ResourceContext","Request belongs to a different configured resource.",VerilogStatus.ForeignContext);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(user);deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxOperationMilliseconds").GetInt32());
        try{deadline.Token.ThrowIfCancellationRequested();return action(deadline.Token);}
        catch(OperationCanceledException){throw Error(user.IsCancellationRequested?"Canceled":"OperationDeadline","Owned artifact operation canceled or exceeded its deadline.",user.IsCancellationRequested?VerilogStatus.Canceled:VerilogStatus.ResourceLimit);}
        catch(VerilogAdmissionException e)when(e.Status==VerilogStatus.Canceled&&!user.IsCancellationRequested){throw Error("OperationDeadline","Owned artifact operation exceeded its deadline.",VerilogStatus.ResourceLimit);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){throw Error("ArtifactIO","Owned artifact I/O failed; no partial closure is trusted.",VerilogStatus.Incomplete);}
        catch(ProtocolContractException){throw Error("StoreEncoding","Owned control encoding/integrity is invalid.");}
        catch(JsonException){throw Error("StoreEncoding","Owned control encoding/fields are invalid.");}
    }
    private void EnsureRoot()
    {
        VerilogFileBoundary.RejectLinks(root);if(File.Exists(root))throw Error("ResourcePath","Configured output root is a file.",VerilogStatus.OwnershipMismatch);
        if(Directory.Exists(root)&&!File.Exists(Path.Combine(root,"store.json"))&&Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"||!File.Exists(p)||new FileInfo(p).Length!=0))throw Error("UnownedRoot","An existing nonempty directory cannot become an owned Verilog resource.",VerilogStatus.OwnershipMismatch);
        Directory.CreateDirectory(root);
    }
    private FileStream Lock(bool create,CancellationToken token)
    {
        VerilogFileBoundary.RejectLinks(root);string path=Path.Combine(root,".lock");VerilogFileBoundary.RejectLinks(path);
        if(!create&&(!Directory.Exists(root)||!File.Exists(path)||!File.Exists(Path.Combine(root,"store.json"))))throw Error("NotPublished","Owned resource is absent or not initialized.",VerilogStatus.Unavailable);
        var elapsed=Stopwatch.StartNew();while(true)
        {token.ThrowIfCancellationRequested();try{return new(path,create?FileMode.OpenOrCreate:FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException){if(elapsed.ElapsedMilliseconds>30000)throw Error("StoreBusy","Owned resource lock exceeded its deadline.",VerilogStatus.ResourceLimit);Thread.Sleep(10);}}
    }
    private State Initialize()
    {
        if(Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedRoot","A nonempty directory cannot be initialized.",VerilogStatus.OwnershipMismatch);
        var state=new State{OwnerId=Guid.NewGuid(),ResourceId=options.ResourceId,ResourceBinding=VerilogFileBoundary.Hash(VerilogFileBoundary.Utf8(root))};WriteIndex(Wrap(state));
        foreach(string child in new[]{"objects","staging"}){string path=Path.Combine(root,child);VerilogFileBoundary.RejectLinks(path);Directory.CreateDirectory(path);}return state;
    }
    private State ReadState(CancellationToken token)
    {
        var value=CanonicalJson.Parse(VerilogFileBoundary.Read(Path.Combine(root,"store.json"),65536,token),65536);
        if(value.ValueKind!=JsonValueKind.Object||value.EnumerateObject().Count()!=3||!value.TryGetProperty("schema",out var schema)||schema.ValueKind!=JsonValueKind.String||schema.GetString()!="chdl.verilog.local-store.v1"||!value.TryGetProperty("payload",out var payload)||payload.ValueKind!=JsonValueKind.Object)throw Error("StoreVersion","Unsupported owned control schema.");
        CanonicalJson.VerifyIntegrity(value);
        string[] fields=["version","ownerId","resourceId","resourceBinding","entries"];if(payload.EnumerateObject().Count()!=fields.Length||fields.Any(f=>!payload.TryGetProperty(f,out _))||payload.GetProperty("entries").ValueKind!=JsonValueKind.Array)throw Error("StoreState","Complete owned control fields are required.");
        string[] entryFields=["receiptId","manifestId","mapId","expiresUtcTicks"];foreach(var row in payload.GetProperty("entries").EnumerateArray())if(row.ValueKind!=JsonValueKind.Object||row.EnumerateObject().Count()!=entryFields.Length||entryFields.Any(f=>!row.TryGetProperty(f,out _)))throw Error("StoreState","Complete owned entry fields are required.");
        var state=JsonSerializer.Deserialize<State>(payload,Json)??throw Error("StoreState","Owned index is missing.");
        if(state.Version!=1||state.OwnerId==Guid.Empty||state.ResourceId!=options.ResourceId||state.ResourceBinding!=VerilogFileBoundary.Hash(VerilogFileBoundary.Utf8(root)))throw Error("ForeignStore","Owned resource/physical binding differs from configured root.",VerilogStatus.OwnershipMismatch);
        if(state.Entries.Count>16||state.Entries.Select(e=>e.ReceiptId).Distinct(StringComparer.Ordinal).Count()!=state.Entries.Count||state.Entries.Any(e=>e is null||!VerilogWire.IsHash(e.ReceiptId)||!VerilogWire.IsHash(e.ManifestId)||!VerilogWire.IsHash(e.MapId)||e.ExpiresUtcTicks<1||e.ExpiresUtcTicks>DateTime.MaxValue.Ticks))throw Error("StoreState","Malformed owned entry identities/count/lifetimes.");return state;
    }
    private static byte[] Wrap(State state)=>VerilogFileBoundary.Utf8(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.verilog.local-store.v1",payload=state},Json)))));
    private void WriteIndex(byte[] bytes)
    {
        if(bytes.Length>65536)throw Error("IndexBytes","Owned index exceeds its finite budget.",VerilogStatus.ResourceLimit);string path=Path.Combine(root,"store.json"),temporary=path+".tmp."+Guid.NewGuid().ToString("N");VerilogFileBoundary.RejectLinks(path);
        try{VerilogFileBoundary.WriteNew(temporary,bytes);File.Move(temporary,path,true);}finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    private string ObjectPath(string id){if(!VerilogWire.IsHash(id))throw Error("ObjectSelector","Exact owned content identity required.",VerilogStatus.InvalidRequest);return Path.Combine(root,"objects",id);}
    private long Footprint(CancellationToken token)
    {
        long bytes=0;int entries=0;void Scan(string directory,int depth)
        {
            if(depth>10)throw Error("StoreTree","Owned tree depth exceeds its finite cap.",VerilogStatus.ResourceLimit);
            foreach(var path in Directory.EnumerateFileSystemEntries(directory))
            {token.ThrowIfCancellationRequested();VerilogFileBoundary.RejectLinks(path);if(++entries>4096)throw Error("StoreTree","Owned tree count exceeds its finite cap.",VerilogStatus.ResourceLimit);if(Directory.Exists(path))Scan(path,depth+1);else{bytes+=new FileInfo(path).Length;if(bytes>33554432)throw Error("StoreBytes","Owned/staging tree exceeds its finite byte cap.",VerilogStatus.ResourceLimit);}}
        }
        foreach(var path in Directory.EnumerateFileSystemEntries(root))
        {VerilogFileBoundary.RejectLinks(path);string name=Path.GetFileName(path);if(name is ".lock" or "store.json"&&File.Exists(path))bytes+=new FileInfo(path).Length;else if(name is "objects" or "staging"&&Directory.Exists(path))Scan(path,1);else throw Error("UnknownStoreState","Unknown root state is preserved for explicit recovery.",VerilogStatus.Incomplete);}return bytes;
    }
    private static void ValidateKnown(string directory,HashSet<string> allowed)
    {
        int count=0;void Scan(string path,int depth)
        {
            VerilogFileBoundary.RejectLinks(path);if(depth>8)throw Error("RecoveryRequired","Unexpected tree depth is preserved.",VerilogStatus.Incomplete);
            foreach(var child in Directory.EnumerateFileSystemEntries(path))
            {VerilogFileBoundary.RejectLinks(child);if(++count>256)throw Error("RecoveryRequired","Unexpected tree count is preserved.",VerilogStatus.Incomplete);string relative=Path.GetRelativePath(directory,child).Replace(Path.DirectorySeparatorChar,'/');if(Directory.Exists(child)){if(!allowed.Any(p=>p.StartsWith(relative+"/",StringComparison.Ordinal)))throw Error("RecoveryRequired","Unknown directory is preserved.",VerilogStatus.Incomplete);Scan(child,depth+1);}else if(!allowed.Contains(relative))throw Error("RecoveryRequired","Unknown file is preserved.",VerilogStatus.Incomplete);}
        }
        Scan(directory,0);
    }
    private static void DeleteKnown(string directory,HashSet<string> allowed){ValidateKnown(directory,allowed);Directory.Delete(directory,true);}
    private static VerilogContractException Error(string code,string message,VerilogStatus status=VerilogStatus.IntegrityMismatch)=>new(code,message,status);
    private sealed class State
    {public State(){}public int Version{get;set;}=1;public Guid OwnerId{get;set;}public string ResourceId{get;set;}="";public string ResourceBinding{get;set;}="";public List<Entry> Entries{get;set;}=[];}
    private sealed class Entry
    {public Entry(){}public string ReceiptId{get;set;}="";public string ManifestId{get;set;}="";public string MapId{get;set;}="";public long ExpiresUtcTicks{get;set;}}
}
