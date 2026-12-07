using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog.Host;

/// <summary>Trusted host registration; no executable configuration comes from the wire.</summary>
public interface IVerilogOperations
{
    VerilogDocument Execute(VerilogDocument request, CancellationToken cancellationToken = default);
}

/// <summary>Cached data only: metadata never calls the backend or probes a tool/current source.</summary>
public sealed record VerilogAvailability(bool Export = false, bool Validation = false, bool Comparison = false, bool Inspection = false,
    string SimulatorPrerequisite = "NotInspected", string CurrentSourceAdmission = "NotAdmitted");

public sealed class VerilogHost
{
    private static readonly JsonElement Schema = ReadSchema();
    private readonly IVerilogOperations? operations;
    private readonly VerilogAvailability availability;
    public VerilogHost(IVerilogOperations? operations = null, VerilogAvailability? availability = null)
    {
        this.operations = operations; this.availability = availability ?? new();
        if (operations is null && (this.availability.Export || this.availability.Validation || this.availability.Comparison || this.availability.Inspection))
            throw new ArgumentException("An available operation requires an actual trusted backend registration.");
        _ = Capabilities();
    }
    public JsonElement Describe() => VerilogWire.Describe();
    public static JsonElement DescribeInvocation() => Schema;
    public VerilogDocument Capabilities() => VerilogWire.Capabilities(availability.Export, availability.Validation,
        availability.Comparison && availability.Export && availability.Validation && availability.SimulatorPrerequisite == "Qualified",
        availability.SimulatorPrerequisite, availability.CurrentSourceAdmission, availability.Inspection);

    public JsonElement Invoke(string json, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) throw new VerilogContractException("Canceled", "Explicit invocation canceled.", VerilogStatus.Canceled);
        JsonElement value;
        try { value = CanonicalJson.Parse(json, 65536); }
        catch (ProtocolContractException error) { throw new VerilogContractException(error.Code, error.Message, error.Code == "PayloadLimit" ? VerilogStatus.ResourceLimit : VerilogStatus.InvalidRequest); }
        if (!ClosedJsonSchema.Matches(value, Schema, Schema)) throw new VerilogContractException("InvokeSchema", "Closed chdl.verilog.invoke.v1 envelope required.");
        return value.GetProperty("operation").GetString() switch
        {
            "describe" => Describe(),
            "capabilities" => Capabilities().Data,
            "execute" => Execute(VerilogWire.Parse(value.GetProperty("request"), cancellationToken), cancellationToken).Data,
            _ => throw new VerilogContractException("InvokeSchema", "Unsupported explicit operation.")
        };
    }

    public VerilogDocument Execute(VerilogDocument request, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) throw new VerilogContractException("Canceled", "Explicit operation canceled.", VerilogStatus.Canceled);
        if (request.Schema != "chdl.verilog.request.v1") throw new VerilogContractException("RequestSchema", "Validated export request required.");
        string op = request.Data.GetProperty("operation").GetString()!;
        bool available = op switch { "export" => availability.Export, "validate" => availability.Validation, "compare" => availability.Comparison, "inspect" => availability.Inspection, _ => false };
        if (!available || operations is null)
            return VerilogWire.Create(new { schema = "chdl.verilog.diagnostic.v1", requestIdentity = request.Identity, operation = op, status = "Unavailable",
                diagnostics = new[] { new { code = "NotImplemented", message = "This operation has no registered implementation.", elementId = (string?)null, instanceId = (string?)null,
                    source = (object?)null, generated = (object?)null, contextComplete = true } } });
        var result = operations.Execute(request, cancellationToken);
        string[] permitted = op switch
        {
            "export" => ["receipt", "diagnostic"], "validate" => ["validation", "diagnostic"], "compare" => ["comparison", "diagnostic"],
            "inspect" => ["receipt", "manifest", "map", "diagnostic"], _ => []
        };
        if (!permitted.Any(k => result.Schema == "chdl.verilog." + k + ".v1")) throw new VerilogContractException("ReplyKind", "Backend returned a different operation's result.");
        bool diagnostic = result.Schema == "chdl.verilog.diagnostic.v1";
        if (diagnostic && result.Data.GetProperty("operation").GetString() != op ||
            result.Data.TryGetProperty("resourceId", out var resource) && resource.GetString() != request.Data.GetProperty("resourceId").GetString() ||
            op == "inspect" && !diagnostic && result.Identity != request.Data.GetProperty("artifactId").GetString() ||
            op is "validate" or "compare" && !diagnostic && result.Data.GetProperty("receiptId").GetString() != request.Data.GetProperty("artifactId").GetString())
            throw new VerilogContractException("ForeignContext", "Backend returned a different operation/resource/artifact.", VerilogStatus.ForeignContext);
        if ((op != "inspect" || diagnostic) && result.Data.TryGetProperty("requestIdentity", out var identity) && identity.GetString() != request.Identity)
            throw new VerilogContractException("ForeignContext", "Backend result belongs to a different request.", VerilogStatus.ForeignContext);
        if (result.Data.TryGetProperty("identity", out var context))
        {
            if (CanonicalJson.Canonical(context.GetProperty("model")) != CanonicalJson.Canonical(request.Data.GetProperty("model")) ||
                context.GetProperty("exporterImplementationHash").GetString() != request.Data.GetProperty("exporterImplementationHash").GetString() ||
                context.GetProperty("configurationHash").GetString() != CanonicalJson.Hash(request.Data.GetProperty("configuration")) ||
                context.GetProperty("parametersHash").GetString() != CanonicalJson.Hash(request.Data.GetProperty("parameters")))
                throw new VerilogContractException("ForeignContext", "Backend result differs from the fixed original model/configuration/parameter context.", VerilogStatus.ForeignContext);
        }
        if (op == "compare" && result.Schema == "chdl.verilog.comparison.v1" && CanonicalJson.Canonical(result.Data.GetProperty("context")) != CanonicalJson.Canonical(request.Data.GetProperty("comparison")))
            throw new VerilogContractException("ForeignContext", "Backend changed fixed original checks, inputs, assumptions or tool context.", VerilogStatus.ForeignContext);
        if (op == "validate" && result.Schema == "chdl.verilog.validation.v1" && result.Data.GetProperty("toolProfileHash").GetString() != request.Data.GetProperty("toolProfileHash").GetString())
            throw new VerilogContractException("ForeignContext", "Backend used a different selected tool profile.", VerilogStatus.ForeignContext);
        return result;
    }

    private static JsonElement ReadSchema()
    {
        using var stream = typeof(VerilogHost).Assembly.GetManifestResourceStream("CSharpHDL.Verilog.Host.Invoke.v1.json") ?? throw new InvalidOperationException("Compiled invocation schema missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer);
        var schema = CanonicalJson.Parse(buffer.ToArray(), 262144); ClosedJsonSchema.EnsureSupported(schema); return schema;
    }
}
