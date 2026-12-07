using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner;
using CSharpHDL.Runner.Models;
using CSharpHDL.Runtime;

namespace CSharpHDL.Traces.Capture;

/// <summary>One exact mapping for the actual producer and owned original adapter; data only, never an authority/importer.</summary>
public static class NativeTraceData
{
    public static JsonElement Identity(Guid owner, RunnerRequest request, RunnerInvocationIds ids, string inputIdentity, string checkPlanIdentity,
        string descriptorFrontend, string sdk, string runtime, string architecture, string nativeSourceMode, string producerIdentity, JsonElement policy)
    {
        var c = request.Data.GetProperty("expectedContext");
        string? originRun = request.Data.TryGetProperty("originRunId", out var parent) ? parent.GetString() : null;
        string? originAttempt = ids.OriginAttemptId?.ToString("D");
        if ((originRun is null) != (originAttempt is null)) throw new TraceContractException("OriginIdentity", "Complete original parent linkage required.", TraceOperationResult.Incomplete);
        string arch = architecture switch { "Arm64" => "arm64", "X64" => "x64", _ => throw new TraceContractException("Architecture", "Selected native trace architecture unavailable.", TraceOperationResult.Unsupported) };
        return CanonicalJson.Parse(JsonSerializer.Serialize(new
        {
            resourceId = "repository", ownerId = owner.ToString("D"), runId = ids.RunId.ToString("D"), attemptId = ids.AttemptId.ToString("D"), originRunId = originRun, originAttemptId = originAttempt,
            caseId = c.GetProperty("caseId"), requestIdentity = request.Identity, inputIdentity, modelId = c.GetProperty("modelId"), contentHash = c.GetProperty("contentHash"),
            nativeSchema = c.GetProperty("nativeSchema"), nativeDigest = c.GetProperty("nativeDigest"), semantics = c.GetProperty("semantics"), irProfile = c.GetProperty("irProfile"),
            descriptorFrontend, compilerProfile = "m02-r0", runnerImplementationHash = c.GetProperty("implementationHash"), traceImplementationHash = producerIdentity,
            sourceCatalogHash = c.GetProperty("sourceCatalogHash"), checkSpecHash = c.GetProperty("checkSpecHash"), checkPlanIdentity, goalHash = c.GetProperty("goalHash"),
            parameters = request.Parameters, seed = request.Seed, generator = request.Data.GetProperty("generator"), runnerLimitsIdentity = request.Limits.Identity,
            traceCapturePolicyHash = CanonicalJson.Hash(policy), traceSchemaVersion = 1, traceProfile = TraceWire.Profile, sdk, runtime,
            testPlatformProfile = c.GetProperty("testPlatformProfile"), buildInputFingerprint = RunnerModelData.InputFingerprint, architecture = arch, nativeSourceMode
        }));
    }

    public static TraceDocument Map(JsonElement identity, RuntimeModelIdentity native, IReadOnlyList<IrStorage> storage, IReadOnlyDictionary<string, RuntimeBinding> bindings)
    {
        if (storage.Count is < 1 or > 256 || native.Instances.Count > 256 || native.Sources.Count is < 1 or > 16) throw new TraceContractException("MapLimit", "Actual model map exceeds finite trace policy.", TraceOperationResult.ResourceLimit);
        var files = native.Sources.ToDictionary(s => s.Path, StringComparer.Ordinal);
        object Span(IrSource source)
        {
            if (!files.TryGetValue(source.Path, out var file) || file.Hash != source.Hash) throw new TraceContractException("SourceIdentity", "Actual native declaration is outside admitted catalog.", TraceOperationResult.ForeignContext);
            return new { path = source.Path, hash = source.Hash, sourceUtf16Length = file.Utf16Length, start = source.Start, length = source.Length };
        }
        var instances = native.Instances.ToDictionary(i => i.Instance, StringComparer.Ordinal);
        return TraceWire.Create(new
        {
            schema = "chdl.trace.map.v1", identity,
            sources = native.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path = s.Path, hash = s.Hash, utf16Length = s.Utf16Length }).ToArray(),
            instances = native.Instances.OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => new { instanceId = i.Id, path = i.Instance, declaration = i.Key, source = Span(i.Source) }).ToArray(),
            signals = storage.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => new
            {
                storageId = s.Id, instanceId = instances[s.Instance].Id, instancePath = s.Instance, key = s.Key, canonicalCellId = bindings[s.Id].CanonicalId,
                type = new { width = s.Type.Width, signed = s.Type.Signed, domain = s.Type.Domain.ToString() }, source = Span(s.Source), ownerKind = bindings[s.Id].OwnerKind.ToString(), ownerId = bindings[s.Id].OwnerId
            }).ToArray()
        });
    }
}
