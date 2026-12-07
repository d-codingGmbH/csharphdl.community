using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;
using static CSharpHDL.Runner.Clocked.ClockedWire;

namespace CSharpHDL.Runner.Clocked;

/// <summary>Actual current-source interpreter execution and owned exact domain/phase queries.</summary>
public sealed class ClockedLocalRunner(INativeCurrentModel host)
{
    private readonly INativeCurrentModel host = host ?? throw new ArgumentNullException(nameof(host));
    private sealed record OwnedRun(ClockedRunPlan Plan, ClockedDocument Archive, long Published, int Bytes);
    private readonly Dictionary<string, OwnedRun> runs = new(StringComparer.Ordinal);
    private int inFlight, retainedBytes;

    public ClockedRunPlan Prepare(CancellationToken token = default)
    {
        if (Interlocked.CompareExchange(ref inFlight, 1, 0) != 0) throw Error("OperationBusy", "One local operation is already running.", "ResourceLimit");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ClockedConsumerLimits.OperationMilliseconds);
        try { return PrepareCore(deadline.Token); }
        finally { Volatile.Write(ref inFlight, 0); }
    }

    private ClockedRunPlan PrepareCore(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var snapshot = host.Read(token);
        var model = RuntimeLoader.Load(snapshot.Descriptor, snapshot.Sources, new RuntimeLimits(maxWidth: 4096,
            maxModelElements: 65536, maxDepth: 64, maxCanonicalChars: 16777216, maxEvents: 8192,
            maxTimestamps: 4096, maxObservations: ClockedConsumerLimits.Frames, maxWork: 100000000), token);
        if (!IrProfile.IsM30(model.Model.Profile) || model.Model.ClockMetadata is null)
            throw Error("UnsupportedProfile", "This adapter requires the verified explicit M30 clock profile.", "Unsupported");
        if (model.Model.Storage.Count > ClockedConsumerLimits.Signals) throw Error("ModelLimit", "The scalar model exceeds the finite consumer storage envelope.", "ResourceLimit");
        if (model.Model.Sources.Count != snapshot.Sources.Count ||
            snapshot.CurrentContentHash != model.ContentHash || snapshot.CurrentConfigurationHash != model.Model.ConfigurationHash || snapshot.GeneratedBuffers.Count != 0)
            throw Error("StaleSource", "The actual current sources/configuration do not match the admitted scalar M30 model.", "Stale");
        var context = JsonSerializer.SerializeToElement(new
        {
            schema = "chdl.runner.m30.context.v1", profile = "m30-v1", modelId = model.ModelId, contentHash = model.ContentHash,
            configurationHash = model.Model.ConfigurationHash, sourceProducerFingerprint = snapshot.SourceProducerFingerprint,
            sourceGeneration = snapshot.Generation, implementationHash = NativeWire.ImplementationHash,
            sourceCatalogHash = CanonicalJson.Hash(JsonSerializer.SerializeToElement(snapshot.Sources.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new { path = p.Key, hash = p.Value.Hash, utf16Length = p.Value.Utf16Length }).ToArray()))
        });
        token.ThrowIfCancellationRequested(); return new(snapshot, model, context);
    }

    private ClockedRunPlan Current(string expected, CancellationToken token)
    {
        var plan = PrepareCore(token);
        if (plan.ContextIdentity != expected) throw Error("StaleContext", "The current source, configuration, domain or producer context changed.", "Stale");
        return plan;
    }

    public ClockedReply Execute(string json, CancellationToken token = default)
    {
        if (Interlocked.CompareExchange(ref inFlight, 1, 0) != 0)
            return new(Reply("unparsed", "run", "ResourceLimit", "OperationBusy", "One local operation is already running.", null, null, null));
        string requestId = "unparsed", operation = "run"; string? context = null, receipt = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ClockedConsumerLimits.OperationMilliseconds);
        try
        {
            deadline.Token.ThrowIfCancellationRequested(); Prune();
            // A well-formed bounded correlation ID survives a rejected payload.
            // Duplicate/malformed JSON cannot supply a trusted correlation field.
            var envelope = CanonicalJson.Parse(json, ClockedConsumerLimits.RequestBytes);
            if (envelope.ValueKind == JsonValueKind.Object && envelope.TryGetProperty("requestId", out var id) &&
                id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 and <= 128 } candidate && !candidate.Any(char.IsControl)) requestId = candidate;
            if (envelope.ValueKind == JsonValueKind.Object && envelope.TryGetProperty("operation", out var op) &&
                op.ValueKind == JsonValueKind.String && op.GetString() is "run" or "query" or "cleanup") operation = op.GetString()!;
            var request = ParseRequest(json).Data;
            requestId = Text(request, "requestId"); operation = Text(request, "operation"); context = Text(request, "contextIdentity");
            if (request.TryGetProperty("receiptId", out var found)) receipt = found.GetString();
            return operation switch
            {
                "run" => Run(request, Current(context, deadline.Token), deadline.Token),
                "query" => Query(request, Current(context, deadline.Token), deadline.Token),
                "cleanup" => Cleanup(request),
                _ => throw Error("Operation", "Unsupported M30 operation.", "Unsupported")
            };
        }
        catch (ClockedContractException e) { return new(Reply(requestId, operation, e.Outcome, e.Code, e.Message, context, receipt, null)); }
        catch (NativeContractException e) { return new(Reply(requestId, operation, e.Outcome.ToString(), e.Code, e.Message, context, receipt, null)); }
        catch (ProtocolContractException e) { return new(Reply(requestId, operation, "InvalidRequest", e.Code, e.Message, context, receipt, null)); }
        catch (InvalidIrException) { return new(Reply(requestId, operation, "Stale", "CurrentSourceRejected", "Current source revalidation rejected the model.", context, receipt, null)); }
        catch (OperationCanceledException)
        { return new(Reply(requestId, operation, token.IsCancellationRequested ? "Canceled" : "ResourceLimit", token.IsCancellationRequested ? "Canceled" : "Deadline", "The operation stopped before successful publication.", context, receipt, null)); }
        catch (RuntimeException e)
        {
            string outcome = e.Failure == RuntimeFailure.ResourceLimit ? "ResourceLimit" : e.Failure == RuntimeFailure.Canceled ? (token.IsCancellationRequested ? "Canceled" : "ResourceLimit") : "InvalidRequest";
            return new(Reply(requestId, operation, outcome, e.Diagnostic.Code, "Native admission or execution rejected the request.", context, receipt, null));
        }
        catch (Exception)
        { return new(Reply(requestId, operation, "Unavailable", "OperationFailed", "The local operation could not publish a validated result.", context, receipt, null)); }
        finally { Volatile.Write(ref inFlight, 0); }
    }

    private void Prune()
    {
        foreach (var pair in runs.ToArray())
            if (Stopwatch.GetElapsedTime(pair.Value.Published) >= TimeSpan.FromHours(24))
            { retainedBytes -= pair.Value.Bytes; runs.Remove(pair.Key); }
    }

    private ClockedReply Run(JsonElement request, ClockedRunPlan plan, CancellationToken token)
    {
        if (runs.Count >= ClockedConsumerLimits.RetainedRuns) throw Error("StoreLimit", "Release an owned run before starting another.", "ResourceLimit");
        var model = plan.Model;
        var seeds = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
        RuntimeValue Input(string id, string bits)
        {
            if (!model.Bindings.TryGetValue(id, out var binding) || binding.OwnerKind != RuntimeOwnerKind.ExternalInput)
                throw Error("InputOwnership", "An input must name an actual externally owned storage cell.");
            return new(binding.Storage.Type, bits, model.Limits, token);
        }
        foreach (var seed in request.GetProperty("inputSeeds").EnumerateArray())
        {
            token.ThrowIfCancellationRequested(); string id = Text(seed, "storageId");
            if (!seeds.TryAdd(id, Input(id, Text(seed, "bits")))) throw Error("DuplicateInput", "Input seeds must be unique.");
        }
        var events = new List<RuntimeInputEvent>();
        foreach (var item in request.GetProperty("events").EnumerateArray())
        {
            token.ThrowIfCancellationRequested(); string id = Text(item, "targetId");
            events.Add(new(Text(item, "id"), Time(item, "time"), id, Input(id, Text(item, "bits"))));
        }
        var ids = Ids(request, "signalIds", ClockedConsumerLimits.Signals, true).Order(StringComparer.Ordinal).ToArray();
        if (ids.Any(id => !model.Bindings.ContainsKey(id))) throw Error("SignalNotFound", "Capture requires actual model storage identities.", "NotFound");
        int maxFrames = Number(request, "maxFrames", 1, ClockedConsumerLimits.Frames), maxBytes = Number(request, "maxArchiveBytes", 1, ClockedConsumerLimits.ArchiveBytes);
        var frames = new List<object>(); int sampleCount = 0; long retainedBits = 0;
        void Capture(IEnumerable<RuntimeObservation> observations)
        {
            foreach (var frame in observations)
            {
                token.ThrowIfCancellationRequested();
                if (!frame.IsComplete || frames.Count >= maxFrames || ids.Length > ClockedConsumerLimits.Samples - sampleCount)
                    throw Error("CaptureLimit", "The complete native history exceeds the declared capture budget.", "ResourceLimit");
                var samples = frame.Samples.Where(s => Array.BinarySearch(ids, s.Storage.Id, StringComparer.Ordinal) >= 0).ToArray();
                if (samples.Length != ids.Length) throw Error("IncompleteCapture", "A requested logical value is absent from native observations.", "Incomplete");
                foreach (var sample in samples)
                {
                    retainedBits += sample.Value.Bits.Length;
                    if (retainedBits > maxBytes) throw Error("CaptureLimit", "The value payload exceeds the declared archive envelope.", "ResourceLimit");
                }
                frames.Add(new { ordinal = frames.Count, time = frame.Time.ToString(), delta = frame.Delta, phase = frame.Phase.ToString(), complete = frame.IsComplete,
                    activeDomainIds = frame.ActiveDomainIds, clockIds = frame.ClockIds,
                    samples = samples.Select(s => new { storageId = s.Storage.Id, width = s.Value.Type.Width, signed = s.Value.Type.Signed, domain = s.Value.Type.Domain.ToString(), bits = s.Value.Bits }).ToArray() });
                sampleCount += samples.Length;
            }
        }
        using (var session = model.CreateSession(events, seeds, token))
        {
            Capture(session.Start(token));
            while (session.PendingEventCount > 0) { token.ThrowIfCancellationRequested(); Capture(session.Advance(token)); }
            session.Complete();
            if (!session.ReadResult().IsSuccessful) throw Error("IncompleteRun", "Native completion is required before publishing an owned trace.", "Incomplete");
        }
        string receipt = Guid.NewGuid().ToString("D"), inputIdentity = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
        { inputSeeds = request.GetProperty("inputSeeds"), events = request.GetProperty("events") }));
        var archive = Archive(plan.ContextIdentity, receipt, inputIdentity, ids, frames, maxBytes);
        int bytes = Encoding.UTF8.GetByteCount(archive.Json);
        var reply = Reply(Text(request, "requestId"), "run", "Succeeded", null, null, plan.ContextIdentity, receipt,
            new { nativeCompletion = "Completed", goalEvaluated = false, goalSatisfied = (bool?)null, inputIdentity,
                archiveIdentity = archive.Identity, frameCount = frames.Count, signalCount = ids.Length, sourceGeneration = plan.Snapshot.Generation });
        _ = Current(plan.ContextIdentity, token); token.ThrowIfCancellationRequested();
        if (bytes > ClockedConsumerLimits.StoreBytes - retainedBytes) throw Error("StoreLimit", "The owned trace store is full.", "ResourceLimit");
        runs.Add(receipt, new(plan, archive, Stopwatch.GetTimestamp(), bytes)); retainedBytes += bytes;
        return new(reply, archive);
    }

    private OwnedRun Owned(JsonElement request)
    {
        if (!runs.TryGetValue(Text(request, "receiptId"), out var run)) throw Error("ForeignReceipt", "This runner does not own this live receipt.", "ForeignContext");
        if (Text(request, "contextIdentity") != run.Plan.ContextIdentity) throw Error("ForeignContext", "The receipt belongs to another exact context.", "ForeignContext");
        return run;
    }

    private ClockedReply Query(JsonElement request, ClockedRunPlan plan, CancellationToken token)
    {
        var run = Owned(request); var model = plan.Model; string instanceId = Text(request, "instanceId"), domainId = Text(request, "domainId"), clockId = Text(request, "clockId");
        var domain = model.ClockDomains.SingleOrDefault(d => d.Id == domainId) ?? throw Error("DomainNotFound", "The domain is absent from the exact current model.", "NotFound");
        var instance = model.Model.Instances.SingleOrDefault(i => i.Id == instanceId);
        if (instance is null || instance.Instance != domain.Instance || clockId != domain.ClockId)
            throw Error("ForeignDomain", "Instance, domain and canonical clock must identify the same realized domain.", "ForeignContext");
        var ids = Ids(request, "signalIds", ClockedConsumerLimits.QuerySignals, true);
        var domains = SignalDomains(model, token);
        foreach (string id in ids)
        {
            if (!model.Bindings.TryGetValue(id, out var binding) || binding.Storage.Instance != domain.Instance || !domains[binding.CanonicalId].Contains(domainId))
                throw Error("ForeignSignal", "The signal has no verified ownership/dependency in the selected instance/domain.", "ForeignContext");
        }
        var captured = run.Archive.Data.GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!).ToHashSet(StringComparer.Ordinal);
        if (ids.Any(id => !captured.Contains(id))) throw Error("SignalNotCaptured", "A requested signal was not captured by this owned run.", "NotFound");
        string time = Text(request, "time"), phase = Text(request, "phase"); int delta = request.GetProperty("delta").GetInt32();
        var matches = run.Archive.Data.GetProperty("frames").EnumerateArray().Where(frame => Text(frame, "time") == time && frame.GetProperty("delta").GetInt32() == delta && Text(frame, "phase") == phase).ToArray();
        if (matches.Length != 1) throw Error("PositionNotFound", "The exact time/delta/phase position is absent.", "NotFound");
        var frame = matches[0]; var selected = ids.ToHashSet(StringComparer.Ordinal);
        var response = Reply(Text(request, "requestId"), "query", "Succeeded", null, null, plan.ContextIdentity, Text(request, "receiptId"),
            new { instanceId, domainId, clockId, time, delta, phase,
                domainActive = frame.GetProperty("activeDomainIds").EnumerateArray().Any(id => id.GetString() == domainId),
                activeDomainIds = frame.GetProperty("activeDomainIds"), frameOrdinal = frame.GetProperty("ordinal").GetInt32(),
                values = frame.GetProperty("samples").EnumerateArray().Where(s => selected.Contains(Text(s, "storageId"))).ToArray() });
        if (Encoding.UTF8.GetByteCount(response.Json) > Number(request, "maxBytes", 1, ClockedConsumerLimits.ReplyBytes)) throw Error("ReplyLimit", "The complete selection exceeds its byte budget.", "ResourceLimit");
        _ = Current(plan.ContextIdentity, token); token.ThrowIfCancellationRequested(); return new(response);
    }

    private static Dictionary<string, HashSet<string>> SignalDomains(LoadedModel model, CancellationToken token)
    {
        var domains = model.Bindings.Values.Select(b => b.CanonicalId).Distinct(StringComparer.Ordinal).ToDictionary(id => id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in model.Bindings.Values)
            if (model.ProcessDomains.TryGetValue(binding.OwnerId, out var domainId)) { domains[binding.CanonicalId].Add(domainId); owned.Add(binding.CanonicalId); }
        foreach (var domain in model.ClockDomains)
        {
            foreach (var id in new[] { domain.ClockId, domain.ResetRequestId, domain.EffectiveResetId }.Concat(domain.ReleaseRegisters))
                domains[model.Bindings[id].CanonicalId].Add(domain.Id);
            owned.Add(model.Bindings[domain.EffectiveResetId].CanonicalId);
        }
        var dependencies = new List<(string From, string To)>();
        int work = 0;
        foreach (var process in model.Model.Processes.Where(p => p.Kind == IrProcessKind.Combinational))
        {
            var locals = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var outputs = new List<(string Target, string[] Expressions)>();
            void Statements(IEnumerable<IrStatement> statements, string[] guards)
            {
                foreach (var statement in statements)
                {
                    token.ThrowIfCancellationRequested();
                    if (statement.Kind == IrStatementKind.AssignLocal)
                    {
                        if (!locals.TryGetValue(statement.Target, out var values)) locals.Add(statement.Target, values = []);
                        values.Add(statement.Value); values.AddRange(guards);
                    }
                    else if (statement.Kind == IrStatementKind.Drive) outputs.Add((statement.Target, guards.Append(statement.Value).ToArray()));
                    else if (statement.Kind == IrStatementKind.If)
                    { var next = guards.Append(statement.Value).ToArray(); Statements(statement.WhenTrue, next); Statements(statement.WhenFalse, next); }
                }
            }
            Statements(process.Body, []);
            foreach (var output in outputs)
            {
                string to = model.Bindings[output.Target].CanonicalId;
                if (owned.Contains(to)) continue;
                var pending = new Stack<string>(output.Expressions); var seen = new HashSet<string>(StringComparer.Ordinal);
                var reads = new HashSet<string>(StringComparer.Ordinal);
                while (pending.TryPop(out var id))
                {
                    token.ThrowIfCancellationRequested();
                    if (++work > 1000000) throw Error("QueryWork", "Domain-dependency analysis exceeds its finite work budget.", "ResourceLimit");
                    if (!seen.Add(id)) continue;
                    if (locals.TryGetValue(id, out var values)) { foreach (string value in values) pending.Push(value); continue; }
                    var expression = model.Expressions[id];
                    if (expression.Op is IrOp.Read or IrOp.Q) reads.Add(model.Bindings[expression.Target].CanonicalId);
                    else if (expression.Op == IrOp.Local) pending.Push(expression.Target);
                    foreach (string argument in expression.Arguments) pending.Push(argument);
                }
                foreach (string from in reads)
                {
                    if (dependencies.Count >= 65536) throw Error("QueryWork", "Domain-dependency edges exceed their finite budget.", "ResourceLimit");
                    dependencies.Add((from, to));
                }
            }
        }
        // Each addition is monotone; at most 512 cells *64 domain identities.
        bool changed;
        do
        {
            changed = false;
            foreach (var edge in dependencies)
            {
                token.ThrowIfCancellationRequested();
                if (++work > 1000000) throw Error("QueryWork", "Domain-dependency analysis exceeds its finite work budget.", "ResourceLimit");
                int before = domains[edge.To].Count; domains[edge.To].UnionWith(domains[edge.From]); changed |= before != domains[edge.To].Count;
            }
        } while (changed);
        return domains;
    }

    private ClockedReply Cleanup(JsonElement request)
    {
        var run = Owned(request); string receipt = Text(request, "receiptId");
        runs.Remove(receipt); retainedBytes -= run.Bytes;
        return new(Reply(Text(request, "requestId"), "cleanup", "Succeeded", null, null, run.Plan.ContextIdentity, receipt, new { released = true }));
    }
}
