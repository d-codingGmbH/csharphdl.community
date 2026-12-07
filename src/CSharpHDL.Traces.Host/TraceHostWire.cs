using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runner;

namespace CSharpHDL.Traces.Host;

public static class TraceHostWire
{
    private static readonly JsonElement Schema=Load();
    private static JsonElement Load(){using var stream=typeof(TraceHostWire).Assembly.GetManifestResourceStream("CSharpHDL.Traces.Host.Schema.v1.json")!;using var reader=new StreamReader(stream);return CanonicalJson.Parse(reader.ReadToEnd(),65536);}
    public static JsonElement Describe()=>Schema.Clone();
    public static JsonElement Parse(string json,RunnerRegistry registry)
    {
        if(json is null||json.Length>65536)throw new TraceContractException("RequestLimit","Trace invocation exceeds its finite input envelope.",TraceOperationResult.ResourceLimit);
        var value=CanonicalJson.Parse(json,65536);if(!ClosedJsonSchema.Matches(value,Schema,Schema))throw new TraceContractException("Schema","Closed trace invocation schema mismatch.");
        string operation=value.GetProperty("operation").GetString()!;
        if(value.TryGetProperty("runner",out var runner))
        {
            var inner=RunnerWire.ParseRequest(runner.GetRawText(),registry);
            if(inner.Operation!=operation)throw new TraceContractException("Operation","Outer trace operation and closed original runner operation differ.");
        }
        return value.Clone();
    }
    public static JsonElement Create(string operation,JsonElement runner,JsonElement? capture=null)
    {
        object body=operation is "run" or "start" or "replay"?new {schema="chdl.trace.invoke.v1",operation,runner,capture}:new {schema="chdl.trace.invoke.v1",operation,runner};
        return CanonicalJson.Parse(JsonSerializer.Serialize(body));
    }
    public static JsonElement Capture(bool required=true,int maxFrames=2048)=>CanonicalJson.Parse(JsonSerializer.Serialize(new {selection="AllAdmitted",required,phases=Array.Empty<string>(),maxFrames,maxSamples=32768,maxArchiveBytes=1048576,maxWork=2000000,maxMilliseconds=5000}));
    public static JsonElement Error(string code,string message,TraceOperationResult outcome=TraceOperationResult.InvalidRequest)=>Seal(new{schema="chdl.trace.host-reply.v1",operation="invoke",operationResult=outcome.ToString(),transportAccepted=false,originalGoalSatisfied=(bool?)null,artifactGoalSatisfied=(bool?)null,combinedGoalSatisfied=(bool?)null,runner=(object?)null,receipt=(object?)null,manifest=(object?)null,response=(object?)null,window=(object?)null,cleanup=(object?)null,code,message});
    public static JsonElement ValidateReply(JsonElement value)
    {
        CanonicalJson.VerifyIntegrity(value);
        string kind=value.GetProperty("schema").GetString()!;
        if(kind=="chdl.trace.response.v1"){TraceWire.Parse(value);return value;}
        if(kind is "chdl.trace.host-reply.v1" or "chdl.trace.host-capability.v1")
        {
            using var stream=typeof(TraceHostWire).Assembly.GetManifestResourceStream("CSharpHDL.Traces.Host.Reply.v1.json")!;using var reader=new StreamReader(stream);var schema=CanonicalJson.Parse(reader.ReadToEnd());
            if(!ClosedJsonSchema.Matches(value,schema,schema))throw new TraceContractException("ResponseSchema","Closed host response mismatch.");
            if(kind=="chdl.trace.host-capability.v1")return value;
            foreach(string field in new[]{"receipt","manifest","window"})if(value.GetProperty(field).ValueKind!=JsonValueKind.Null)TraceWire.Parse(value.GetProperty(field));
            var response=value.GetProperty("response");if(response.ValueKind==JsonValueKind.Object&&response.TryGetProperty("schema",out var id)&&TraceWire.SchemaNames.Contains(id.GetString()))TraceWire.Parse(response);
        }
        else if(kind!="chdl.trace.host-capability.v1")throw new TraceContractException("ResponseSchema","Unknown host reply.");
        return value;
    }
    internal static JsonElement Seal(object data)
    {
        var result=CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(data)));
        if(Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(result))>131072)throw new TraceContractException("ResponseLimit","Combined trace response exceeds its finite encoded envelope.",TraceOperationResult.ResourceLimit);
        return ValidateReply(result);
    }
}
