using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using CSharpHDL.Vhdl.Artifacts;
using CSharpHDL.Vhdl.Source;
using CSharpHDL.Vhdl.Tools;

namespace CSharpHDL.Vhdl.Comparison;

/// <summary>One explicit fixed negative control. This never publishes or grants production artifact authority.</summary>
public static class VhdlWrongTranslationQualification
{
    public static JsonElement Run(VhdlSourceFactory sources,VhdlArtifactStore store,VhdlToolOptions tools,string candidateRoot,CancellationToken token=default)
    {
        ArgumentException.ThrowIfNullOrEmpty(candidateRoot);if(!Path.IsPathFullyQualified(candidateRoot))throw Error("CandidateRoot","Explicit trusted absolute fresh qualification root required.",VhdlStatus.InvalidRequest);candidateRoot=Path.GetFullPath(candidateRoot);RejectLinks(candidateRoot);if(Directory.Exists(candidateRoot)||File.Exists(candidateRoot))throw Error("CandidateCollision","Qualification output requires a fresh absent directory; existing data is preserved.",VhdlStatus.OwnershipMismatch);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(30000);var stop=deadline.Token;var origin=new VhdlNativeRunner(sources).Run("counter-reset-hold",cancellationToken:stop);string before=CanonicalJson.Canonical(origin.Result);var owned=store.Export(origin.ExportRequest,stop);var candidate=Mutate(owned.Emission);var evidence=new VhdlComparer(store,sources,tools).CompareSnapshot(candidate,origin,VhdlWire.Limits,stop);
        if(evidence.Status!=VhdlStatus.NotEquivalent||evidence.Compared!=9||evidence.Mismatches<1||before!=CanonicalJson.Canonical(origin.Result))throw Error("MissingNegativeWitness","Fixed strict-compiling candidate did not produce its complete unchanged-goal mismatch.",VhdlStatus.Incomplete);
        var first=evidence.Records.First(r=>r.GetProperty("state").GetString()=="Mismatch");
        if(evidence.Mismatches!=7||evidence.Records.Any(r=>r.GetProperty("phase").GetString()=="StartupSettled"&&r.GetProperty("state").GetString()!="Match")||first.GetProperty("time").GetString()!="1"||first.GetProperty("phase").GetString()!="Settled"||first.GetProperty("expected").GetProperty("bits").GetString()!="00000000"||first.GetProperty("actual").GetProperty("bits").GetString()!="00000001")throw Error("WrongControlWitness","The fixed control must change reset zero to one, while preserving native X startup.",VhdlStatus.Incomplete);
        sources.Revalidate(origin.Model,stop);_ = store.Open(owned.Receipt.Identity,origin.ExportRequest,stop);stop.ThrowIfCancellationRequested();RejectLinks(candidateRoot);Directory.CreateDirectory(candidateRoot);var written=new List<string>();
        try
        {
            void Write(string relative,byte[] bytes){stop.ThrowIfCancellationRequested();string full=Path.Combine(candidateRoot,relative);RejectLinks(full);Directory.CreateDirectory(Path.GetDirectoryName(full)!);using var stream=new FileStream(full,FileMode.CreateNew,FileAccess.Write,FileShare.None);written.Add(full);stream.Write(bytes);stream.Flush(true);}
            foreach(var file in candidate.Files)Write(file.Path,file.GetBytes());Write("map.json",Encoding.UTF8.GetBytes(candidate.Map.Json));Write("manifest.json",Encoding.UTF8.GetBytes(candidate.Manifest.Json));Write("qualification-only.json",Encoding.UTF8.GetBytes("{\"publicationAuthority\":false,\"control\":\"counter-reset-one\"}"));
            object Reference(string kind,VhdlDocument doc)=>new{kind,id=doc.Identity,sha256=doc.Identity,byteLength=Encoding.UTF8.GetByteCount(doc.Json)};
            return VhdlNativeOrigin.Data(new{schema="chdl.vhdl.qualification.v1",profile=VhdlWire.Profile,caseId="counter-reset-hold",control="counter-reset-one",publicationAuthority=false,status=evidence.Status.ToString(),original=origin.Original,context=origin.Context,nativeOutcome=origin.Outcome,nativeGoalSatisfied=origin.GoalSatisfied,originalUnchanged=before==CanonicalJson.Canonical(origin.Result),identity=candidate.Manifest.Data.GetProperty("identity"),files=candidate.Manifest.Data.GetProperty("files"),map=Reference("map",candidate.Map),manifest=Reference("manifest",candidate.Manifest),analysisFlags=VhdlToolProfile.Document.Data.GetProperty("analysisFlags"),analysisExecuted=evidence.Validation.AnalysisExecuted,elaborationExecuted=evidence.Validation.ElaborationExecuted,simulationExecuted=evidence.Commands.Any(c=>c.Stage=="simulation"&&c.ExitCode==0),requiredSamples=9,comparedSamples=evidence.Compared,mismatchCount=evidence.Mismatches,records=evidence.Records});
        }
        catch
        {
            // Remove only files created here; preserve any unrelated concurrent/recovery entries.
            foreach(string file in written){RejectLinks(file);if(File.Exists(file))File.Delete(file);}foreach(string dir in Directory.EnumerateDirectories(candidateRoot).OrderByDescending(p=>p.Length)){RejectLinks(dir);if(!Directory.EnumerateFileSystemEntries(dir).Any())Directory.Delete(dir);}if(!Directory.EnumerateFileSystemEntries(candidateRoot).Any())Directory.Delete(candidateRoot);throw;
        }
    }
    private static VhdlEmission Mutate(VhdlEmission input)
    {
        var old=input.Files.Single(f=>f.Path!="rtl/chdl_rules.vhd");string text=Encoding.UTF8.GetString(old.GetBytes());const string from="std_ulogic_vector'(\"00000000\")",to="std_ulogic_vector'(\"00000001\")";int at=text.IndexOf(from,StringComparison.Ordinal);if(at<0)throw Error("ControlSurface","Fixed reset literal absent; no alternative candidate is searched.",VhdlStatus.Incomplete);var file=new GeneratedVhdlFile(old.Path,Encoding.UTF8.GetBytes(text[..at]+to+text[(at+from.Length)..]));var map=JsonNode.Parse(input.Map.Json)!.AsObject();map.Remove("recordIntegrity");var row=map["files"]!.AsArray().Single(r=>r!["path"]!.GetValue<string>()==old.Path)!;row["sha256"]=file.Hash;foreach(var r in map["mappings"]!.AsArray())if(r!["generated"]!["file"]!.GetValue<string>()==old.Path)r["generated"]!["hash"]=file.Hash;
        var mapped=VhdlWire.Parse(CanonicalJson.Seal(CanonicalJson.Parse(map.ToJsonString())));var manifest=JsonNode.Parse(input.Manifest.Json)!.AsObject();manifest.Remove("recordIntegrity");manifest["files"]=map["files"]!.DeepClone();manifest["map"]!["id"]=mapped.Identity;manifest["map"]!["sha256"]=mapped.Identity;manifest["map"]!["byteLength"]=Encoding.UTF8.GetByteCount(mapped.Json);manifest["artifactSetHash"]=VhdlWire.ComputeArtifactSetHash(CanonicalJson.Parse(manifest.ToJsonString()));return new(input.Files.Select(f=>f.Path==old.Path?file:f),mapped,VhdlWire.Parse(CanonicalJson.Seal(CanonicalJson.Parse(manifest.ToJsonString()))));
    }
    private static void RejectLinks(string path){string? p=path;while(p is not null){if(new FileInfo(p).LinkTarget is not null||((File.Exists(p)||Directory.Exists(p))&&(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0))throw Error("CandidateRedirected","Redirected qualification ancestors/entries are not admitted.",VhdlStatus.OwnershipMismatch);p=Path.GetDirectoryName(p);}}
    private static VhdlContractException Error(string code,string message,VhdlStatus status)=>new(code,message,status);
}
