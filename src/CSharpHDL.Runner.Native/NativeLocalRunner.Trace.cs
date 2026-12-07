using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Runner.Native;

public sealed partial class NativeLocalRunner
{
    private sealed record QueryRecord(int FrameOrdinal, int SampleOrdinal, JsonElement Data);

    private NativeReply Query(JsonElement request, ConsumerBudget budget)
    {
        var entry = Owned(request, budget);
        var plan = Current(Text(request, "contextIdentity"), budget);
        if (entry.Map.Identity != plan.Map.Identity) throw Error("StaleMap", "The independently current source map differs from the owned run.", TraceOperationResult.Stale);
        var capture = entry.Archive.Data.GetProperty("capture");
        if (Text(capture, "state") != "Complete") throw Error("IncompleteHistory", "Complete-only queries require complete retained native history.", TraceOperationResult.Incomplete);
        var ids = request.GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!).ToArray();
        var selected = new HashSet<string>(ids, StringComparer.Ordinal);
        var map = entry.Map.Data.GetProperty("signals").EnumerateArray().ToDictionary(s => Text(s, "storageId"), StringComparer.Ordinal);
        var captured = new HashSet<string>(entry.Archive.Data.GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!), StringComparer.Ordinal);
        foreach (var id in ids)
        {
            budget.Check();
            if (!map.ContainsKey(id)) throw Error("SignalNotFound", "A requested signal is absent from the actual map.", TraceOperationResult.NotFound);
            if (!captured.Contains(id)) throw Error("SignalNotCaptured", "A requested signal was not selected for this actual run.", TraceOperationResult.NotCaptured);
        }
        var from = TraceTime.Parse(Text(request, "fromTime")); var to = TraceTime.Parse(Text(request, "toTime"));
        var nativeFrom = TraceTime.Parse(Text(capture, "nativeFromTime")); var nativeTo = TraceTime.Parse(Text(capture, "nativeToTime"));
        if (from.CompareTo(nativeFrom) < 0 || to.CompareTo(nativeTo) > 0)
            throw Error("WindowNotCaptured", "The complete requested window lies outside the actual native observation coverage.", TraceOperationResult.NotCaptured);
        int maxRecords = request.GetProperty("maxRecords").GetInt32(), maxBytes = request.GetProperty("maxBytes").GetInt32();
        var prior = new Dictionary<string, QueryRecord>(StringComparer.Ordinal);
        var records = new List<QueryRecord>();
        foreach (var frame in entry.Archive.Data.GetProperty("frames").EnumerateArray())
        {
            budget.Check(); var time = TraceTime.Parse(Text(frame, "time"));
            if (time.CompareTo(to) > 0) break;
            foreach (var sample in frame.GetProperty("samples").EnumerateArray())
            {
                budget.Check(); string id = Text(sample, "storageId");
                if (!selected.Contains(id)) continue;
                budget.Check(Text(sample.GetProperty("value"), "bits").Length);
                bool carried = time.CompareTo(from) < 0;
                var record = new QueryRecord(frame.GetProperty("frameOrdinal").GetInt32(), sample.GetProperty("sampleOrdinal").GetInt32(),
                    JsonSerializer.SerializeToElement(new
                    {
                        storageId = id, role = carried ? "CarriedIn" : "InWindow",
                        position = new { frameOrdinal = frame.GetProperty("frameOrdinal").GetInt32(), sampleOrdinal = sample.GetProperty("sampleOrdinal").GetInt32(),
                            time = Text(frame, "time"), delta = frame.GetProperty("delta").GetInt32(), phase = Text(frame, "phase"), isComplete = frame.GetProperty("isComplete").GetBoolean() },
                        value = sample.GetProperty("value")
                    }));
                if (carried) prior[id] = record;
                else
                {
                    if (records.Count >= maxRecords) throw Error("QueryRecordLimit", "The complete selection exceeds its record cap; no page was returned.", TraceOperationResult.ResourceLimit);
                    records.Add(record);
                }
            }
        }
        if (prior.Count > maxRecords - records.Count) throw Error("QueryRecordLimit", "Carried-in records and in-window history exceed the complete selection cap.", TraceOperationResult.ResourceLimit);
        budget.Check(prior.Count + records.Count);
        records.AddRange(prior.Values);
        records.Sort((a, b) => a.FrameOrdinal != b.FrameOrdinal ? a.FrameOrdinal.CompareTo(b.FrameOrdinal) : a.SampleOrdinal.CompareTo(b.SampleOrdinal));
        var reply = Response("query", TraceOperationResult.Succeeded, null, null, plan.ContextIdentity,
            Text(entry.Receipt.Data, "receiptId"), Text(entry.Receipt.Data, "runId"),
            signals: ids.Order(StringComparer.Ordinal).Select(id => map[id]).ToArray(), records: records.Select(r => r.Data).ToArray(),
            coverage: new { selectionComplete = true, requestedFromTime = from.ToString(), requestedToTime = to.ToString(),
                returnedFromTime = records.Count == 0 ? null : Text(records[0].Data.GetProperty("position"), "time"),
                returnedToTime = records.Count == 0 ? null : Text(records[^1].Data.GetProperty("position"), "time"),
                noPriorSignalIds = ids.Where(id => !prior.ContainsKey(id)).Order(StringComparer.Ordinal).ToArray() }, capture: capture);
        int bytes = Bytes(reply); budget.Check(bytes);
        if (bytes > maxBytes) throw Error("QueryByteLimit", "The complete selection exceeds its response byte cap; no page was returned.", TraceOperationResult.ResourceLimit);
        Recheck(plan, budget);
        return new(reply,backendEvidence:ResponseEvidence(entry,request,reply,budget));
    }

    private NativeReply Navigate(JsonElement request, ConsumerBudget budget)
    {
        var entry = Owned(request, budget);
        var plan = Current(Text(request, "contextIdentity"), budget);
        if (entry.Map.Identity != plan.Map.Identity) throw Error("StaleMap", "The current origin map differs from the owned run.", TraceOperationResult.Stale);
        string instanceId = Text(request, "instanceId"), targetId = Text(request, "targetId"), kind = Text(request, "targetKind");
        var instance = plan.Model.Model.Instances.FirstOrDefault(i => i.Id == instanceId);
        if (instance is null) throw Error("InstanceNotFound", "Navigation requires an actual selected instance.", TraceOperationResult.NotFound);
        var metadata = plan.Model.Model.Metadata!;
        IrSource source; string sourceRole="Original"; IReadOnlyList<string> contextIds; IReadOnlyList<string> bindingIds;
        if (kind == "context")
        {
            // Array and process-loop contexts live on actual storage/body origins;
            // structural contexts also live on the actual instance origin. The
            // verified map supplies exact ownership for every kind, without paths.
            JsonElement witness = default; int witnessDepth = int.MaxValue; string? witnessId = null;
            foreach (var candidate in plan.Map.Data.GetProperty("origins").EnumerateArray())
            {
                int depth = candidate.GetProperty("contextIds").GetArrayLength(); budget.Check(depth + 1L);
                if (Text(candidate, "instanceId") != instanceId || !candidate.GetProperty("contextIds").EnumerateArray().Any(c => c.GetString() == targetId)) continue;
                string id = Text(candidate, "elementId");
                if (depth < witnessDepth || depth == witnessDepth && StringComparer.Ordinal.Compare(id, witnessId) < 0)
                { witness = candidate; witnessDepth = depth; witnessId = id; }
            }
            if (witness.ValueKind == JsonValueKind.Undefined)
                throw Error("ForeignOrigin", "No actual origin owned by this selected instance contains the requested context.", TraceOperationResult.ForeignContext);
            var context = metadata.Origins.Contexts.Single(c => c.Id == targetId);
            source = metadata.Origins.Constructs.Single(c => c.Id == context.ConstructId).Source;
            var witnessOrigin = metadata.Origins.Elements.Single(o => o.ElementId == Text(witness, "elementId"));
            contextIds = witnessOrigin.ContextIds;
            budget.Check(witnessOrigin.BindingIds.Count + context.BindingIds.Count);
            bindingIds = witnessOrigin.BindingIds.Concat(context.BindingIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }
        else if (kind is "element" or "generated")
        {
            var row = plan.Map.Data.GetProperty("origins").EnumerateArray().FirstOrDefault(o => Text(o, "elementId") == targetId);
            if (row.ValueKind == JsonValueKind.Undefined) throw Error("OriginNotFound", "The requested element has no exact current origin.", TraceOperationResult.NotFound);
            if (Text(row, "instanceId") != instanceId) throw Error("ForeignOrigin", "The element belongs to another actual instance.", TraceOperationResult.ForeignContext);
            var origin = metadata.Origins.Elements.Single(o => o.ElementId == targetId);
            source = origin.Source; contextIds = origin.ContextIds; bindingIds = origin.BindingIds;
            var artifacts=plan.Model.Model.RegisterMetadata.Artifacts;
            var artifact=artifacts.FirstOrDefault(a=>a.Id==targetId);
            var associations=artifacts.SelectMany(a=>a.Spans.Select(s=>(Artifact:a,Span:s))).Where(p=>p.Span.ElementId==targetId).ToArray();
            if(kind=="generated")
            {
                if(artifact is not null){source=new IrSource(artifact.RelativePath,artifact.Sha256,0,artifact.Utf8Content.Length,artifact.Key);sourceRole=artifact.Role;}
                else if(associations.Length!=0){source=associations[0].Span.GeneratedSource;sourceRole=associations[0].Artifact.Role;}
                else throw Error("GeneratedOriginNotFound","No actual derived source exists for this target.",TraceOperationResult.NotFound);
            }
            else if(associations.Length!=0)source=associations[0].Span.DeclarationSource;
        }
        else throw Error("NavigationKind", "Navigation requires an explicit element, structural-context or generated target.");
        if (!plan.Snapshot.Buffers.TryGetValue(source.Path, out var buffer) || !plan.Snapshot.BufferSources.TryGetValue(source.Path, out var file) || file.Hash != source.Hash ||
            source.Start < 0 || source.Length < 0 || source.Start > buffer.Length || source.Length > buffer.Length - source.Start)
            throw Error("StaleSource", "The exact current buffer span is unavailable.", TraceOperationResult.Stale);
        budget.Check(source.Length + contextIds.Count + bindingIds.Count);
        string expectedText = buffer.Substring(source.Start, source.Length);
        Recheck(plan, budget); budget.Check();
        var selected = host.Select(plan.Snapshot, kind, targetId, instanceId, source, budget.Token);
        Recheck(plan, budget);
        if (selected.TargetKind != kind || selected.TargetId != targetId || selected.InstanceId != instanceId || selected.Path != source.Path ||
            selected.SourceHash != source.Hash || selected.Start != source.Start || selected.Length != source.Length || selected.SelectedText != expectedText || selected.Generation != plan.Snapshot.Generation)
            throw Error("SelectionReadback", "The actual host selection did not read back the exact admitted target/span/text/generation.", TraceOperationResult.Stale);
        int excerptLength = Math.Min(selected.SelectedText.Length, NativeConsumerLimits.SourceExcerptUtf16);
        if (excerptLength > 0 && excerptLength < selected.SelectedText.Length && char.IsHighSurrogate(selected.SelectedText[excerptLength - 1]) && char.IsLowSurrogate(selected.SelectedText[excerptLength])) excerptLength--;
        var excerpt = selected.SelectedText.Substring(0, excerptLength);
        var reply = NativeWire.Create(new
        {
            schema = "chdl.trace.context.v4", operationResult = "Succeeded", code = (string?)null, message = (string?)null,
            contextIdentity = plan.ContextIdentity, receiptId = Text(entry.Receipt.Data, "receiptId"), runId = Text(entry.Receipt.Data, "runId"),
            instanceId, targetKind = kind, targetId, sourceRole,
            source = new { path = source.Path, hash = source.Hash, sourceUtf16Length = file.Utf16Length, start = source.Start, length = source.Length, declaration = source.Declaration },
            contextIds, bindingIds, selection = new { selectedTextHash = IrIdentity.Hash(selected.SelectedText), excerpt,
                excerptComplete = selected.SelectedText.Length <= NativeConsumerLimits.SourceExcerptUtf16, generation = selected.Generation }
        });
        budget.Check(Bytes(reply));
        Recheck(plan, budget);
        return new(reply,backendEvidence:ResponseEvidence(entry,request,reply,budget));
    }

    private static NativeBackendEvidence ResponseEvidence(OwnedRun entry,JsonElement request,NativeDocument reply,ConsumerBudget budget)
    {
        budget.Check();
        var evidence=entry.BackendEvidence.ForResponse(request,reply);
        int bytes=System.Text.Encoding.UTF8.GetByteCount(evidence.Json);
        if(bytes>NativeConsumerLimits.ReceiptBytes)throw Error("BackendEvidenceLimit","Response execution evidence exceeds its separate finite cap.",TraceOperationResult.ResourceLimit);
        budget.Check(bytes);
        return evidence;
    }
}
