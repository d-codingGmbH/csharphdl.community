using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;

namespace CSharpHDL.Services.Projects;

public sealed partial class ProjectCatalog
{
    private const int LivePageSize=32, LiveHistoryPageSize=16, LiveSliceObservations=8192, LiveSliceMilliseconds=250;
    private const int LiveScheduleBytes=536_870_912, LiveScheduleLineBytes=262_144;
    private const int LiveCaptureBits=131_072, LiveReplyBits=8192, LivePreviewBits=4096, LivePreviewSignalBits=128;
    private sealed record LiveBitSlice(int BitOffset,int Width)
    {
        internal string Read(RuntimeValue value) => value.Bits.Substring(value.Type.Width-BitOffset-Width,Width);
    }
    private sealed record SustainedRegistration(string SchedulePath,string ScheduleSha256,long Bytes,DateTime Modified,
        Dictionary<string,RuntimeBinding> Inputs,string[] HistoryIds,int RecordCapacity);
    private SustainedRegistration? sustainedLive;
    private Dictionary<string,LiveSignal>? liveCatalog;

    private void InitializeSustainedLive(ProjectPlan plan,LiveOptions selected)
    {
        Need(options.SdkProject && selected.ProfilePath==null && selected.Build==null && selected.TimeOffset=="0",
            "LiveConfiguration","Sustained registration requires the admitted SDK project and its own schedule.");
        liveOracleFile=ProjectFiles.WorkspacePath(options.WorkspaceRoot,selected.OraclePath);
        byte[] raw=ProjectFiles.Read(liveOracleFile,65536);
        liveOracleHash=ProjectFiles.HashBytes(raw);
        var registration=CanonicalJson.Parse(raw,65536);
        Closed(registration,"schema","clock","seeds","historySignals","historyRecords","schedulePath","scheduleSha256");
        Need(LiveText(registration,"schema")=="chdl.services.live-registration.v2","LiveProfile","Select the sustained live registration schema.");
        actualRootClockId=plan.Model.ClockId ?? throw ServiceWire.Error("LiveClock","The admitted project requires a canonical root clock.",TraceOperationResult.Unavailable);
        nativeContextIdentity=plan.ContextIdentity;
        nativeMapIdentity=plan.MapIdentity;
        liveModel=plan.Model;
        var all=plan.Map.GetProperty("signals").EnumerateArray().Where(row=>liveModel.Bindings.ContainsKey(row.GetProperty("storageId").GetString()!))
            .Select(row=>new LiveSignal(row.GetProperty("instancePath").GetString()+"."+row.GetProperty("key").GetString()!.Split('.')[^1],row.Clone()))
            .OrderBy(item=>item.Label,StringComparer.Ordinal).ToArray();
        liveCatalog=all.ToDictionary(item=>item.Map.GetProperty("storageId").GetString()!,StringComparer.Ordinal);
        var named=all.ToDictionary(item=>item.Label,item=>liveModel.Bindings[item.Map.GetProperty("storageId").GetString()!],StringComparer.Ordinal);
        var inputs=named.Where(item=>item.Value.OwnerKind==RuntimeOwnerKind.ExternalInput && item.Value.Storage.Instance==liveModel.Model.Root)
            .ToDictionary(item=>item.Key,item=>item.Value,StringComparer.Ordinal);
        Need(inputs.Count is >=1 and <=64 && inputs.TryGetValue(LiveText(registration,"clock"),out var clock) &&
            clock.CanonicalId==actualRootClockId,"LiveClock","The schedule must bind the actual canonical root clock.");
        liveClockStorage=inputs[LiveText(registration,"clock")].Storage.Id;
        var seeds=registration.GetProperty("seeds");
        Need(seeds.ValueKind==JsonValueKind.Object && seeds.EnumerateObject().Count()==inputs.Count,"LiveInput","Supply a seed for each real root input.");
        liveSeeds=seeds.EnumerateObject().ToDictionary(item=>
        {
            Need(inputs.ContainsKey(item.Name),"LiveInput","Unknown addressed input.");
            return inputs[item.Name].Storage.Id;
        },item=>LiveBits(inputs[item.Name],item.Value),StringComparer.Ordinal);
        string[] history=registration.GetProperty("historySignals").EnumerateArray()
            .Select(name=>
            {
                string? label=name.ValueKind==JsonValueKind.String?name.GetString():null;
                Need(label!=null && named.ContainsKey(label),"LiveSignals","Select concrete named signals in the admitted model.");
                return named[label!].Storage.Id;
            }).ToArray();
        Need(history.Length is >=1 and <=64 && history.Distinct(StringComparer.Ordinal).Count()==history.Length &&
            history.Contains(liveClockStorage),"LiveSignals","Capture up to 64 distinct channels including the root clock.");
        int width=CheckLiveBits(history,LiveCaptureBits);
        int requested=LiveInt(registration,"historyRecords",64,8192);
        // Keep the existing narrow capacity and at least 64 complete samples for a wide capture.
        int capacity=Math.Min(requested,Math.Max(2_097_152/width,64));
        string schedule=ProjectFiles.WorkspacePath(options.WorkspaceRoot,LiveText(registration,"schedulePath"));
        string hash=LiveText(registration,"scheduleSha256");
        var file=new FileInfo(schedule);
        Need(file.Exists && file.Length>0 && file.Length<=LiveScheduleBytes &&
            ProjectFiles.Hash(schedule,LiveScheduleBytes)==hash,"LiveScheduleIdentity","The trusted schedule must match its exact byte identity.",TraceOperationResult.Stale);
        sustainedLive=new(schedule,hash,file.Length,file.LastWriteTimeUtc,inputs,history,capacity);
        liveSignals=history.Take(LivePageSize).Select(id=>liveCatalog[id]).ToArray();
        liveDomain="m26-single-root/"+actualRootClockId;
        liveRuntimeHash=ProjectFiles.Hash(typeof(RuntimeSession).Assembly.Location);
        liveContext=JsonSerializer.SerializeToElement(new
        {
            schema="chdl.services.live-context.v2",resourceId=LiveResourceId,owner=liveOwner,baseContextId=Context.ContextId,
            nativeContextIdentity,nativeMapIdentity,modelId=liveModel.ModelId,sourceGeneration=Context.Identity.SourceGeneration,
            snapshot.CurrentContentHash,snapshot.CurrentConfigurationHash,snapshot.SourceProducerFingerprint,
            runtimeAssemblyHash=liveRuntimeHash,oracleHash=liveOracleHash,scheduleSha256=hash,historyRecords=capacity,
            limits=new { requestBytes=65536,replyBytes=262144,signals=LivePageSize,signalCount=all.Length,
                historyPageRecords=LiveHistoryPageSize,passiveSignals=all.Length,continueObservations=LiveSliceObservations,
                continueMilliseconds=LiveSliceMilliseconds,leaseMilliseconds=30000,captureBits=LiveCaptureBits,
                replyBits=LiveReplyBits,previewBits=LivePreviewBits,previewSignalBits=LivePreviewSignalBits }
        },Json);
        liveContextId=CanonicalJson.Hash(liveContext);
    }

    private static RuntimeValue LiveBits(RuntimeBinding binding,JsonElement value)
    {
        Need(value.ValueKind==JsonValueKind.String && value.GetString()!.Length==binding.Storage.Type.Width,
            "LiveInput","Bits must have the exact concrete input width.");
        return new(binding.Storage.Type,value.GetString()!);
    }

    private static int LiveInt(JsonElement row,string name,int minimum,int maximum)
    {
        var value=row.GetProperty(name);
        Need(value.ValueKind==JsonValueKind.Number && value.TryGetInt32(out int n) && n>=minimum && n<=maximum,
            "LiveLimit","A bounded integer parameter is required.");
        return value.GetInt32();
    }
    private static ulong LiveOrdinal(JsonElement row,string name)
    {
        string value=LiveText(row,name);
        Need(ulong.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out ulong ordinal) && Ordinal(ordinal)==value,
            "LiveOrdinal","A canonical unsigned decimal observation ordinal is required.");
        return ordinal;
    }
    private static string Ordinal(ulong value)=>value.ToString(CultureInfo.InvariantCulture);

    private int LiveWidth(string id) => liveModel!.Bindings[id].Storage.Type.Width;

    private int CheckLiveBits(IEnumerable<string> selected,int maximum,IReadOnlyDictionary<string,LiveBitSlice>? slices=null)
    {
        long bits=selected.Sum(id=>(long)(slices?.GetValueOrDefault(id)?.Width??LiveWidth(id)));
        Need(bits<=maximum,"LiveSignalBits","The selected scalar payload exceeds its bit allowance.",TraceOperationResult.ResourceLimit);
        return (int)bits;
    }

    private static LiveBitSlice ReadLiveSlice(JsonElement row,int signalWidth)
    {
        int offset=LiveInt(row,"bitOffset",0,signalWidth-1);
        int width=LiveInt(row,"width",1,Math.Min(signalWidth-offset,LiveReplyBits));
        return new(offset,width);
    }

    private Dictionary<string,LiveBitSlice>? ReadLiveSlices(JsonElement parameters,string[] selected)
    {
        if (sustainedLive is null) return null;
        var slices=new Dictionary<string,LiveBitSlice>(StringComparer.Ordinal);
        if (parameters.TryGetProperty("slices",out var rows))
        {
            Need(rows.ValueKind==JsonValueKind.Array && rows.GetArrayLength() is >=1 &&
                rows.GetArrayLength()<=selected.Length,"LiveSlices","Supply at most one slice for each selected signal.");
            foreach (var row in rows.EnumerateArray())
            {
                Closed(row,"signalId","bitOffset","width");
                string id=LiveText(row,"signalId");
                Need(selected.Contains(id,StringComparer.Ordinal) && slices.TryAdd(id,ReadLiveSlice(row,LiveWidth(id))),
                    "LiveSlices","Each slice must address a distinct selected signal.");
            }
        }
        CheckLiveBits(selected,LiveReplyBits,slices);
        return slices;
    }

    private Dictionary<string,LiveBitSlice>? DefaultLiveSlices()
    {
        if (sustainedLive is null) return null;
        var ids=liveSignals.Select(signal=>signal.Map.GetProperty("storageId").GetString()!).ToArray();
        return ids.Sum(LiveWidth)<=LivePreviewBits ? null : ids.Where(id=>LiveWidth(id)>LivePreviewSignalBits)
            .ToDictionary(id=>id,_=>new LiveBitSlice(0,LivePreviewSignalBits),StringComparer.Ordinal);
    }

    private static object LiveValue(RuntimeValue value,LiveBitSlice? slice) => slice is null ? Value(value) :
        new { fullWidth=value.Type.Width,slice.BitOffset,slice.Width,signed=value.Type.Signed,
            domain=value.Type.Domain.ToString(),bits=slice.Read(value) };

    private void ClosedLiveProjection(JsonElement parameters,params string[] fields)
    {
        Closed(parameters,sustainedLive is not null && parameters.TryGetProperty("slices",out _) ? [..fields,"slices"] : fields);
    }

    private void CheckSustainedSchedule(SustainedRegistration registration)
    {
        TraceFileBoundary.RejectLinks(registration.SchedulePath);
        var file=new FileInfo(registration.SchedulePath);
        Need(file.Exists && file.Length==registration.Bytes && file.LastWriteTimeUtc==registration.Modified,
            "StaleLiveSchedule","The registered input schedule changed.",TraceOperationResult.Stale);
    }

    private sealed class SustainedInput(SustainedRegistration registration) : IDisposable
    {
        private readonly FileStream file=File.OpenRead(registration.SchedulePath);
        private readonly byte[] buffer=new byte[32768], line=new byte[LiveScheduleLineBytes];
        private int offset,length;
        private ulong ordinal;
        private RuntimeTime? previous;
        private bool eof;
        internal bool Queue(RuntimeSession native,CancellationToken token)
        {
            if (eof) return false;
            var bytes=Next(token);
            if (bytes.IsEmpty) {eof=true;return false;}
            var row=CanonicalJson.Parse(bytes,LiveScheduleLineBytes);
            Closed(row,"timeFs","values");
            string stamp=LiveText(row,"timeFs");
            RuntimeTime time=RuntimeTime.Parse(stamp);
            Need(time.ToString()==stamp && time.CompareTo(previous??new RuntimeTime(0))>0,"LiveScheduleOrder",
                "The schedule requires strictly increasing positive timestamps.");
            var values=row.GetProperty("values");
            Need(values.ValueKind==JsonValueKind.Object && values.EnumerateObject().Count() is >=1 and <=64,
                "LiveInput","Each timestamp requires at least one typed input assignment.");
            string prefix="live-input/"+Ordinal(ordinal)+"/";
            var events=new List<RuntimeInputEvent>();
            foreach (var item in values.EnumerateObject())
            {
                Need(registration.Inputs.TryGetValue(item.Name,out var binding),"LiveInput","The schedule names an unknown root input.");
                events.Add(new(prefix+Ordinal((ulong)events.Count),time,binding!.Storage.Id,LiveBits(binding,item.Value)));
            }
            native.ScheduleFuture(events,token);
            ordinal++;
            previous=time;
            return true;
        }

        private ReadOnlyMemory<byte> Next(CancellationToken token)
        {
            int used=0;
            while(true)
            {
                token.ThrowIfCancellationRequested();
                if (offset==length)
                {
                    offset=0;
                    length=file.Read(buffer);
                    if (length==0)
                    {
                        Need(used==0,"LiveScheduleIncomplete","The final stimulus requires a complete newline-terminated record.");
                        return default;
                    }
                }
                var remainder=buffer.AsSpan(offset,length-offset);
                int end=remainder.IndexOf((byte)'\n');
                int take=end<0?remainder.Length:end;
                Need(take<=line.Length-used-1,"LiveScheduleLine","A stimulus record exceeds its byte allowance.",TraceOperationResult.ResourceLimit);
                remainder[..take].CopyTo(line.AsSpan(used));
                used+=take;
                offset+=take;
                if (end<0) continue;
                offset++;
                Need(used>0,"LiveScheduleLine","Empty timestamp records are not allowed.");
                return line.AsMemory(0,used);
            }
        }
        public void Dispose()=>file.Dispose();
    }

    private sealed class LiveHistory(int capacity)
    {
        private readonly RuntimeIndexedHistory history = new(capacity);
        internal ulong Count => history.Count;
        internal ulong First => history.First;
        internal RuntimeObservation Entry(ulong ordinal) => history.Entry(ordinal);
        internal void Commit(IReadOnlyList<RuntimeObservation> episode) => history.Commit(episode);
        internal object Coverage(int pending)=>new { schema="chdl.services.live-coverage.v2",committed=Ordinal(Count),
            firstRetained=Ordinal(First),evicted=Ordinal(First),retained=(int)(Count-First),pending,capacity=history.Capacity };
    }

    private bool PrepareLiveEvent(LiveOwned current,CancellationToken token) =>
        current.Native.State!=RuntimeSessionState.Ready || current.Native.PendingEventCount>0 ||
        current.Input?.Queue(current.Native,token)==true;

    private RuntimeObservation AdvanceOwnedLive(LiveOwned current,CancellationToken token)
    {
        var point=current.Native.AdvanceObservation(token);
        current.Version++;
        RememberLive(current,point);
        if (point.Phase==RuntimePhase.Settled && current.History is not null)
            current.History.Commit(current.Native.Observations);
        return point;
    }

    private RuntimeObservation ReadOwnedLive(LiveOwned owned,CancellationToken token,string[]? requested=null) =>
        owned.History is null ? owned.Native.ReadLiveSnapshot(token) :
        owned.Native.ReadLiveSignals(requested??liveSignals.Select(signal=>signal.Map.GetProperty("storageId").GetString()!).ToArray(),token);

    private static JsonElement AppendLive(object shape,string name,object value)
    {
        var fields=JsonSerializer.SerializeToElement(shape,Json).EnumerateObject()
            .ToDictionary(field=>field.Name,field=>field.Value,StringComparer.Ordinal);
        fields.Add(name,JsonSerializer.SerializeToElement(value,Json));
        return JsonSerializer.SerializeToElement(fields,Json);
    }

    private object LiveSignalPage(JsonElement parameters,CancellationToken token)
    {
        Closed(parameters,"offset","take");
        CheckLiveCurrent(token);
        var signals=liveCatalog!.Values;
        int offset=LiveInt(parameters,"offset",0,signals.Count),take=LiveInt(parameters,"take",1,LivePageSize);
        return new { schema="chdl.services.live-signals.v2",offset,total=signals.Count,
            nextOffset=offset+take<signals.Count?(int?)(offset+take):null,
            signals=signals.Skip(offset).Take(take).Select(signal=>SignalData(signal,null)),
            historySignalIds=sustainedLive!.HistoryIds };
    }

    private object LiveHistoryPage(LiveOwned owned,JsonElement parameters,CancellationToken token)
    {
        ClosedLiveProjection(parameters,"sessionId","expectedVersion","fromOrdinal","take","signalIds");
        var history=owned.History!;
        ulong from=LiveOrdinal(parameters,"fromOrdinal");
        int take=LiveInt(parameters,"take",1,LiveHistoryPageSize);
        string[] selected=ReadLiveSignalIds(parameters);
        var slices=ReadLiveSlices(parameters,selected);
        var captured=sustainedLive!.HistoryIds;
        string[] omitted=selected.Where(id=>!captured.Contains(id,StringComparer.Ordinal)).ToArray();
        var rows=new List<object>();
        ulong start=Math.Max(history.First,from),next=start;
        for (;next<history.Count && rows.Count<take;next++)
        {
            token.ThrowIfCancellationRequested();
            var point=history.Entry(next);
            var samples=point.Samples.Where(sample=>selected.Contains(sample.Storage.Id,StringComparer.Ordinal))
                .Select(sample=>new { signalId=sample.Storage.Id,value=LiveValue(sample.Value,slices?.GetValueOrDefault(sample.Storage.Id)) }).ToArray();
            rows.Add(new { ordinal=Ordinal(next),time=point.Time.ToString(),phase=point.Phase.ToString(),
                absoluteDelta=point.Delta,observationComplete=true,signals=samples });
        }
        string status=from<history.First?"Evicted":from>history.Count?"NotCommitted":omitted.Length!=0?"Omitted":"Succeeded";
        return new { schema="chdl.services.live-history.v2",sessionId=owned.Id,version=Ordinal(owned.Version),status,
            fromOrdinal=Ordinal(from),nextOrdinal=next<history.Count?Ordinal(next):null,omittedSignalIds=omitted,
            coverage=history.Coverage(owned.Native.State==RuntimeSessionState.Paused?owned.Native.Observations.Count:0),rows };
    }

    private string[] ReadLiveSignalIds(JsonElement parameters)
    {
        var ids=parameters.GetProperty("signalIds");
        Need(ids.ValueKind==JsonValueKind.Array && ids.GetArrayLength() is >=1 and <=LivePageSize &&
            ids.EnumerateArray().All(item=>item.ValueKind==JsonValueKind.String),"LiveSignals","Select a bounded page of concrete signal IDs.");
        var selected=ids.EnumerateArray().Select(id=>id.GetString()!).ToArray();
        Need(selected.Distinct(StringComparer.Ordinal).Count()==selected.Length &&
            selected.All(id=>liveCatalog?.ContainsKey(id)??liveSignals.Any(row=>row.Map.GetProperty("storageId").GetString()==id)),
            "UnknownLiveSignal","Signal is not registered in the current live model.");
        return selected;
    }

    private static bool SliceAvailable(LiveOwned owned,int steps,Stopwatch elapsed) =>
        owned.History is null?steps<1024:steps<LiveSliceObservations && elapsed.ElapsedMilliseconds<LiveSliceMilliseconds;

    private static void RenewSustained(LiveOwned current)
    {
        if (current.History is null) return;
        current.Heartbeat=current.Age.ElapsedMilliseconds;
        current.Stop.CancelAfter(30000);
    }
}
