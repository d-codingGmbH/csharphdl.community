using System.Globalization;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;
using static CSharpHDL.Services.Composition.CompositionData;

namespace CSharpHDL.Services.Composition;

/// <summary>The same bounded current-source application boundary for CLI and IDE clients.
/// This additive M32 family does not reinterpret legacy service or trace formats.</summary>
public sealed partial class CompositionServiceApplication : IDisposable
{
    public const string ResourceId = "m32-r2-selection-v1";
    public const string RequestSchema = "chdl.services.m32.request.v1";
    public const string ReplySchema = "chdl.services.m32.reply.v1";
    public static IReadOnlyList<string> Operations { get; } = Array.AsReadOnly(new[] { "m32.describe", "m32.evaluate", "m32.session.open",
        "m32.session.advance", "m32.session.inspect", "m32.session.window", "m32.source.resolve", "m32.session.status", "m32.session.cancel", "m32.session.close",
        "m32.signal.page", "m32.session.pause", "m32.session.renew", "m32.catalog.page" });
    private readonly object gate = new();
    private readonly CompositionProjectOptions options;
    private readonly CompositionCurrentSourceHost host;
    private readonly TimeProvider clock;
    private readonly string ownerId = Guid.NewGuid().ToString("N");
    private CompositionSourceSnapshot snapshot = null!;
    private IReadOnlyDictionary<string, IReadOnlyList<CompositionDomainBinding>> domainBindings = null!;
    private string contextId = "", variant = "baseline";
    private ulong generation;
    private int evaluations, starts;
    private bool disposed, current;

    public string ContextId { get { lock (gate) return contextId; } }
    public static CompositionServiceApplication Open(CompositionProjectOptions options, CancellationToken cancellation = default)
        => Open(options, TimeProvider.System, cancellation);

    public static CompositionServiceApplication Open(CompositionProjectOptions options, TimeProvider clock, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellation); admission.CancelAfter(TimeSpan.FromSeconds(60));
        try { return new(options, clock, admission.Token); }
        catch (Exception error) { if (admission.IsCancellationRequested && !cancellation.IsCancellationRequested) throw ServiceWire.Error("AdmissionDeadline", "The complete current-source admission exceeded sixty seconds.", TraceOperationResult.ResourceLimit); throw Map(error); }
    }
    private CompositionServiceApplication(CompositionProjectOptions options, TimeProvider clock, CancellationToken token)
    { this.options = options; this.clock = clock; host = new(options, token); Evaluate("baseline", token); }

    private void Evaluate(string requestedVariant, CancellationToken cancellation)
    {
        Need(options.Sustained || evaluations < 16, "EvaluationLimit", "At most sixteen explicit evaluations belong to this owner.", TraceOperationResult.ResourceLimit);
        Need(requestedVariant is "baseline" or "producer-increment2" or "consumer-increment-plus1", "Variant", "An explicit finite counter variant is required.");
        Need(!options.Sustained || requestedVariant == "baseline", "Variant", "Evaluate the saved sustained composition sources directly.");
        EndSession("Replaced"); current = false;
        if (options.Sustained) session = null;
        else evaluations++;
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellation); admission.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var admitted = host.Compile(requestedVariant, admission.Token); var domains = CompositionDomainBindings.Build(admitted.Loaded, admission.Token);
            host.CheckCurrent(admitted, admission.Token); admission.Token.ThrowIfCancellationRequested();
            string nextContext = HashObject(new { schema = "chdl.services.m32.context.v1", resourceId = ResourceId, ownerId,
                generation = checked(generation + 1).ToString(CultureInfo.InvariantCulture), requestedVariant, options.SelectionKind,
                admitted.ProjectHash, admitted.BundleHash, admitted.ScenarioHash, admitted.ProducerFingerprint, workspace = admitted.Workspace,
                modelId = admitted.Loaded.ModelId, contentHash = admitted.Loaded.ContentHash, configurationHash = admitted.Loaded.Model.ConfigurationHash,
                sources = admitted.Files.Values.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new { f.Path, f.Sha256, utf16Length = f.Text.Length }),
                structuralIdentity = admitted.Structural?.AnalysisIdentity });
            snapshot = admitted; domainBindings = domains; variant = requestedVariant; generation++; contextId = nextContext; current = true;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && admission.IsCancellationRequested)
        { throw ServiceWire.Error("AdmissionDeadline", "The complete explicit current-source evaluation exceeded sixty seconds.", TraceOperationResult.ResourceLimit); }
    }
    private void Current(CancellationToken token)
    {
        Need(current, "RetiredContext", "Current authority was retired; explicitly evaluate saved source again.", TraceOperationResult.Stale);
        try { host.CheckCurrent(snapshot, token); }
        catch (OperationCanceledException) { throw; }
        catch { current = false; EndSession("Stale"); throw; }
    }

    public string Dispatch(string json, CancellationToken cancellation = default)
    {
        string? requestId = null; string? replyContext = null;
        try
        {
            var request = CanonicalJson.Parse(json, 65536);
            Closed(request, "schema", "requestId", "operation", "resourceId", "expectedContextId", "parameters");
            Need(Text(request, "schema") == RequestSchema, "UnsupportedVersion", "The exact additive M32 request family is required.", TraceOperationResult.Unsupported);
            requestId = Text(request, "requestId"); string operation = Text(request, "operation");
            Need(Text(request, "resourceId") == ResourceId, "ForeignResource", "This owner admits only its registered M32 resource.", TraceOperationResult.ForeignContext);
            Need(Operations.Contains(operation, StringComparer.Ordinal), "UnsupportedOperation", "The operation is outside the closed M32 service profile.", TraceOperationResult.Unsupported);
            string? expected = NullableText(request, "expectedContextId"); var parameters = request.GetProperty("parameters");
            lock (gate)
            {
                cancellation.ThrowIfCancellationRequested(); Need(!disposed, "DisposedOwner", "This service owner is closed.", TraceOperationResult.Unavailable);
                replyContext = contextId;
                Need(operation == "m32.describe" && expected is null || expected == contextId, "StaleContext", "The exact owner/evaluation context is required.", TraceOperationResult.Stale);
                ExpireSession();
                object data;
                if (operation == "m32.evaluate")
                { Closed(parameters, "variant"); Evaluate(Text(parameters, "variant"), cancellation); replyContext = contextId; data = Description(); }
                else if (operation is "m32.session.status" or "m32.session.cancel" or "m32.session.close")
                {
                    // Owned retirement remains possible after dirty source or a compiler/configuration change.
                    Closed(parameters, "sessionId"); var owned = Owned(Text(parameters, "sessionId"));
                    if (operation == "m32.session.cancel") EndSession("Canceled");
                    if (operation == "m32.session.close") { EndSession("Closed"); owned.Terminal = "Closed"; }
                    data = SessionReply(owned, null, execution: false, disposition: operation[(operation.LastIndexOf('.') + 1)..]);
                }
                else
                {
                    Current(cancellation);
                    if (operation == "m32.describe") { Closed(parameters); data = Description(); }
                    else if (operation == "m32.signal.page") data = SignalPage(parameters);
                    else if (operation == "m32.catalog.page") data = CatalogPage(parameters);
                    else data = SessionOperation(operation, parameters, cancellation);
                    Current(cancellation); cancellation.ThrowIfCancellationRequested();
                    if (options.Sustained && operation is ("m32.session.advance" or "m32.session.pause" or "m32.session.renew"))
                        RenewLease(session!);
                }
                return Encode(requestId, replyContext, TraceOperationResult.Succeeded, data, null);
            }
        }
        catch (Exception error)
        {
            var mapped = Map(error);
            return Encode(requestId, replyContext, mapped.Outcome, null, new { code = mapped.Code, message = mapped.Message });
        }
    }
    private static string Encode(string? requestId, string? contextId, TraceOperationResult outcome, object? data, object? error)
    {
        string text = JsonSerializer.Serialize(new { schema = ReplySchema, requestId, resourceId = ResourceId, contextId,
            outcome = outcome.ToString(), underlyingOutcome = "NotEvaluated", data, error }, Json);
        if (Utf8.GetByteCount(text) > 262144)
            return JsonSerializer.Serialize(new { schema = ReplySchema, requestId, resourceId = ResourceId, contextId,
                outcome = TraceOperationResult.ResourceLimit.ToString(), underlyingOutcome = "NotEvaluated", data = (object?)null,
                error = new { code = "ResponseLimit", message = "The complete response exceeds256KiB; no partial success is published." } }, Json);
        return CanonicalJson.Canonical(CanonicalJson.Parse(text, 262144));
    }
    public void Dispose()
    { lock (gate) { if (disposed) return; disposed = true; current = false; EndSession("Closed"); timer?.Dispose(); } }
}
