using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Vhdl.Source;

namespace CSharpHDL.Vhdl.Artifacts;

// Trusted fixed local qualification, never a client-writable wire option.
public enum VhdlPublicationQualification{None,InterruptBeforeIndexCommit}
public sealed class VhdlArtifactStoreOptions
{
    public required string Root {get;init;}
    public required VhdlSourceFactory Sources {get;init;}
    public string ResourceId {get;init;}="repository";
    public TimeProvider Clock {get;init;}=TimeProvider.System;
    public VhdlPublicationQualification Qualification {get;init;}
}
public sealed class VhdlOwnedArtifact
{
    internal VhdlOwnedArtifact(VhdlEmission emission,VhdlDocument receipt){Emission=emission;Receipt=receipt;}
    public VhdlEmission Emission {get;}
    public VhdlDocument Receipt {get;}
}

/// <summary>Explicit finite local resource. One atomic control-index replacement commits complete immutable closures.</summary>
public sealed class VhdlArtifactStore
{
    private readonly VhdlArtifactStoreOptions options;private readonly string root;
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    public VhdlArtifactStore(VhdlArtifactStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);if(!Path.IsPathFullyQualified(options.Root)||options.Sources is null||options.Clock is null||!Enum.IsDefined(options.Qualification)||options.ResourceId.Length is <1 or >128||options.ResourceId.Any(c=>!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-')))
            throw Error("StoreConfiguration","Explicit trusted local resource/source/clock configuration required.",VhdlStatus.InvalidRequest);
        this.options=options;root=Path.GetFullPath(options.Root); // Passive: no source/store access or creation.
    }
    public VhdlOwnedArtifact Export(VhdlDocument request,CancellationToken cancellationToken=default)
        => Controlled(request,cancellationToken,token=>ExportCore(request,token));
    public VhdlOwnedArtifact Open(string receiptId,VhdlDocument request,CancellationToken cancellationToken=default)
        => Controlled(request,cancellationToken,token=>
        {
            if(!VhdlWire.IsHash(receiptId))throw Error("ReceiptSelector","Exact owned receipt identity required.",VhdlStatus.InvalidRequest);
            if(request.Data.GetProperty("artifactId").ValueKind==JsonValueKind.String&&request.Data.GetProperty("artifactId").GetString()!=receiptId)throw Error("ArtifactContext","Request selects another owned receipt.",VhdlStatus.ForeignContext);
            using var held=Lock(false,token);var state=ReadState(token);var entry=state.Entries.SingleOrDefault(e=>e.ReceiptId==receiptId)??throw Error("NotPublished","Receipt is absent from this owned publication index.",VhdlStatus.Unavailable);
            return OpenLocked(state,entry,request,token);
        });
    public VhdlDocument Inspect(string contentId,VhdlDocument request,CancellationToken cancellationToken=default)
        => Controlled(request,cancellationToken,token=>
        {
            if(!VhdlWire.IsHash(contentId))throw Error("ArtifactSelector","Exact owned content identity required.",VhdlStatus.InvalidRequest);
            if(request.Data.GetProperty("operation").GetString()!="inspect"||request.Data.GetProperty("artifactId").GetString()!=contentId)throw Error("ArtifactContext","Inspection requires the exact selected owned document.",VhdlStatus.ForeignContext);
            using var held=Lock(false,token);var state=ReadState(token);var entry=state.Entries.FirstOrDefault(e=>e.ReceiptId==contentId||e.ManifestId==contentId||e.MapId==contentId)??throw Error("NotPublished","Content is absent from this owned publication index.",VhdlStatus.Unavailable);
            var artifact=OpenLocked(state,entry,request,token);return contentId==entry.ReceiptId?artifact.Receipt:contentId==entry.ManifestId?artifact.Emission.Manifest:artifact.Emission.Map;
        });
    private VhdlOwnedArtifact ExportCore(VhdlDocument request,CancellationToken token)
    {
        if(request.Data.GetProperty("operation").GetString()!="export")throw Error("ExportRequest","Explicit export request required.",VhdlStatus.InvalidRequest);
        var model=options.Sources.Load(request,token);var emission=new VhdlEmitter().Emit(model,request,token);token.ThrowIfCancellationRequested();EnsureRoot();using var held=Lock(true,token);
        var state=File.Exists(Path.Combine(root,"store.json"))?ReadState(token):Initialize();
        foreach(var old in state.Entries.Where(e=>e.ManifestId==emission.Manifest.Identity))return OpenLocked(state,old,request,token);
        var limits=request.Data.GetProperty("configuration").GetProperty("limits");if(state.Entries.Count>=limits.GetProperty("maxOwnedObjects").GetInt32())throw Error("RetentionCount","Owned publication count reached; cleanup is explicit.",VhdlStatus.ResourceLimit);
        int candidates=0;foreach(var path in Directory.EnumerateFileSystemEntries(Path.Combine(root,"objects")))
        {token.ThrowIfCancellationRequested();VhdlFileBoundary.RejectLinks(path);if(!Directory.Exists(path)||!VhdlWire.IsHash(Path.GetFileName(path)))throw Error("RecoveryRequired","Unexpected candidate state is preserved.",VhdlStatus.Incomplete);if(++candidates>=limits.GetProperty("maxOwnedObjects").GetInt32())throw Error("RetentionCount","Retained/uncommitted candidate count reached; explicit recovery/cleanup is required.",VhdlStatus.ResourceLimit);}
        DateTimeOffset now=options.Clock.GetUtcNow().ToUniversalTime(),expires=now.AddSeconds(limits.GetProperty("maxStoreAgeSeconds").GetInt32());
        var receipt=VhdlWire.Create(new{schema="chdl.vhdl.receipt.v1",resourceId=options.ResourceId,ownerId=state.OwnerId.ToString("D"),exportId=Guid.NewGuid().ToString("D"),requestIdentity=request.Identity,identity=model.Identity,
            manifest=new{kind="manifest",id=emission.Manifest.Identity,sha256=emission.Manifest.Identity,byteLength=emission.Manifest.Json.Length},artifactSetHash=emission.Manifest.Data.GetProperty("artifactSetHash").GetString(),publicationComplete=true,publishedUtc=now.ToString("O",CultureInfo.InvariantCulture),expiresUtc=expires.ToString("O",CultureInfo.InvariantCulture)});
        var payload=emission.Files.ToDictionary(f=>f.Path,f=>f.GetBytes(),StringComparer.Ordinal);payload.Add("map.json",VhdlFileBoundary.Utf8(emission.Map.Json));payload.Add("manifest.json",VhdlFileBoundary.Utf8(emission.Manifest.Json));payload.Add("receipt.json",VhdlFileBoundary.Utf8(receipt.Json));
        var entry=new Entry{ReceiptId=receipt.Identity,ManifestId=emission.Manifest.Identity,MapId=emission.Map.Identity,ExpiresUtcTicks=expires.UtcTicks};state.Entries.Add(entry);byte[] index=Wrap(state);
        if(index.Length>65536||Footprint(token)+payload.Values.Sum(v=>(long)v.Length)+index.Length>limits.GetProperty("maxStoreBytes").GetInt64())throw Error("StoreBytes","Composed store/staging/index reserve exceeds the selected byte budget.",VhdlStatus.ResourceLimit);
        string stage=Path.Combine(root,"staging",Guid.NewGuid().ToString("N")),final=ObjectPath(receipt.Identity);VhdlFileBoundary.RejectLinks(stage);Directory.CreateDirectory(stage);bool staged=true;
        try
        {
            foreach(var pair in payload){token.ThrowIfCancellationRequested();VhdlFileBoundary.WriteNew(Path.Combine(stage,pair.Key),pair.Value);}
            options.Sources.Revalidate(model,token);VhdlBundleReader.Verify(stage,emission,token);token.ThrowIfCancellationRequested();VhdlFileBoundary.RejectLinks(final);
            if(File.Exists(final)||Directory.Exists(final))throw Error("UnpublishedCollision","Existing candidate is preserved for explicit recovery.",VhdlStatus.Incomplete);
            Directory.Move(stage,final);staged=false;
            if(options.Qualification==VhdlPublicationQualification.InterruptBeforeIndexCommit)throw Error("InterruptedPublication","Interrupted before atomic owned-index commit; complete candidate remains untrusted.",VhdlStatus.Incomplete);
            token.ThrowIfCancellationRequested();WriteIndex(index);return new(emission,receipt);
        }
        finally{if(staged&&Directory.Exists(stage))DeleteKnown(stage,payload.Keys.ToHashSet(StringComparer.Ordinal));}
    }
    private VhdlOwnedArtifact OpenLocked(State state,Entry entry,VhdlDocument request,CancellationToken token)
    {
        if(entry.ExpiresUtcTicks<=options.Clock.GetUtcNow().UtcTicks)throw Error("Expired","Owned publication expired; cleanup is explicit.",VhdlStatus.Unavailable);
        string directory=ObjectPath(entry.ReceiptId);byte[] bytes=VhdlFileBoundary.Read(Path.Combine(directory,"receipt.json"),32768,token);
        if(VhdlFileBoundary.Hash(bytes)!=entry.ReceiptId)throw Error("ReceiptCommitment","Receipt differs from the independent owned index.");var receipt=VhdlWire.Parse(bytes,token);
        if(receipt.Schema!="chdl.vhdl.receipt.v1"||receipt.Data.GetProperty("ownerId").GetGuid()!=state.OwnerId||receipt.Data.GetProperty("resourceId").GetString()!=options.ResourceId||receipt.Data.GetProperty("manifest").GetProperty("sha256").GetString()!=entry.ManifestId||DateTimeOffset.ParseExact(receipt.Data.GetProperty("expiresUtc").GetString()!,"O",CultureInfo.InvariantCulture).UtcTicks!=entry.ExpiresUtcTicks)
            throw Error("OwnedCommitment","Receipt owner/context/manifest/lifetime differs from the owned index.");
        var export=VhdlBundleReader.ExportRequest(request);var model=options.Sources.Load(export,token);
        if(CanonicalJson.Canonical(receipt.Data.GetProperty("identity"))!=CanonicalJson.Canonical(model.Identity))throw Error("ForeignContext","Receipt differs from the actual current model/options.",VhdlStatus.ForeignContext);
        var emission=new VhdlEmitter().Emit(model,export,token);
        if(emission.Manifest.Identity!=entry.ManifestId||emission.Map.Identity!=entry.MapId||receipt.Data.GetProperty("artifactSetHash").GetString()!=emission.Manifest.Data.GetProperty("artifactSetHash").GetString())throw Error("EmissionCommitment","Published closure differs from actual current reconstruction.");
        VhdlBundleReader.Verify(directory,emission,token);options.Sources.Revalidate(model,token);return new(emission,receipt);
    }
    public IReadOnlyList<string> CleanupExpired(CancellationToken cancellationToken=default)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(30000);var token=deadline.Token;
        try
        {
            using var held=Lock(false,token);var state=ReadState(token);var expired=state.Entries.Where(e=>e.ExpiresUtcTicks<=options.Clock.GetUtcNow().UtcTicks).ToArray();var allowed=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
            foreach(var e in expired)
            {
                string directory=ObjectPath(e.ReceiptId);var manifest=VhdlWire.Parse(VhdlFileBoundary.Read(Path.Combine(directory,"manifest.json"),65536,token),token);
                if(manifest.Identity!=e.ManifestId)throw Error("CleanupCommitment","Changed closure is preserved for explicit recovery.",VhdlStatus.Incomplete);
                var names=manifest.Data.GetProperty("files").EnumerateArray().Select(f=>f.GetProperty("path").GetString()!).Concat(new[]{"map.json","manifest.json","receipt.json"}).ToHashSet(StringComparer.Ordinal);ValidateKnown(directory,names);allowed[directory]=names;
            }
            if(expired.Length==0)return Array.Empty<string>();state.Entries.RemoveAll(e=>expired.Any(x=>x.ReceiptId==e.ReceiptId));token.ThrowIfCancellationRequested();WriteIndex(Wrap(state));
            foreach(var pair in allowed){token.ThrowIfCancellationRequested();DeleteKnown(pair.Key,pair.Value);}return Array.AsReadOnly(expired.Select(e=>e.ReceiptId).ToArray());
        }
        catch(OperationCanceledException){throw Error("Canceled","Explicit cleanup canceled; committed revocations remain authoritative.",cancellationToken.IsCancellationRequested?VhdlStatus.Canceled:VhdlStatus.ResourceLimit);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or ProtocolContractException){throw Error("CleanupState","Unverified cleanup state is preserved for explicit recovery.",VhdlStatus.Incomplete);}
    }
    private T Controlled<T>(VhdlDocument request,CancellationToken user,Func<CancellationToken,T> action)
    {
        ArgumentNullException.ThrowIfNull(request);if(request.Schema!="chdl.vhdl.request.v1"||request.Data.GetProperty("resourceId").GetString()!=options.ResourceId)throw Error("ResourceContext","Request belongs to a different configured resource.",VhdlStatus.ForeignContext);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(user);deadline.CancelAfter(request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxOperationMilliseconds").GetInt32());
        try{deadline.Token.ThrowIfCancellationRequested();return action(deadline.Token);}
        catch(OperationCanceledException){throw Error(user.IsCancellationRequested?"Canceled":"OperationDeadline","Owned artifact operation canceled or exceeded its deadline.",user.IsCancellationRequested?VhdlStatus.Canceled:VhdlStatus.ResourceLimit);}
        catch(VhdlAdmissionException e)when(e.Status==VhdlStatus.Canceled&&!user.IsCancellationRequested){throw Error("OperationDeadline","Owned artifact operation exceeded its deadline.",VhdlStatus.ResourceLimit);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){throw Error("ArtifactIO","Owned artifact I/O failed; no partial closure is trusted.",VhdlStatus.Incomplete);}
        catch(ProtocolContractException){throw Error("StoreEncoding","Owned control encoding/integrity is invalid.");}
        catch(JsonException){throw Error("StoreEncoding","Owned control encoding/fields are invalid.");}
    }
    private void EnsureRoot()
    {
        VhdlFileBoundary.RejectLinks(root);if(File.Exists(root))throw Error("ResourcePath","Configured output root is a file.",VhdlStatus.OwnershipMismatch);
        if(Directory.Exists(root)&&!File.Exists(Path.Combine(root,"store.json"))&&Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"||!File.Exists(p)||new FileInfo(p).Length!=0))throw Error("UnownedRoot","An existing nonempty directory cannot become an owned Vhdl resource.",VhdlStatus.OwnershipMismatch);
        Directory.CreateDirectory(root);
    }
    private FileStream Lock(bool create,CancellationToken token)
    {
        VhdlFileBoundary.RejectLinks(root);string path=Path.Combine(root,".lock");VhdlFileBoundary.RejectLinks(path);
        if(!create&&(!Directory.Exists(root)||!File.Exists(path)||!File.Exists(Path.Combine(root,"store.json"))))throw Error("NotPublished","Owned resource is absent or not initialized.",VhdlStatus.Unavailable);
        var elapsed=Stopwatch.StartNew();while(true)
        {token.ThrowIfCancellationRequested();try{return new(path,create?FileMode.OpenOrCreate:FileMode.Open,FileAccess.ReadWrite,FileShare.None);}catch(IOException){if(elapsed.ElapsedMilliseconds>30000)throw Error("StoreBusy","Owned resource lock exceeded its deadline.",VhdlStatus.ResourceLimit);Thread.Sleep(10);}}
    }
    private State Initialize()
    {
        if(Directory.EnumerateFileSystemEntries(root).Any(p=>Path.GetFileName(p)!=".lock"))throw Error("UnownedRoot","A nonempty directory cannot be initialized.",VhdlStatus.OwnershipMismatch);
        var state=new State{OwnerId=Guid.NewGuid(),ResourceId=options.ResourceId,ResourceBinding=VhdlFileBoundary.Hash(VhdlFileBoundary.Utf8(root))};WriteIndex(Wrap(state));
        foreach(string child in new[]{"objects","staging"}){string path=Path.Combine(root,child);VhdlFileBoundary.RejectLinks(path);Directory.CreateDirectory(path);}return state;
    }
    private State ReadState(CancellationToken token)
    {
        var value=CanonicalJson.Parse(VhdlFileBoundary.Read(Path.Combine(root,"store.json"),65536,token),65536);
        if(value.ValueKind!=JsonValueKind.Object||value.EnumerateObject().Count()!=3||!value.TryGetProperty("schema",out var schema)||schema.ValueKind!=JsonValueKind.String||schema.GetString()!="chdl.vhdl.local-store.v1"||!value.TryGetProperty("payload",out var payload)||payload.ValueKind!=JsonValueKind.Object)throw Error("StoreVersion","Unsupported owned control schema.");
        CanonicalJson.VerifyIntegrity(value);
        string[] fields=["version","ownerId","resourceId","resourceBinding","entries"];if(payload.EnumerateObject().Count()!=fields.Length||fields.Any(f=>!payload.TryGetProperty(f,out _))||payload.GetProperty("entries").ValueKind!=JsonValueKind.Array)throw Error("StoreState","Complete owned control fields are required.");
        string[] entryFields=["receiptId","manifestId","mapId","expiresUtcTicks"];foreach(var row in payload.GetProperty("entries").EnumerateArray())if(row.ValueKind!=JsonValueKind.Object||row.EnumerateObject().Count()!=entryFields.Length||entryFields.Any(f=>!row.TryGetProperty(f,out _)))throw Error("StoreState","Complete owned entry fields are required.");
        var state=JsonSerializer.Deserialize<State>(payload,Json)??throw Error("StoreState","Owned index is missing.");
        if(state.Version!=1||state.OwnerId==Guid.Empty||state.ResourceId!=options.ResourceId||state.ResourceBinding!=VhdlFileBoundary.Hash(VhdlFileBoundary.Utf8(root)))throw Error("ForeignStore","Owned resource/physical binding differs from configured root.",VhdlStatus.OwnershipMismatch);
        if(state.Entries.Count>16||state.Entries.Select(e=>e.ReceiptId).Distinct(StringComparer.Ordinal).Count()!=state.Entries.Count||state.Entries.Any(e=>e is null||!VhdlWire.IsHash(e.ReceiptId)||!VhdlWire.IsHash(e.ManifestId)||!VhdlWire.IsHash(e.MapId)||e.ExpiresUtcTicks<1||e.ExpiresUtcTicks>DateTime.MaxValue.Ticks))throw Error("StoreState","Malformed owned entry identities/count/lifetimes.");return state;
    }
    private static byte[] Wrap(State state)=>VhdlFileBoundary.Utf8(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema="chdl.vhdl.local-store.v1",payload=state},Json)))));
    private void WriteIndex(byte[] bytes)
    {
        if(bytes.Length>65536)throw Error("IndexBytes","Owned index exceeds its finite budget.",VhdlStatus.ResourceLimit);string path=Path.Combine(root,"store.json"),temporary=path+".tmp."+Guid.NewGuid().ToString("N");VhdlFileBoundary.RejectLinks(path);
        try{VhdlFileBoundary.WriteNew(temporary,bytes);File.Move(temporary,path,true);}finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    private string ObjectPath(string id){if(!VhdlWire.IsHash(id))throw Error("ObjectSelector","Exact owned content identity required.",VhdlStatus.InvalidRequest);return Path.Combine(root,"objects",id);}
    private long Footprint(CancellationToken token)
    {
        long bytes=0;int entries=0;void Scan(string directory,int depth)
        {
            if(depth>10)throw Error("StoreTree","Owned tree depth exceeds its finite cap.",VhdlStatus.ResourceLimit);
            foreach(var path in Directory.EnumerateFileSystemEntries(directory))
            {token.ThrowIfCancellationRequested();VhdlFileBoundary.RejectLinks(path);if(++entries>4096)throw Error("StoreTree","Owned tree count exceeds its finite cap.",VhdlStatus.ResourceLimit);if(Directory.Exists(path))Scan(path,depth+1);else{bytes+=new FileInfo(path).Length;if(bytes>33554432)throw Error("StoreBytes","Owned/staging tree exceeds its finite byte cap.",VhdlStatus.ResourceLimit);}}
        }
        foreach(var path in Directory.EnumerateFileSystemEntries(root))
        {VhdlFileBoundary.RejectLinks(path);string name=Path.GetFileName(path);if(name is ".lock" or "store.json"&&File.Exists(path))bytes+=new FileInfo(path).Length;else if(name is "objects" or "staging"&&Directory.Exists(path))Scan(path,1);else throw Error("UnknownStoreState","Unknown root state is preserved for explicit recovery.",VhdlStatus.Incomplete);}return bytes;
    }
    private static void ValidateKnown(string directory,HashSet<string> allowed)
    {
        int count=0;void Scan(string path,int depth)
        {
            VhdlFileBoundary.RejectLinks(path);if(depth>8)throw Error("RecoveryRequired","Unexpected tree depth is preserved.",VhdlStatus.Incomplete);
            foreach(var child in Directory.EnumerateFileSystemEntries(path))
            {VhdlFileBoundary.RejectLinks(child);if(++count>256)throw Error("RecoveryRequired","Unexpected tree count is preserved.",VhdlStatus.Incomplete);string relative=Path.GetRelativePath(directory,child).Replace(Path.DirectorySeparatorChar,'/');if(Directory.Exists(child)){if(!allowed.Any(p=>p.StartsWith(relative+"/",StringComparison.Ordinal)))throw Error("RecoveryRequired","Unknown directory is preserved.",VhdlStatus.Incomplete);Scan(child,depth+1);}else if(!allowed.Contains(relative))throw Error("RecoveryRequired","Unknown file is preserved.",VhdlStatus.Incomplete);}
        }
        Scan(directory,0);
    }
    private static void DeleteKnown(string directory,HashSet<string> allowed){ValidateKnown(directory,allowed);Directory.Delete(directory,true);}
    private static VhdlContractException Error(string code,string message,VhdlStatus status=VhdlStatus.IntegrityMismatch)=>new(code,message,status);
    private sealed class State
    {public State(){}public int Version{get;set;}=1;public Guid OwnerId{get;set;}public string ResourceId{get;set;}="";public string ResourceBinding{get;set;}="";public List<Entry> Entries{get;set;}=[];}
    private sealed class Entry
    {public Entry(){}public string ReceiptId{get;set;}="";public string ManifestId{get;set;}="";public string MapId{get;set;}="";public long ExpiresUtcTicks{get;set;}}
}
