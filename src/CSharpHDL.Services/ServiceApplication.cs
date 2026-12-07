using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed record ServiceSourceBinding(string SourceId, string InstanceId, string SignalId, TraceSourceSpan Span);
public sealed record ServiceResult(object? Data, TraceOperationResult Outcome = TraceOperationResult.Succeeded,
    string? Continuation = null, string UnderlyingOutcome = "NotEvaluated");
public delegate ServiceResult ServiceHandler(ServiceRequest request, ServiceContext context, CancellationToken cancellation);

/// <summary>Host-owned registration. Wire contexts alone never authorize access or execution.</summary>
public sealed class ServiceResource
{
    public ServiceResource(ServiceContext context, IReadOnlyDictionary<string, ServiceHandler> handlers,
        Func<ServiceContext>? current = null, IEnumerable<ServiceSourceBinding>? sources = null,
        Func<ServiceContext, CancellationToken, object>? projectView = null,
        Func<CancellationToken, ServiceContext>? currentWithCancellation = null)
    {
        Context = ServiceWire.ParseContext(ServiceWire.ContextJson(context));
        Handlers = new Dictionary<string, ServiceHandler>(handlers, StringComparer.Ordinal);
        Current = current;
        CurrentWithCancellation = currentWithCancellation;
        ServiceWire.Require(current == null || currentWithCancellation == null, "ProviderConfiguration", "Select one current-context provider.");
        Sources = (sources ?? []).ToArray();
        ProjectView = projectView;
        var builtIn = new[] { "project.resolve", "source.resolve" };
        ServiceWire.Require(Context.Capabilities.All(c => builtIn.Contains(c) || Handlers.ContainsKey(c)) &&
            Handlers.Keys.All(c => Context.Capabilities.Contains(c) && !builtIn.Contains(c) &&
                c is not ("capabilities" or "project.list")), "Capability", "Advertise only registered operations.");
        foreach (var binding in Sources)
            ServiceWire.Require(binding.Span != null, "SourceBinding", "A trusted source span is required.");
    }
    public ServiceContext Context { get; }
    internal IReadOnlyDictionary<string, ServiceHandler> Handlers { get; }
    internal Func<ServiceContext>? Current { get; }
    internal Func<CancellationToken, ServiceContext>? CurrentWithCancellation { get; }
    internal IReadOnlyList<ServiceSourceBinding> Sources { get; }
    internal Func<ServiceContext, CancellationToken, object>? ProjectView { get; }
}

/// <summary>Transport-neutral dispatch; discovery reads registrations without calling providers.</summary>
public sealed class ServiceApplication
{
    private readonly Dictionary<string, ServiceResource> resources = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Serialization = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public void Register(ServiceResource resource, bool replace = false)
    {
        if (replace) { resources[resource.Context.Identity.ResourceId] = resource; return; }
        ServiceWire.Require(resources.TryAdd(resource.Context.Identity.ResourceId, resource),
            "DuplicateResource", "Resource already registered.");
    }
    public string Dispatch(string json, CancellationToken cancellation = default)
    {
        string? requestId = null, resourceId = null, contextId = null;
        int maxBytes = 262144;
        try
        {
            var request = ServiceWire.ParseRequest(json); requestId = request.RequestId; resourceId = request.ResourceId;
            cancellation.ThrowIfCancellationRequested();
            ServiceResult result;
            if (request.Operation is "capabilities" or "project.list")
            {
                ServiceWire.Require(request.ResourceId == "host" && request.ExpectedContextId == null,
                    "DiscoveryContext", "Passive discovery uses the host resource without an expected context.");
                result = new(new { resources = resources.Values.OrderBy(r => r.Context.Identity.ResourceId, StringComparer.Ordinal)
                    .Select(r => new { contextId = r.Context.ContextId, context = JsonDocument.Parse(ServiceWire.ContextJson(r.Context)).RootElement.Clone() }).ToArray() });
            }
            else
            {
                ServiceWire.Require(resources.TryGetValue(request.ResourceId, out var resource),
                    "UnknownResource", "Resource is not registered.");
                var registered = resource!; maxBytes = registered.Context.Limits.MaxResponseBytes;
                ServiceWire.Require(Encoding.UTF8.GetByteCount(json) <= registered.Context.Limits.MaxRequestBytes,
                    "RequestLimit", "Request exceeds registered resource limit.", TraceOperationResult.ResourceLimit);
                ServiceWire.Require(registered.Context.Capabilities.Contains(request.Operation),
                    "UnavailableCapability", "Operation is unavailable for this resource.", TraceOperationResult.Unsupported);
                var refreshed = registered.CurrentWithCancellation?.Invoke(cancellation) ?? registered.Current?.Invoke();
                var context = refreshed == null ? registered.Context : ServiceWire.ParseContext(ServiceWire.ContextJson(refreshed));
                contextId = context.ContextId;
                ServiceWire.Require(context.Identity.ResourceId == registered.Context.Identity.ResourceId &&
                    context.Identity.ProjectId == registered.Context.Identity.ProjectId,
                    "ResourceChanged", "Current provider changed registered resource identity.");
                ServiceWire.Require(context.Capabilities.SequenceEqual(registered.Context.Capabilities) &&
                    context.Limits == registered.Context.Limits && context.SourceMode == registered.Context.SourceMode,
                    "RegistrationChanged", "Capabilities, limits or source mode changed; the host must replace the registration.", TraceOperationResult.Stale);
                ServiceWire.Require(request.Operation == "project.resolve" && request.ExpectedContextId == null ||
                    request.ExpectedContextId == contextId, "StaleContext", "Resolve the current exact context before using this operation.", TraceOperationResult.Stale);
                if (request.Operation == "project.resolve") result = new(new { context = JsonDocument.Parse(ServiceWire.ContextJson(context)).RootElement.Clone(),
                    project = registered.ProjectView?.Invoke(context, cancellation) });
                else if (request.Operation == "source.resolve")
                {
                    var p = request.Parameters;
                    var binding = registered.Sources.SingleOrDefault(s => s.SourceId == p.GetProperty("sourceId").GetString() &&
                        s.InstanceId == p.GetProperty("instanceId").GetString() && s.SignalId == p.GetProperty("signalId").GetString());
                    ServiceWire.Require(context.Identity.SourceCatalogHash == registered.Context.Identity.SourceCatalogHash &&
                        context.Identity.SourceHash == registered.Context.Identity.SourceHash &&
                        context.Identity.GeometryHash == registered.Context.Identity.GeometryHash &&
                        binding != null && binding.Span.Hash == p.GetProperty("sourceHash").GetString() &&
                        context.Identity.SourceGeneration == p.GetProperty("sourceGeneration").GetString() &&
                        context.SourceMode == p.GetProperty("mode").GetString(), "StaleSource", "Source, generation, mode and exact instance must match the registered binding.", TraceOperationResult.Stale);
                    result = new(binding);
                }
                else
                {
                    if (request.Operation == "trace.window")
                    {
                        var p = request.Parameters;
                        ServiceWire.Require(p.GetProperty("limit").GetInt32() <= context.Limits.MaxRecords &&
                            p.GetProperty("signalIds").GetArrayLength() <= context.Limits.MaxSignals,
                            "WindowLimit", "Window exceeds resource limits.", TraceOperationResult.ResourceLimit);
                    }
                    result = registered.Handlers[request.Operation](request, context, cancellation);
                }
                cancellation.ThrowIfCancellationRequested();
            }
            return Encode(new { schema = "chdl.services.reply.v1", requestId, resourceId, contextId,
                outcome = result.Outcome.ToString(), result.UnderlyingOutcome, result.Data, result.Continuation, error = (object?)null }, maxBytes);
        }
        catch (OperationCanceledException) { return Failure("Canceled", TraceOperationResult.Canceled, "Request canceled."); }
        catch (ServiceContractException error) { return Failure(error.Code, error.Outcome, error.Message); }
        catch (TraceContractException error) { return Failure(error.Code, error.Outcome, error.Message); }
        catch (IOException) { return Failure("ResourceUnavailable", TraceOperationResult.Unavailable, "Configured owned resource is unavailable."); }
        catch (UnauthorizedAccessException) { return Failure("ResourceUnavailable", TraceOperationResult.Unavailable, "Configured owned resource is unavailable."); }

        string Failure(string code, TraceOperationResult outcome, string message) => Encode(new
        { schema = "chdl.services.reply.v1", requestId, resourceId, contextId, outcome = outcome.ToString(),
            underlyingOutcome = "NotEvaluated", data = (object?)null, continuation = (string?)null, error = new { code, message } }, 262144);
    }
    private static string Encode(object value, int maxBytes)
    {
        string json = JsonSerializer.Serialize(value, Serialization);
        ServiceWire.Require(Encoding.UTF8.GetByteCount(json) <= maxBytes, "ResponseLimit", "Reply exceeds the resource limit.", TraceOperationResult.ResourceLimit);
        return CanonicalJson.Canonical(CanonicalJson.Parse(json, maxBytes));
    }
}
