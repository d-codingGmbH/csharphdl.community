using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Verification.Formal;

namespace CSharpHDL.Verification.Host;

public sealed class VerificationHostException(string code,string message,string outcome="InvalidRequest"):Exception(message)
{public string Code { get; }=code;public string Outcome { get; }=outcome;}

public static class VerificationHostWire
{
    public const string RequestSchema="chdl.verification.host.request.v1",ReplySchema="chdl.verification.host.reply.v1";
    public const int MaxRows=64,MaxSignals=16,MaxBytes=262144;
    internal static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,Converters={new JsonStringEnumConverter(allowIntegerValues:false)}};
    private static readonly JsonElement Schema=ReadSchema();
    public static JsonElement DescribeSchema()=>Schema.Clone();
    internal static bool IsHash(string? s)=>s is{Length:64}&&s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool IsId(string? s)=>s is{Length:>0 and <=128}&&s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '_' or '-');
    internal static void Require(bool value,string code,string message,string outcome="InvalidRequest") {if(!value)throw new VerificationHostException(code,message,outcome);}
    public static JsonElement ParseRequest(string json)
    {
        var value=CanonicalJson.Parse(json,65536);
        Require(value.ValueKind==JsonValueKind.Object&&value.TryGetProperty("schema",out var version)&&version.ValueKind==JsonValueKind.String&&version.GetString()==RequestSchema,"UnsupportedVersion","The exact host request version is required.","Unsupported");
        if(value.TryGetProperty("operation",out var op)&&op.ValueKind==JsonValueKind.String)Require(new[]{"capabilities","describe","check","status","cancel","query"}.Contains(op.GetString()),"Operation","Unsupported host operation.","Unsupported");
        Require(ClosedJsonSchema.Matches(value,Schema.GetProperty("$defs").GetProperty("request"),Schema),"RequestSchema","Closed bounded host request required.");return value;
    }
    public static JsonElement ParseReply(string json)
    {var value=CanonicalJson.Parse(json,MaxBytes);CanonicalJson.VerifyIntegrity(value);Require(ClosedJsonSchema.Matches(value,Schema.GetProperty("$defs").GetProperty("reply"),Schema),"ReplySchema","Closed bounded host reply required.");return value;}
    public static JsonElement Create(object value)=>ParseRequest(JsonSerializer.Serialize(value,Json));
    public static JsonElement Metadata(string operation)=>Create(new{schema=RequestSchema,operation});
    public static JsonElement Check(string resourceId,string contextId,string clientKey)=>Create(new{schema=RequestSchema,operation="check",resourceId,contextId,clientKey});
    public static JsonElement Control(string operation,JsonElement reply)=>Create(new{schema=RequestSchema,operation,resourceId=reply.GetProperty("resourceId"),contextId=reply.GetProperty("contextId"),runId=reply.GetProperty("runId"),requestIdentity=reply.GetProperty("requestIdentity")});
    public static JsonElement Query(JsonElement reply,VerificationQueryKind kind,string? id=null,int offset=0,int limit=MaxRows,IEnumerable<string>? signalIds=null,int maxBytes=MaxBytes)=>Create(new
    {schema=RequestSchema,operation="query",resourceId=reply.GetProperty("resourceId"),contextId=reply.GetProperty("contextId"),runId=reply.GetProperty("runId"),requestIdentity=reply.GetProperty("requestIdentity"),executionIdentity=reply.GetProperty("executionIdentity"),selector=new{kind=kind.ToString(),id,offset,limit,signalIds=signalIds?.ToArray()??[],maxBytes}});
    internal static JsonElement Seal(object value)
    {
        var result=CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(value,Json),MaxBytes));
        Require(ClosedJsonSchema.Matches(result,Schema.GetProperty("$defs").GetProperty("reply"),Schema),"ReplySchema","Host attempted an invalid reply.");
        Require(Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(result))<=MaxBytes,"ReplyLimit","Host reply exceeds its byte budget.","ResourceLimit");return result;
    }
    internal static IReadOnlyList<VerificationQueryRow> CopyRows(IEnumerable<VerificationQueryRow> source,int maximum)
    {
        ArgumentNullException.ThrowIfNull(source);var rows=new List<VerificationQueryRow>();long bytes=0;
        void Span(VerificationSource? span)
        {
            if(span is null)return;Require(span.Path.Length is >0 and <=512&&!span.Path.StartsWith('/')&&!span.Path.Split('/').Any(p=>p is "" or "." or "..")&&!span.Path.Contains('\\')&&IsHash(span.Hash)&&span.Start>=0&&span.Length>=0&&(long)span.Start+span.Length<=1048576&&span.Declaration.Length<=4096,"SourceSpan","Bounded original source span required.");
            bytes+=span.Path.Length+span.Declaration.Length+160;
        }
        foreach(var row in source)
        {
            Require(row is not null&&rows.Count<maximum&&row.Id.Length is >0 and <=256&&Enum.IsDefined(row.Kind)&&Enum.IsDefined(row.Availability)&&row.Index is >=0 and <=1048576&&row.Outcome.Length is >0 and <=64,"EvidenceRows","Bounded typed retained evidence rows required.");
            Span(row.Source);Require(row.Values.Count<=64&&row.Values.Select(v=>v.SignalId).Distinct(StringComparer.Ordinal).Count()==row.Values.Count,"EvidenceValues","Retained signal IDs must be unique and bounded.");
            foreach(var value in row.Values)
            {
                Require(value.SignalId.Length is >0 and <=256&&value.Type.Width is >0 and <=4096&&value.Type.Domain is "Logic4" or "Bits4" or "Predicate"&&value.Bits.Length==value.Type.Width&&value.Bits.All(c=>c is '0' or '1' or 'X' or 'Z'),"EvidenceValue","Exact typed four-state bits required.");Span(value.Source);bytes+=value.Bits.Length+value.SignalId.Length+128;
            }
            Require(row.Phase is null||row.Phase.Length<=64,"EvidencePhase","Explicit bounded phase label required.");
            Require(row.Time is null||row.Time.Length is >0 and <=40&&row.Time.All(char.IsAsciiDigit),"EvidenceTime","Exact nonnegative decimal time/step required.");
            Require((row.Delta is null or >=0)&&(row.Rationale is null||row.Rationale.Length<=1024),"EvidenceDetail","Bounded delta/rationale required.");
            Require(row.WitnessHash is null||IsHash(row.WitnessHash),"EvidenceWitness","An exact retained witness hash is required.");
            bytes+=row.Id.Length+row.Outcome.Length+(row.Rationale?.Length??0)+256;Require(bytes<=4194304,"RetainedLimit","Retained rows exceed four MiB.","ResourceLimit");
            rows.Add(row with{Values=Array.AsReadOnly(row.Values.Select(v=>v with{Type=v.Type with{},Source=v.Source with{}}).ToArray())});
        }
        Require(rows.Select(r=>(r.Kind,r.Id,r.Index)).Distinct().Count()==rows.Count,"EvidenceRows","Retained row identities must be unique.");return Array.AsReadOnly(rows.ToArray());
    }
    private static JsonElement ReadSchema()
    {using var stream=typeof(VerificationHostWire).Assembly.GetManifestResourceStream("CSharpHDL.Verification.Host.Schema.v1")??throw new InvalidOperationException("Compiled host schema missing.");using var bytes=new MemoryStream();stream.CopyTo(bytes);var schema=CanonicalJson.Parse(bytes.ToArray(),262144);ClosedJsonSchema.EnsureSupported(schema);return schema;}
}
