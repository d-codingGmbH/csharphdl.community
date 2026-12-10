using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using CSharpHDL.Eda;
using CSharpHDL.Protocol;
using CSharpHDL.Traces.Mixed;
using static CSharpHDL.Eda.ToolHost.SolverCouplingContract;

namespace CSharpHDL.Eda.ToolHost;

internal static class SolverIndexedTrace
{
    internal const string Profile = "ams-1-local-rc-indexed-v2";
    internal const string QuerySchema = "chdl.trace.mixed.indexed-window.v2";
    internal const string PublicationSchema = "chdl.trace.mixed.indexed-publication.v2";
    internal const int MaximumPageRecords = 256;
    internal const int MaximumPageBytes = 131072;
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private static readonly MixedSignalKey Driver = new("spice","driver"), Output = new("spice","out");
    private static readonly MixedSignalKey[] Digital = [new("hdl","DRIVE"), new("hdl","SENSE"), new("hdl","CONTROL")];
    internal static readonly string ProfileSha256 = CanonicalJson.Hash(Encode(new
    {
        profile=Profile, query=QuerySchema, source="RegisteredSolverOriginals",
        time="UInt64Femtoseconds", rawTime="DecimalSeconds", rawUnit="V", unit="uV",
        order=new[] { "Time", "SampleBeforeSettled", "Delta", "FrameOrdinal", "RawOrdinal" },
        index="LittleEndianUInt64TimeAndInt64ByteOffset",
        maximumPageRecords=MaximumPageRecords, maximumPageBytes=MaximumPageBytes
    }));

    private sealed record Manifest(string Schema,string PlanSha256,MixedOrigin Origin,string ProfileSha256,
        string FromFs,string ToFs,SolverCaptureIndex Capture,string ElectricalSha256,string DigitalSha256,
        IReadOnlyList<MixedSignal> Signals,IReadOnlyList<SolverDigitalOriginal> Digital,
        IReadOnlyList<SolverCrossing> Crossings,IReadOnlyList<SolverAcquisition>? DerivedAcquisitions);
    private sealed record Request(string Schema,string Profile,string ArtifactId,string FromTimeFs,string ToTimeFs,
        IReadOnlyList<MixedSignalKey> Signals,int PageRecords,int PageBytes,string? Cursor=null);
    private sealed record Point(MixedAddress Address,string Origin,string? Bits,MixedRational? OriginalValue,
        string? OriginalUnit,string? RawTimeSeconds,string? RawVoltageVolts);
    private sealed record Lane(MixedSignal Signal,int Frame,SolverDigitalOriginal[] Events);
    private readonly record struct Position(ulong Time,int Phase,int Delta,int Frame,int Ordinal);

    internal static SolverRunPublication Publish(string root,SolverRunPlan plan,SolverIteration observed,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var capture=observed.Indexed ?? throw EdaJobFiles.Error("SolverIndexCoverage");
        var signals=new List<MixedSignal>();
        if (plan.IncludeDriverTrace) signals.Add(Voltage(Driver,capture.DriverScale));
        signals.Add(Voltage(Output,capture.SenseScale));
        signals.AddRange(Digital.Select(key=>new MixedSignal(key,"digital",null,null,false,1,false,"Predicate")));
        var provenance=Encode(new Manifest("chdl.ams.solver-run.trace-provenance.v2",plan.PlanSha256,plan.Origin,ProfileSha256,
            Stamp(plan.Circuit.EpochFs),Stamp(plan.Circuit.EpochFs+plan.Circuit.StopFs),capture,observed.ElectricalSha256,
            observed.DigitalSha256,signals,observed.Digital,observed.Crossings,observed.Acquisitions));
        byte[] manifest=Bytes(provenance);
        EdaJobFiles.Atomic(Path.Combine(root,"trace-provenance.json"),manifest,MaximumProvenanceBytes);
        var publication=new MixedPublication(PublicationSchema,CanonicalJson.Hash(provenance),capture.IndexSha256,
            capture.IndexBytes,plan.Origin,ProfileSha256);
        return new(publication,EdaJobFiles.Hash(manifest));

        static MixedSignal Voltage(MixedSignalKey key,int scale) =>
            new(key,"voltage","uV",SolverRunTrace.Fraction(BigInteger.One,scale),true,null,null,null);
    }

    internal static JsonElement Query(string root,string planHash,SolverRunPublication publication,JsonElement raw,
        string requestFile,CancellationToken token)
    {
        var manifest=raw.Deserialize<Manifest>(Wire) ?? throw EdaJobFiles.Error("SolverIndexManifest");
        if (manifest.Schema!="chdl.ams.solver-run.trace-provenance.v2" || manifest.PlanSha256!=planHash ||
            manifest.Origin!=publication.Artifact.Origin || manifest.ProfileSha256!=ProfileSha256 ||
            CanonicalJson.Hash(raw)!=publication.Artifact.ArtifactId || manifest.Capture is not {Rows:>=2} capture ||
            capture.Rows>SolverLocalJobs.IndexedMaximumSteps || capture.Iteration is <1 or >5 ||
            capture.IndexBytes!=(long)capture.Rows*SolverOriginalTable.EntryBytes ||
            publication.Artifact.PayloadSha256!=capture.IndexSha256 || publication.Artifact.PayloadBytes!=capture.IndexBytes)
            throw EdaJobFiles.Error("SolverIndexManifest");
        var shape=Read(requestFile,MixedTraceWire.MaximumRequestBytes);
        var query=shape.Deserialize<Request>(Wire) ?? throw EdaJobFiles.Error("SolverQueryShape");
        if (query.Schema!=QuerySchema || query.Profile!=Profile) throw EdaJobFiles.Error("UnsupportedProfile");
        if (query.ArtifactId!=publication.Artifact.ArtifactId) throw EdaJobFiles.Error("SolverTraceStale");
        if (query.PageRecords is <1 or >MaximumPageRecords || query.PageBytes is <1 or >MaximumPageBytes ||
            query.Signals is null || query.Signals.Count is <1 or >5)
            throw EdaJobFiles.Error("SolverQueryBudget");
        ulong from=Time(query.FromTimeFs), to=Time(query.ToTimeFs);
        ulong spanFrom=Time(manifest.FromFs), spanTo=Time(manifest.ToFs);
        if (from>to) throw EdaJobFiles.Error("Window");
        if (to<spanFrom || from>spanTo) throw EdaJobFiles.Error("NotCaptured");
        if (query.Signals.Distinct().Count()!=query.Signals.Count ||
            query.Signals.Any(key=>!manifest.Signals.Any(signal=>signal.Key==key)))
            throw EdaJobFiles.Error("SignalIdentity");
        var lanes=manifest.Signals.Where(signal=>query.Signals.Contains(signal.Key)).Select(signal =>
            signal.Key.InstanceId=="spice" ? new Lane(signal,signal.Key==Driver?0:1,[]) :
                new Lane(signal,2,manifest.Digital.Where(row=>row.Signal==signal.Key.SignalId).ToArray())).ToArray();
        using var originals=OpenVerified(Path.Combine(root,WorkerPath(capture.Iteration,"spice"),"work","electrical.tsv"),
            SolverLocalJobs.IndexedStorageBytes,manifest.ElectricalSha256,token,"SolverCaptureChanged");
        using var digital=OpenVerified(Path.Combine(root,WorkerPath(capture.Iteration,"hdl"),"control","stdout.log"),
            65_536,manifest.DigitalSha256,token,"SolverCaptureChanged");
        using var index=OpenVerified(SolverOriginalTable.IndexFile(root,capture.Iteration),capture.IndexBytes,
            capture.IndexSha256,token,"SolverIndexChanged");
        if (originals.Length!=capture.RawBytes || index.Length!=capture.IndexBytes)
            throw EdaJobFiles.Error("SolverIndexCoverage");

        int LowerBound(Lane lane,ulong time,bool exclusive)
        {
            int low=0, high=lane.Frame==2?lane.Events.Length:capture.Rows;
            while(low<high)
            {
                int middle=low+(high-low)/2;
                ulong found=At(lane,middle);
                if (found<time || exclusive && found==time) low=middle+1;
                else high=middle;
            }
            return low;
        }
        ulong At(Lane lane,int offset) => lane.Frame==2?Time(lane.Events[offset].TimeFs):SolverOriginalTable.Entry(index,offset).Time;
        var start=lanes.Select(lane=>LowerBound(lane,from,false)).ToArray();
        var end=lanes.Select(lane=>LowerBound(lane,to,true)).ToArray();
        string binding=CanonicalJson.Hash(shape,"cursor");
        int[] offsets=query.Cursor is null?(int[])start.Clone():ParseCursor(query.Cursor,binding,start,end);
        var gaps=new List<MixedGap>();
        foreach(var lane in lanes)
        {
            string first=lane.Frame==2?(lane.Events.Length==0?manifest.ToFs:lane.Events[0].TimeFs):capture.FirstFs;
            if (Time(first)>spanFrom && Time(first)>from && spanFrom<=to)
                gaps.Add(new(lane.Signal.Key,manifest.FromFs,first));
        }
        bool complete=from>=spanFrom && to<=spanTo;
        int originalCount=end.Zip(start,(right,left)=>right-left).Sum();
        int remaining=end.Zip(offsets,(right,left)=>right-left).Sum();
        var points=new List<Point>(Math.Min(remaining,query.PageRecords));
        var pageOffsets=new List<int[]>(points.Capacity+1) { (int[])offsets.Clone() };
        var current=new (Position Sort,MixedAddress Address)?[lanes.Length];
        for (int lane=0;lane<lanes.Length;lane++) Load(lane);
        while(points.Count<query.PageRecords && points.Count<remaining)
        {
            token.ThrowIfCancellationRequested();
            int best=-1;
            for (int lane=0;lane<lanes.Length;lane++)
                if (current[lane] is {} candidate && (best<0 || Compare(candidate.Sort,current[best]!.Value.Sort)<0)) best=lane;
            var selected=lanes[best];
            var address=current[best]!.Value.Address;
            int ordinal=offsets[best];
            if (selected.Frame==2)
                points.Add(new(address,"Original",selected.Events[ordinal].Bits,null,null,null,null));
            else
            {
                var (_,offset)=SolverOriginalTable.Entry(index,ordinal);
                string[] columns=SolverOriginalTable.OriginalAt(originals,offset);
                string volts=columns[selected.Frame+1];
                var (mantissa,scale)=SolverRunTrace.ParseVoltage(volts);
                points.Add(new(address,"Original",null,SolverRunTrace.Fraction(mantissa,scale),"uV",columns[0],volts));
            }
            offsets[best]++;
            pageOffsets.Add((int[])offsets.Clone());
            Load(best);
        }

        JsonElement Reply(int count)
        {
            bool more=count<remaining;
            return Encode(new { schema="chdl.trace.mixed.indexed-result.v2",status=complete?"Succeeded":"Incomplete",
                profile=Profile,artifactId=query.ArtifactId,manifest.Origin,completeSelection=complete,pageComplete=true,
                fromTimeFs=query.FromTimeFs,toTimeFs=query.ToTimeFs,coverage=new { fromTimeFs=manifest.FromFs,toTimeFs=manifest.ToFs },
                originalCount,hasMore=more,nextCursor=more?Cursor(binding,pageOffsets[count]):null,
                signals=lanes.Select(item=>item.Signal),originals=points.Take(count),gaps,
                source=new { manifest.ElectricalSha256,manifest.DigitalSha256,capture.IndexSha256,publication.ProvenanceSha256 }
            });
        }
        int low=remaining==0?0:1, high=points.Count;
        var reply=Reply(low);
        if (Bytes(reply).Length>query.PageBytes) throw EdaJobFiles.Error("SolverQueryBudget");
        while(low<high)
        {
            token.ThrowIfCancellationRequested();
            int middle=(low+high+1)/2;
            var trial=Reply(middle);
            if (Bytes(trial).Length<=query.PageBytes) {low=middle;reply=trial;}
            else high=middle-1;
        }
        return Encode(new { schema="chdl.ams.solver-run.trace-result.v2",planSha256=planHash,publication.ProvenanceSha256,result=reply });

        void Load(int lane)
        {
            int ordinal=offsets[lane];
            current[lane]=null;
            if (ordinal>=end[lane]) return;
            var spec=lanes[lane];
            var row=spec.Frame==2?spec.Events[ordinal]:null;
            ulong time=At(spec,ordinal);
            string phase=row?.Phase??"Sample";
            int rawOrdinal=row?.Ordinal??ordinal;
            int delta=checked((int)(row?.Delta??0));
            current[lane]=(new(time,phase=="Sample"?0:1,delta,spec.Frame,rawOrdinal),
                new(spec.Signal.Key,Stamp(time),phase,delta,spec.Frame.ToString(Culture),rawOrdinal.ToString(Culture)));
        }
    }

    private static int Compare(Position a,Position b)
    {
        int result=a.Time.CompareTo(b.Time);
        if (result==0) result=a.Phase.CompareTo(b.Phase);
        if (result==0) result=a.Delta.CompareTo(b.Delta);
        if (result==0) result=a.Frame.CompareTo(b.Frame);
        return result==0?a.Ordinal.CompareTo(b.Ordinal):result;
    }

    private static ulong Time(string time) => ulong.TryParse(time,NumberStyles.None,Culture,out ulong value) && Stamp(value)==time
        ? value : throw EdaJobFiles.Error("SolverQueryTime");

    private static FileStream OpenVerified(string file,long maximum,string expected,CancellationToken token,string code)
    {
        var stream=EdaJobFiles.OpenBounded(file,maximum);
        try
        {
            if (EdaJobFiles.Hash(stream,maximum,token)!=expected) throw EdaJobFiles.Error(code);
            stream.Position=0;
            return stream;
        }
        catch {stream.Dispose();throw;}
    }

    private static string Cursor(string binding,int[] offsets) => binding+":"+string.Join(",",offsets.Select(offset=>offset.ToString(Culture)));

    private static int[] ParseCursor(string cursor,string binding,int[] bounds,int[] ends)
    {
        if (cursor.Length>128 || !cursor.StartsWith(binding+":",StringComparison.Ordinal))
            throw EdaJobFiles.Error("SolverCursor");
        string[] fields=cursor[(binding.Length+1)..].Split(',');
        if (fields.Length!=bounds.Length) throw EdaJobFiles.Error("SolverCursor");
        var offsets=new int[fields.Length];
        for(int i=0;i<fields.Length;i++)
            if (!int.TryParse(fields[i],NumberStyles.None,Culture,out offsets[i]) || offsets[i]<bounds[i] || offsets[i]>ends[i] ||
                offsets[i].ToString(Culture)!=fields[i])
                throw EdaJobFiles.Error("SolverCursor");
        return offsets;
    }
}
