using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;

namespace CSharpHDL.Traces;

public static class TraceVcdProfile
{
    public const string Id="m07-vcd-settled-final-fs-v1";
    public static string Name(string component)
    {
        if(component.Length is <1 or >128||component.Any(c=>c<'!'||c>'~'||c=='\\'))throw Error("VcdName","VCD components must be bounded printable non-whitespace ASCII without backslash.");
        return Regex.IsMatch(component,"^[A-Za-z_][A-Za-z0-9_$]*$",RegexOptions.CultureInvariant)?component:"\\"+component;
    }
    public static string Code(int ordinal)
    {
        if(ordinal is <0 or >255)throw Error("VcdSignals","VCD signal ordinal exceeds the finite profile.");
        string code="";do{code=(char)(33+ordinal%94)+code;ordinal=ordinal/94-1;}while(ordinal>=0);return code;
    }
    public static long Ticks(TraceTime time,int scaleFs)
    {
        if(scaleFs is not (1 or 10))throw Error("VcdScale","Only the qualified 1/10 fs scales are supported.");
        if(time.Femtoseconds%(uint)scaleFs!=0)throw Error("VcdPrecision","Selected native physical time is not exactly divisible by the VCD scale.");
        UInt128 ticks=time.Femtoseconds/(uint)scaleFs;if(ticks>long.MaxValue)throw Error("VcdRange","Selected native time exceeds the qualified reader's exact integer range.");return (long)ticks;
    }
    private static TraceContractException Error(string code,string text)=>new(code,text,TraceOperationResult.Unsupported);
}

internal sealed record TraceVcdDraft(byte[] Bytes,TraceDocument Sidecar);
internal static class TraceVcdEncoder
{
    internal static TraceVcdDraft Encode(TraceOwnedSnapshot snapshot,JsonElement options,int maxBytes,int maxWork,CancellationToken token)
    {
        var clock=Stopwatch.StartNew();long work=0;
        void Charge(long count=1){token.ThrowIfCancellationRequested();if(clock.ElapsedMilliseconds>=5000||count>maxWork-work)throw Error("ExportBudget","VCD scan/encoding exhausted its finite work/time envelope.",TraceOperationResult.ResourceLimit);work+=count;}
        var archive=snapshot.Archive.Data;var capture=archive.GetProperty("capture");var policy=snapshot.Manifest.Data.GetProperty("capturePolicy");
        if(capture.GetProperty("state").GetString()=="NotCaptured")throw Error("NotCaptured","Original native history was not captured.",TraceOperationResult.NotCaptured);
        var capturedPhases=policy.GetProperty("phases").EnumerateArray().Select(p=>p.GetString()!).ToHashSet(StringComparer.Ordinal);
        if(capturedPhases.Count>0&&(!capturedPhases.Contains("StartupSettled")||!capturedPhases.Contains("Settled")))throw Error("VcdPhasesNotCaptured","The settled-final profile requires captured StartupSettled and Settled observations.",TraceOperationResult.NotCaptured);
        bool nativeComplete=capture.GetProperty("historyComplete").GetBoolean();bool partial=options.GetProperty("allowPartial").GetBoolean();int scale=options.GetProperty("scaleFs").GetInt32();
        UInt128 from=TraceTime.Parse(options.GetProperty("fromTime").GetString()!).Femtoseconds,to=TraceTime.Parse(options.GetProperty("toTime").GetString()!).Femtoseconds;
        bool coverage=capture.GetProperty("nativeFromTime").ValueKind==JsonValueKind.String&&from>=TraceTime.Parse(capture.GetProperty("nativeFromTime").GetString()!).Femtoseconds&&to<=TraceTime.Parse(capture.GetProperty("nativeToTime").GetString()!).Femtoseconds;
        bool complete=nativeComplete&&coverage;
        if(!complete&&!partial)throw Error("PartialExport","Incomplete native capture/window requires explicit allowPartial.",TraceOperationResult.Incomplete);
        var map=snapshot.Map.Data.GetProperty("signals").EnumerateArray().ToDictionary(s=>s.GetProperty("storageId").GetString()!,StringComparer.Ordinal);
        var ids=options.GetProperty("signalIds").EnumerateArray().Select(v=>v.GetString()!).Order(StringComparer.Ordinal).ToArray();
        var recorded=capture.GetProperty("signalIds").EnumerateArray().Select(v=>v.GetString()!).ToHashSet(StringComparer.Ordinal);
        if(ids.Any(id=>!map.ContainsKey(id)))throw Error("SignalNotFound","Selected native storage does not exist.",TraceOperationResult.NotFound);
        if(ids.Any(id=>!recorded.Contains(id)))throw Error("SignalNotCaptured","Selected native storage was not captured.",TraceOperationResult.NotCaptured);
        var signals=ids.Select(id=>map[id]).ToArray();
        string[] Path(JsonElement signal)=>signal.GetProperty("instancePath").GetString()!.Split('/').Append(signal.GetProperty("key").GetString()!.Split('.')[^1]).ToArray();
        var paths=signals.ToDictionary(s=>s.GetProperty("storageId").GetString()!,Path,StringComparer.Ordinal);
        if(paths.Values.Select(p=>string.Join('/',p)).Distinct(StringComparer.Ordinal).Count()!=signals.Length)throw Error("VcdDuplicateName","Distinct native signals would have the same qualified VCD path.",TraceOperationResult.Unsupported);
        foreach(var signal in signals)
        {
            Charge();int width=signal.GetProperty("type").GetProperty("width").GetInt32();if(width is <1 or >4096)throw Error("VcdWidth","Selected width exceeds the qualified VCD profile.",TraceOperationResult.Unsupported);
            var path=paths[signal.GetProperty("storageId").GetString()!];if(path.Length>17)throw Error("VcdScopeDepth","Selected hierarchy exceeds the qualified scope depth.",TraceOperationResult.Unsupported);foreach(string component in path)_=TraceVcdProfile.Name(component);
        }
        var codes=ids.Select((id,i)=>(id,code:TraceVcdProfile.Code(i))).ToDictionary(p=>p.id,p=>p.code,StringComparer.Ordinal);
        var frames=archive.GetProperty("frames").EnumerateArray().ToArray();var last=new SortedDictionary<UInt128,JsonElement>();
        foreach(var frame in frames)
        {
            Charge();var time=TraceTime.Parse(frame.GetProperty("time").GetString()!);if(time.Femtoseconds<from||time.Femtoseconds>to)continue;
            // Validate all selected-window native times, not only the frames that survive projection.
            _=TraceVcdProfile.Ticks(time,scale);
            if(frame.GetProperty("isComplete").GetBoolean()&&frame.GetProperty("phase").GetString() is "StartupSettled" or "Settled")last[time.Femtoseconds]=frame;
        }
        if(last.Count==0)throw Error("VcdNoFrame","No complete qualified settled frame exists in the selected window.",TraceOperationResult.NotFound);
        var text=new StringBuilder();int bytes=0;
        void Line(string line){Charge(line.Length+1);if(line.Length+1>maxBytes-bytes)throw Error("VcdOutputBytes","Complete VCD output exceeds its finite byte budget.",TraceOperationResult.ResourceLimit);text.Append(line).Append('\n');bytes+=line.Length+1;}
        Line("$version CSharpHDL M07 native trace export $end");Line("$timescale "+scale.ToString(CultureInfo.InvariantCulture)+" fs $end");string[] scope=[];
        foreach(var signal in signals.OrderBy(s=>string.Join('/',paths[s.GetProperty("storageId").GetString()!]),StringComparer.Ordinal))
        {
            string id=signal.GetProperty("storageId").GetString()!;var path=paths[id];var next=path[..^1];int shared=0;while(shared<Math.Min(scope.Length,next.Length)&&scope[shared]==next[shared])shared++;
            for(int i=shared;i<scope.Length;i++)Line("$upscope $end");for(int i=shared;i<next.Length;i++)Line("$scope module "+TraceVcdProfile.Name(next[i])+" $end");scope=next;
            Line("$var wire "+signal.GetProperty("type").GetProperty("width").GetInt32().ToString(CultureInfo.InvariantCulture)+" "+codes[id]+" "+TraceVcdProfile.Name(path[^1])+" $end");
        }
        foreach(var _ in scope)Line("$upscope $end");Line("$enddefinitions $end");bool first=true;
        foreach(var pair in last)
        {
            Charge();var frame=pair.Value;Line("#"+TraceVcdProfile.Ticks(new(pair.Key),scale).ToString(CultureInfo.InvariantCulture));if(first)Line("$dumpvars");
            var values=frame.GetProperty("samples").EnumerateArray().ToDictionary(s=>s.GetProperty("storageId").GetString()!,StringComparer.Ordinal);
            foreach(string id in ids)
            {
                Charge();if(!values.TryGetValue(id,out var sample))throw Error("VcdMissingSample","Selected settled frame lacks a selected whole native value.",TraceOperationResult.Incomplete);
                var value=sample.GetProperty("value");int width=value.GetProperty("width").GetInt32();string bits=value.GetProperty("bits").GetString()!;Charge(width);
                if(width!=map[id].GetProperty("type").GetProperty("width").GetInt32()||bits.Length!=width||bits.Any(c=>c is not ('0' or '1' or 'X' or 'Z')))throw Error("VcdValue","Native value/type changed before VCD encoding.",TraceOperationResult.IntegrityMismatch);
                bits=bits.ToLowerInvariant();Line((width==1?bits:"b"+bits+" ")+codes[id]);
            }
            if(first)Line("$end");first=false;
        }
        byte[] output=Encoding.ASCII.GetBytes(text.ToString());var selected=last.Values.Select(f=>new {frameOrdinal=f.GetProperty("frameOrdinal"),time=f.GetProperty("time"),delta=f.GetProperty("delta"),phase=f.GetProperty("phase")}).ToArray();var chosen=last.Values.Select(f=>f.GetProperty("frameOrdinal").GetInt32()).ToHashSet();
        string hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(output)).ToLowerInvariant();
        var sidecar=TraceWire.Create(new {schema="chdl.trace.export.v1",identity=snapshot.Origin.Identity,receiptId=snapshot.Receipt.Identity,options,operationResult=complete?"Succeeded":"Incomplete",nativeCaptureComplete=nativeComplete,projectionComplete=complete,nativeLossless=false,sourceFrameCount=frames.Length,selectedFrames=selected,
            omittedFrameOrdinals=frames.Select(f=>f.GetProperty("frameOrdinal").GetInt32()).Where(i=>!chosen.Contains(i)).ToArray(),signals=ids.Select(id=>new {storageId=id,vcdCode=codes[id],vcdPath=paths[id]}).ToArray(),file=new {kind="vcd",id=hash,sha256=hash,byteLength=output.Length},
            sourceMode=snapshot.SourceMode.ToString(),nativeSignals=signals,sourceInstanceMap=snapshot.Manifest.Data.GetProperty("sourceInstanceMap"),nativeArchive=snapshot.Manifest.Data.GetProperty("nativeArchive"),
            omittedDimensions=new[]{"native same-time phase/delta sequence except final complete settled frame","startup observations superseded by deliberate same-time settled state","source/sign/alias semantics require the identity-bound native map/sidecar","native frames outside the explicit selected window"}});
        Charge(Encoding.UTF8.GetByteCount(sidecar.Json));return new(output,sidecar);
    }
    private static TraceContractException Error(string code,string text,TraceOperationResult outcome)=>new(code,text,outcome);
}
