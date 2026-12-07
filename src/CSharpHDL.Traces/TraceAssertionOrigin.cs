using System.Text.Json;

namespace CSharpHDL.Traces;

/// <summary>Trusted host authority for immutable original assertion facts, never selected by serialized input.</summary>
public interface ITraceAssertionAuthority
{
    TraceAssertionOrigin Read(TraceRunKey key,string assertionId,TraceInspectionMode sourceMode,int maxExcerptUtf16,CancellationToken cancellationToken=default);
}

/// <summary>Owned terminal/check/source proof; raw JSON cannot construct this token.</summary>
public sealed class TraceAssertionOrigin
{
    internal TraceAssertionOrigin(Guid ownerId,TraceRunKey key,string publication,JsonElement result,JsonElement inputs,JsonElement definition,JsonElement assumptions,string completion,JsonElement assertion,string factOrigin,
        JsonElement signal,JsonElement selector,string sourceResolution,string? excerpt,int? excerptStart)
    {
        OwnerId=ownerId;Key=key;PublicationIdentity=publication;OriginalResult=result.Clone();OriginalInputs=inputs.Clone();Definition=definition.Clone();Assumptions=assumptions.Clone();Completion=completion;Assertion=assertion.Clone();FactOrigin=factOrigin;
        Signal=signal.Clone();Selector=selector.Clone();SourceResolution=sourceResolution;Excerpt=excerpt;ExcerptStartUtf16=excerptStart;
    }
    public Guid OwnerId {get;}
    public TraceRunKey Key {get;}
    public string PublicationIdentity {get;}
    public JsonElement OriginalResult {get;}
    public JsonElement OriginalInputs {get;}
    public JsonElement Definition {get;}
    public JsonElement Assumptions {get;}
    public string Completion {get;}
    public JsonElement Assertion {get;}
    public string FactOrigin {get;}
    public JsonElement Signal {get;}
    public JsonElement Selector {get;}
    public string SourceResolution {get;}
    public string? Excerpt {get;}
    public int? ExcerptStartUtf16 {get;}
}
