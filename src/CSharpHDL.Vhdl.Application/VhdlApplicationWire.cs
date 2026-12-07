using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using CSharpHDL.Vhdl.Comparison;
using CSharpHDL.Vhdl.Source;
using CSharpHDL.Vhdl.Tools;

namespace CSharpHDL.Vhdl.Application;

/// <summary>Separate closed reports; no report can register a backend, reconstruct an original or publish an artifact.</summary>
public static class VhdlApplicationWire
{
    private static readonly JsonElement Schema=Read();
    public static JsonElement Describe()=>Schema;
    private static JsonElement Read(){using var stream=typeof(VhdlApplicationWire).Assembly.GetManifestResourceStream("ApplicationReports.json")??throw new InvalidOperationException("Compiled application report schema missing.");if(stream.Length>262144)throw new InvalidOperationException("Schema budget.");using var data=new MemoryStream();stream.CopyTo(data);var result=CanonicalJson.Parse(data.ToArray(),262144);ClosedJsonSchema.EnsureSupported(result);return result;}
    public static JsonElement Create(object data,int maxBytes=131072)=>Parse(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(data))),maxBytes);
    public static JsonElement Parse(JsonElement value,int maxBytes=131072)=>Parse(value.GetRawText(),maxBytes);
    public static JsonElement Parse(string json,int maxBytes=131072)
    {
        if(maxBytes is <1 or >131072)throw Error("ReportBudget","Selected application report cap is outside the finite profile.",VhdlStatus.ResourceLimit);var root=CanonicalJson.Parse(json,maxBytes);
        if(!ClosedJsonSchema.Matches(root,Schema,Schema))throw Error("ApplicationReport","Closed sealed application report required.");CanonicalJson.VerifyIntegrity(root);
        string schema=root.GetProperty("schema").GetString()!;
        if(schema=="chdl.vhdl.catalog.v1")_ = VhdlWire.Parse(root.GetProperty("capabilities"));
        else if(schema=="chdl.vhdl.workflow.v1")Workflow(root);
        else Qualification(root);
        if(Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(root))>maxBytes)throw Error("ReportBudget","Complete canonical report exceeds the selected cap.",VhdlStatus.ResourceLimit);return root;
    }
    private static void Workflow(JsonElement root)
    {
        VhdlDocument? Stage(string name){var value=root.GetProperty(name);return value.ValueKind==JsonValueKind.Null?null:VhdlWire.Parse(value);}
        var export=Stage("export");var validation=Stage("validation");var comparison=Stage("comparison");string status=root.GetProperty("status").GetString()!;
        if(export is null)throw Error("WorkflowStages","A published workflow report must retain its attempted export stage.");
        string Outcome(VhdlDocument d)=>d.Schema=="chdl.vhdl.receipt.v1"?"Exported":d.Data.GetProperty("status").GetString()!;
        string actual=Outcome(export);
        if(actual=="Exported")
        {
            if(comparison?.Schema=="chdl.vhdl.comparison.v1"&&comparison.Data.GetProperty("status").GetString()=="NativeNonSuccess")actual="NativeNonSuccess";
            else{if(validation is null)throw Error("WorkflowStages","Exported workflow lacks its explicit validation stage.");actual=Outcome(validation);if(actual=="Validated"){if(comparison is null)throw Error("WorkflowStages","Validated workflow lacks its explicit comparison stage.");actual=Outcome(comparison);}}
        }
        if(status!=actual)throw Error("WorkflowOutcome","Aggregate status contradicts an attempted/omitted stage.");
        if(export.Schema!="chdl.vhdl.receipt.v1"&&(validation is not null||comparison is not null))throw Error("WorkflowStages","Failed export cannot authorize later stages.");
        if(validation is not null&&validation.Schema!="chdl.vhdl.validation.v1"&&comparison is not null)throw Error("WorkflowStages","Failed validation cannot authorize comparison.");
        if(comparison?.Schema=="chdl.vhdl.comparison.v1")
        {
            var c=comparison.Data;if(CanonicalJson.Canonical(c.GetProperty("context").GetProperty("original"))!=CanonicalJson.Canonical(root.GetProperty("original"))||c.GetProperty("context").GetProperty("caseId").GetString()!=root.GetProperty("caseId").GetString()||c.GetProperty("nativeOutcome").GetString()!=root.GetProperty("nativeOutcome").GetString()||c.GetProperty("nativeGoalSatisfied").GetBoolean()!=root.GetProperty("nativeGoalSatisfied").GetBoolean()||c.GetProperty("receiptId").GetString()!=export.Identity)throw Error("WorkflowContext","Actual comparison differs from original/case/export authority.");
            if(CanonicalJson.Canonical(c.GetProperty("identity"))!=CanonicalJson.Canonical(export.Data.GetProperty("identity")))throw Error("WorkflowContext","Comparison/export identity differs.");
        }
        if(validation?.Schema=="chdl.vhdl.validation.v1"&&(validation.Data.GetProperty("receiptId").GetString()!=export.Identity||CanonicalJson.Canonical(validation.Data.GetProperty("identity"))!=CanonicalJson.Canonical(export.Data.GetProperty("identity"))))throw Error("WorkflowContext","Validation belongs to another export.");
        if(validation?.Schema=="chdl.vhdl.validation.v1"&&comparison?.Schema=="chdl.vhdl.comparison.v1"&&validation.Data.GetProperty("toolProfileHash").GetString()!=comparison.Data.GetProperty("context").GetProperty("toolProfileHash").GetString())throw Error("WorkflowContext","Validation and comparison used different tool profiles.");
        if(status is "Equivalent" or "NotEquivalent"&&(root.GetProperty("nativeOutcome").GetString()!="Completed"||!root.GetProperty("nativeGoalSatisfied").GetBoolean()||validation?.Schema!="chdl.vhdl.validation.v1"||validation.Data.GetProperty("status").GetString()!="Validated"||comparison?.Schema!="chdl.vhdl.comparison.v1"))throw Error("WorkflowGoal","Complete agreement needs original success and all actual successful stages.");
    }
    private static void Qualification(JsonElement root)
    {
        var context=root.GetProperty("context");if(CanonicalJson.Canonical(context.GetProperty("original"))!=CanonicalJson.Canonical(root.GetProperty("original"))||context.GetProperty("caseId").GetString()!=root.GetProperty("caseId").GetString()||context.GetProperty("requiredSamples").GetInt32()!=9)throw Error("QualificationContext","Candidate report changed the original fixed context.");
        var records=root.GetProperty("records");int mismatch=0;var ids=new HashSet<string>();var files=root.GetProperty("files").EnumerateArray().ToDictionary(f=>f.GetProperty("path").GetString()!,StringComparer.Ordinal);
        foreach(var r in records.EnumerateArray())
        {
            if(!ids.Add(r.GetProperty("checkId").GetString()!))throw Error("QualificationRecords","Duplicate mandatory check.");var expected=VhdlValue.FromJson(r.GetProperty("expected"));var actual=VhdlValue.FromJson(r.GetProperty("actual"));bool equal=expected==actual;string state=r.GetProperty("state").GetString()!;if(!expected.Type.Equals(actual.Type)||state!=(equal?"Match":"Mismatch"))throw Error("QualificationRecords","Typed actual mismatch state differs.");if(!equal)mismatch++;var g=r.GetProperty("generated");if(!files.TryGetValue(g.GetProperty("file").GetString()!,out var f)||f.GetProperty("sha256").GetString()!=g.GetProperty("hash").GetString())throw Error("QualificationFiles","Mismatch is not bound to the actual candidate file.");
        }
        if(mismatch==0||mismatch!=root.GetProperty("mismatchCount").GetInt32()||root.GetProperty("map").GetProperty("kind").GetString()!="map"||root.GetProperty("manifest").GetProperty("kind").GetString()!="manifest")throw Error("QualificationRecords","Complete precise candidate mismatch required.");
    }
    public static JsonElement Catalog(VhdlSourceFactory sources,VhdlDocument capabilities)=>Create(new{schema="chdl.vhdl.catalog.v1",profile=VhdlWire.Profile,capabilities=capabilities.Data,models=sources.ModelNames,modelAdmission="ExplicitCurrentSourceVerificationRequired",cases=VhdlComparisonCases.Names.Select(id=>new{caseId=id,modelName=VhdlComparisonCases.ModelName(id),requiredSamples=VhdlComparisonCases.RequiredSamples(id)}),dialect="IEEE1076-2008",nativeDigest=CSharpHDL.Model.IrProfile.ContractDigest,observationProfile="m09-vhdl-observation-v1",observationProfileHash=VhdlComparisonCases.ObservationIdentity,toolProfileHash=VhdlToolProfile.Identity,clockStrategy="exact-event-last-value-v1",environment="single-root-clock;acyclic-combinational;no-combinational-clock-read;exact-fs-Int64;startup-precommit-settled;no-native-delta-equality;native-01XZ;reject-UWLH-dash;expanded-specialized-flattened;source-generate-unavailable;parameter-preserving-unavailable"});
    private static VhdlContractException Error(string code,string message,VhdlStatus status=VhdlStatus.InvalidRequest)=>new(code,message,status);
}
