using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

internal sealed partial class Ecp5OwnedJobStore<TTask> where TTask:class
{
    internal const long ComparisonArchiveBytes=8388608,ComparisonExternalMetadataReserve=262144;
    private const string ArchiveSchema="chdl.eda.ecp5-comparison-job-archive.v1";
    private sealed record ArchiveSource(string Logical,string Producer,string Path);
    private string ArchiveManifest(Guid id)=>Path.Combine(root,"archives","jobs",id.ToString("D")+".json");
    internal Ecp5PhysicalComparisonArchive ReadComparisonArchive(Guid id,CancellationToken token)
    {
        if(StoreVersion!=170||!Exists())throw Error("ComparisonStoreRequired");using var held=Lock(false);
        return VerifyComparisonArchive(ReadState(),id,token);
    }
    internal Ecp5PhysicalComparisonArchive ArchiveComparison(Guid jobId,IReadOnlyDictionary<string,string> reusableFiles,CancellationToken token)
        =>ArchiveComparison(jobId,reusableFiles,Ecp5PhysicalComparisonArchiveProfile.Original8MiBV1,token);
    internal Ecp5PhysicalComparisonArchive ArchiveComparison(Guid jobId,IReadOnlyDictionary<string,string> reusableFiles,Ecp5PhysicalComparisonArchiveProfile archiveProfile,CancellationToken token)
    {
        long archiveBytes=archiveProfile switch
        {
            Ecp5PhysicalComparisonArchiveProfile.Original8MiBV1=>ComparisonArchiveBytes,
            Ecp5PhysicalComparisonArchiveProfile.Reviewed10MiBV1=>10485760,
            Ecp5PhysicalComparisonArchiveProfile.Reviewed16MiBV1=>16777216,
            _=>throw Error("ComparisonArchiveProfile")
        };
        if(StoreVersion!=170)throw Error("ComparisonStoreRequired");ArgumentNullException.ThrowIfNull(reusableFiles);
        if(reusableFiles.Count>65536)throw Error("ComparisonArchiveCatalogLimit");Ecp5PhysicalComparisonArchive result;
        using(var held=Lock(false))
        {
            var state=ReadState();var record=state.Jobs.SingleOrDefault(j=>j.JobId==jobId)??throw Error("AbsentJob");VerifyOwned(record);
            if(Active(record.Lifecycle)||!SessionFree(jobId))throw Error("JobActive");
            using var lease=new FileStream(Path.Combine(Job(jobId),".lease"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            using var session=new FileStream(Path.Combine(Job(jobId),".session"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            if(!PreflightSessionsFree(Job(jobId)))throw Error("TerminationUnconfirmed");
            var terminal=state.ComparisonTerminals!.Single(t=>t.Status.JobId==jobId);
            // Only another committed archive is a prior CAS owner. A failed
            // earlier invocation may already have written this job's blobs;
            // those still belong to this job's complete retention charge.
            var priorBlobs=new HashSet<string>(StringComparer.Ordinal);
            foreach(var id in state.ComparisonArchives!.Keys.Where(id=>id!=jobId))
                foreach(var file in VerifyComparisonArchive(state,id,token).Files.Where(f=>f.Storage=="Blob"))priorBlobs.Add(file.Sha256);
            if(record.Artifacts.Count>0)VerifyArtifactSnapshot(record);
            VerifyStoredPreflight(record,token);
            if(ComparisonWorkBytes(Job(jobId))>WorkBytes)throw Error("CandidateWorkLimit");
            // No process or next slot can start in this store transition. The
            // main scratch is explicitly disposable and never an artifact root.
            string scratch=Path.Combine(Job(jobId),"scratch");Ecp5JobScratch.Check(scratch,ScratchBytes);Directory.Delete(scratch,true);Directory.CreateDirectory(scratch);
            var sources=ComparisonArchiveSources(record,token);
            string repository=profile.ComparisonSourceRoot??throw Error("ComparisonRegistrationMissing");
            var references=new List<Ecp5PhysicalComparisonArchiveFile>();long stored=0;var newBlobs=new HashSet<string>(StringComparer.Ordinal);
            Directory.CreateDirectory(Path.Combine(root,"archives","blobs"));Directory.CreateDirectory(Path.Combine(root,"archives","jobs"));
            foreach(var source in sources.OrderBy(s=>s.Logical,StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();Regular(source.Path);long bytes=new FileInfo(source.Path).Length;string hash=Ecp5JobRegistration.FileHash(source.Path,WorkBytes,token);
                string path;string storage;
                if(reusableFiles.TryGetValue(hash,out var owned)&&Path.IsPathFullyQualified(owned)&&Path.GetFullPath(owned).StartsWith(Job(jobId)+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Error("ComparisonExistingBlobOwned");
                if(reusableFiles.TryGetValue(hash,out var existing)&&Path.IsPathFullyQualified(existing)&&
                    Path.GetFullPath(existing).StartsWith(repository+Path.DirectorySeparatorChar,StringComparison.Ordinal)&&!Path.GetFullPath(existing).StartsWith(Job(jobId)+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                {
                    path=Path.GetFullPath(existing);Regular(path);
                    if(path.StartsWith(Path.Combine(root,"archives","blobs")+Path.DirectorySeparatorChar,StringComparison.Ordinal)&&!priorBlobs.Contains(hash))throw Error("ComparisonExistingUncommittedBlob");
                    if(new FileInfo(path).Length!=bytes||Ecp5JobRegistration.FileHash(path,WorkBytes,token)!=hash)throw Error("ComparisonExistingBlobChanged");storage="Existing";
                }
                else
                {
                    path=Path.Combine(root,"archives","blobs",hash);storage="Blob";
                    if(!priorBlobs.Contains(hash)&&newBlobs.Add(hash))stored=checked(stored+bytes);
                    if(stored>archiveBytes-ComparisonExternalMetadataReserve)throw Error("ComparisonArchiveBudget");
                    if(File.Exists(path))
                    {Regular(path);if(new FileInfo(path).Length!=bytes||Ecp5JobRegistration.FileHash(path,WorkBytes,token)!=hash)throw Error("ComparisonBlobChanged");}
                    else
                    {
                        Atomic(path,Read(source.Path,checked((int)WorkBytes)),checked((int)WorkBytes));
                        if(Ecp5JobRegistration.FileHash(path,WorkBytes,token)!=hash)throw Error("ComparisonBlobChanged");
                    }
                }
                references.Add(new(source.Logical,source.Producer,hash,bytes,storage,Path.GetRelativePath(repository,path).Replace('\\','/')));
            }
            byte[] wire=Utf8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new{schema=ArchiveSchema,jobId,attemptId=record.AttemptId,jobPlanHash=record.JobPlanHash,terminalSnapshotHash=terminal.SnapshotHash,files=references},Json),1048576))));
            if(wire.Length>262144||stored+wire.LongLength>archiveBytes-ComparisonExternalMetadataReserve)throw Error("ComparisonArchiveBudget");
            string manifest=ArchiveManifest(jobId);if(File.Exists(manifest)){if(!Read(manifest,262144).AsSpan().SequenceEqual(wire))throw Error("ComparisonArchiveChanged");}else Atomic(manifest,wire,262144);
            string manifestHash=Hash(wire);state.ComparisonArchives![jobId]=manifestHash;
            result=VerifyComparisonArchive(state,jobId,token);
            VerifyArchiveSources(record,result,token);
            if(Footprint(state)>StoreBytes)throw Error("StoreLimit");Save(state);
        }
        // Supported cleanup reopens/validates the committed archive first; the
        // attempt and terminal ledgers remain durable after removing this tree.
        Cleanup(jobId);return ReadComparisonArchive(jobId,token);
    }
    private Ecp5PhysicalComparisonArchive VerifyComparisonArchive(State state,Guid id,CancellationToken token)
    {
        string expected=state.ComparisonArchives?.GetValueOrDefault(id)??throw Error("ComparisonArchiveRequired");byte[] bytes=Read(ArchiveManifest(id),262144);
        if(Hash(bytes)!=expected)throw Error("ComparisonArchiveChanged");var manifest=CanonicalJson.Parse(bytes,262144);CanonicalJson.VerifyIntegrity(manifest);
        if(!manifest.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(new[]{"schema","jobId","attemptId","jobPlanHash","terminalSnapshotHash","files","recordIntegrity"}))throw Error("ComparisonArchiveShape");
        var terminal=state.ComparisonTerminals!.Single(t=>t.Status.JobId==id);
        if(manifest.GetProperty("schema").GetString()!=ArchiveSchema||manifest.GetProperty("jobId").GetGuid()!=id||manifest.GetProperty("attemptId").GetGuid()!=terminal.Status.AttemptId||manifest.GetProperty("jobPlanHash").GetString()!=terminal.Status.JobPlanHash||manifest.GetProperty("terminalSnapshotHash").GetString()!=terminal.SnapshotHash)throw Error("ComparisonArchiveIdentity");
        string repository=profile.ComparisonSourceRoot??throw Error("ComparisonRegistrationMissing");var rows=JsonSerializer.Deserialize<Ecp5PhysicalComparisonArchiveFile[]>(manifest.GetProperty("files"),Json)??throw Error("ComparisonArchiveShape");
        if(rows.Length is <2 or >8192||rows.Select(f=>f.LogicalPath).Distinct(StringComparer.Ordinal).Count()!=rows.Length)throw Error("ComparisonArchiveShape");
        foreach(var row in manifest.GetProperty("files").EnumerateArray())if(!row.EnumerateObject().Select(p=>p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(new[]{"logicalPath","producerStage","sha256","bytes","storage","relativePath"}))throw Error("ComparisonArchiveShape");
        foreach(var f in rows)
        {
            token.ThrowIfCancellationRequested();EdaOfflinePlanner.CheckPath(f.LogicalPath);EdaOfflinePlanner.CheckPath(f.RelativePath);
            if(!ValidHash(f.Sha256)||f.Bytes<0||f.Bytes>WorkBytes||f.Storage is not("Blob" or "Existing"))throw Error("ComparisonArchiveShape");
            string path=Path.GetFullPath(Path.Combine(repository,f.RelativePath));if(!path.StartsWith(repository+Path.DirectorySeparatorChar,StringComparison.Ordinal)||path.StartsWith(Job(id)+Path.DirectorySeparatorChar,StringComparison.Ordinal))throw Error("ComparisonArchivePath");
            if(f.Storage=="Blob"&&path!=Path.Combine(root,"archives","blobs",f.Sha256))throw Error("ComparisonArchivePath");
            Regular(path);if(new FileInfo(path).Length!=f.Bytes||Ecp5JobRegistration.FileHash(path,WorkBytes,token)!=f.Sha256)throw Error("ComparisonArchiveArtifactChanged");
        }
        foreach(var artifact in terminal.Artifacts)
            if(!rows.Any(r=>r.LogicalPath==artifact.LogicalPath&&r.Sha256==artifact.Sha256&&r.Bytes==artifact.Bytes))throw Error("ComparisonArchiveIncomplete");
        return new(ArchiveSchema,id,terminal.Status.AttemptId,terminal.Status.JobPlanHash,terminal.SnapshotHash,Array.AsReadOnly(rows),expected);
    }
    private IReadOnlyList<ArchiveSource> ComparisonArchiveSources(Record record,CancellationToken token)
    {
        var sources=new List<ArchiveSource>();int count=0;var plan=ReadPlan(record);
        var materials=plan.GetProperty("files").EnumerateArray().Select(f=>f.GetProperty("logicalPath").GetString()!).ToHashSet(StringComparer.Ordinal);
        var producers=record.Stages.SelectMany(s=>s.Artifacts??[]).ToDictionary(a=>a.LogicalPath,a=>a.ProducerStage,StringComparer.Ordinal);
        void Tree(string directory,string prefix,string producer)
        {
            void Walk(string path,int depth)
            {
                token.ThrowIfCancellationRequested();if(depth>24)throw Error("ComparisonArchiveLimit");DirectoryRoot(path);
                foreach(string p in Directory.EnumerateFileSystemEntries(path))
                {
                    token.ThrowIfCancellationRequested();if(++count>8192)throw Error("ComparisonArchiveLimit");RejectLinks(p);
                    if(Directory.Exists(p))Walk(p,depth+1);
                    else
                    {
                        Regular(p);string logical=prefix+Path.GetRelativePath(directory,p).Replace('\\','/');
                        string origin=producer=="route"?producers.GetValueOrDefault(logical)??(materials.Contains(logical)?"material":"unverified-partial"):producer;
                        sources.Add(new(logical,origin,p));
                    }
                }
            }
            Walk(directory,0);
        }
        Tree(Path.Combine(Job(record.JobId),"work"),"","route");Tree(Path.Combine(Job(record.JobId),"preflight"),"preflight/","fresh-preflight");Tree(Path.Combine(Job(record.JobId),"controller"),"controller/","controller");
        foreach(string name in new[]{"owner.json","plan.json"})sources.Add(new(name,"controller",Path.Combine(Job(record.JobId),name)));
        foreach(var stage in plan.GetProperty("stages").EnumerateArray().Where(s=>s.GetProperty("executionKind").GetString()=="GuardedProcess"))
        {string id=stage.GetProperty("id").GetString()!,dir=Path.Combine(Job(record.JobId),"control-"+id);if(Directory.Exists(dir))Tree(dir,"control/"+id+"/",id+"-guardian");}
        if(sources.Select(s=>s.Logical).Distinct(StringComparer.Ordinal).Count()!=sources.Count)throw Error("ComparisonArchiveDuplicate");return sources;
    }
    private void VerifyStoredPreflight(Record record,CancellationToken token)
    {
        if(record.PreflightFiles is not{ } expected)return;
        var current=ComparisonArchiveSources(record,token).Where(s=>s.Logical.StartsWith("preflight/",StringComparison.Ordinal)).ToArray();
        if(current.Length!=expected.Count||current.Any(s=>!expected.TryGetValue(s.Logical[10..],out var hash)||Ecp5JobRegistration.FileHash(s.Path,WorkBytes,token)!=hash))throw Error("ComparisonPreflightArtifactChanged");
    }
    private void VerifyArchiveSources(Record record,Ecp5PhysicalComparisonArchive archive,CancellationToken token)
    {
        VerifyStoredPreflight(record,token);var sources=ComparisonArchiveSources(record,token);
        if(sources.Count!=archive.Files.Count)throw Error("ComparisonArchiveSourceChanged");
        var rows=archive.Files.ToDictionary(f=>f.LogicalPath,StringComparer.Ordinal);
        foreach(var source in sources)
        {
            token.ThrowIfCancellationRequested();if(!rows.TryGetValue(source.Logical,out var row)||row.ProducerStage!=source.Producer||new FileInfo(source.Path).Length!=row.Bytes||Ecp5JobRegistration.FileHash(source.Path,WorkBytes,token)!=row.Sha256)throw Error("ComparisonArchiveSourceChanged");
        }
    }
    private void CheckComparisonArchiveRoot(State state)
    {
        string path=Path.Combine(root,"archives");if(!Directory.Exists(path))return;DirectoryRoot(path);
        foreach(string child in Directory.EnumerateFileSystemEntries(path))
        {
            string name=Path.GetFileName(child);if(name is not("blobs" or "jobs"))throw Error("ComparisonArchivePath");DirectoryRoot(child);
            foreach(string file in Directory.EnumerateFileSystemEntries(child))
            {
                Regular(file);string leaf=Path.GetFileName(file);
                if(name=="blobs"?!ValidHash(leaf):!leaf.EndsWith(".json",StringComparison.Ordinal)||!Guid.TryParseExact(leaf[..^5],"D",out var id)||!state.ComparisonTerminals!.Any(t=>t.Status.JobId==id))throw Error("ComparisonArchivePath");
            }
        }
    }
    private void VerifyAllComparisonArchives(State state)
    {foreach(var id in state.ComparisonArchives!.Keys)VerifyComparisonArchive(state,id,CancellationToken.None);}
}
