using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Comparison;

namespace CSharpHDL.Verilog.Comparison;

internal static class VerilogHarness
{
    internal static string Create(VerilogNativeOrigin origin,JsonElement limits,CancellationToken token,string? runId=null)
    {
        var input=origin.Model;int L(string key)=>limits.GetProperty(key).GetInt32();
        if(origin.Checks.Count>L("maxObservationRecords")||origin.Checks.Count>L("maxChecks"))throw VerilogNativeOrigin.Error("SampleBudget","Mandatory checks exceed the complete selected sample cap.",VerilogStatus.ResourceLimit);
        var captured=origin.CapturedInputs;var events=captured.GetProperty("events").EnumerateArray().ToArray();var batches=events.GroupBy(e=>e.GetProperty("time").GetString()!).OrderBy(g=>VerilogTime.Parse(g.Key)).ToArray();
        if(events.Length>L("maxInputEvents")||batches.Length>L("maxInputBatches"))throw VerilogNativeOrigin.Error("InputBudget","Captured complete input closure exceeds the selected cap.",VerilogStatus.ResourceLimit);
        UInt128 max=VerilogTime.Parse(limits.GetProperty("maxPhysicalTimeFs").GetString()!).Femtoseconds;
        foreach(string time in batches.Select(g=>g.Key).Concat(origin.Checks.Select(c=>c.Time)))if(VerilogTime.Parse(time).Femtoseconds>max||VerilogTime.Parse(time).Femtoseconds>(UInt128)long.MaxValue)throw VerilogNativeOrigin.Error("ForeignTime","Captured/check time is outside the exact selected integer-femtosecond profile.",VerilogStatus.UnsupportedComparison);
        var text=new StringBuilder("`timescale 1fs/1fs\n`default_nettype none\nmodule chdl_m08_tb;\n");
        void Add(string line){token.ThrowIfCancellationRequested();if(line.Length+text.Length>L("maxToolInputBytes"))throw VerilogNativeOrigin.Error("HarnessBytes","Complete trusted harness exceeds its selected finite byte cap.",VerilogStatus.ResourceLimit);text.AppendLine(line);}
        var ports=input.Plan.Storage.Values.Where(s=>s.Port==VerilogPortDirection.Input).OrderBy(s=>s.Original.Id,StringComparer.Ordinal).ToArray();
        foreach(var p in ports)Add("reg "+(p.Original.Type.Signed?"signed ":"")+"["+(p.Original.Type.Width-1).ToString(CultureInfo.InvariantCulture)+":0] i_"+p.Original.Id+";");
        Add(input.Plan.ModuleName+" dut("+string.Join(", ",ports.Select(p=>"."+p.Name+"(i_"+p.Original.Id+")"))+");");Add("initial begin");Add("#0;");
        void Drive(JsonElement item)
        {
            string id=item.GetProperty("targetId").GetString()!;var p=input.Plan.Storage[id];var v=VerilogValue.FromJson(item.GetProperty("value"));if(p.Port!=VerilogPortDirection.Input||p.IsAlias||!v.Type.Equals(p.Original.Type))throw VerilogNativeOrigin.Error("HarnessInput","Captured typed input differs from admitted external root ownership.",VerilogStatus.ForeignContext);
            Add("i_"+id+" = "+v.Width.ToString(CultureInfo.InvariantCulture)+(v.Signed?"'sb":"'b")+v.Bits.ToLowerInvariant()+";");
        }
        foreach(var seed in captured.GetProperty("initialInputs").EnumerateArray())Drive(seed);Add("#0;");
        var checksByPosition=origin.Checks.Select((check,index)=>(check,index))
            .ToLookup(item=>(item.check.Time,item.check.Phase));
        string marker=runId is null?"":runId+"|";
        var emitted=new HashSet<int>();void Sample(string time,string phase,bool immediate)
        {
            foreach(var (c,i) in checksByPosition[(time,phase)]){if(!emitted.Add(i))throw VerilogNativeOrigin.Error("DuplicateObservation","Mandatory observation would be sampled twice.",VerilogStatus.InvalidResult);Add((immediate?"$display":"$strobe")+"(\"CHDL|"+marker+i.ToString(CultureInfo.InvariantCulture)+"|%0d|"+phase+"|%b\", $time, dut."+input.Plan.Storage[c.StorageId].Name+");");}
        }
        Sample("0","StartupSettled",true);UInt128 previous=0;
        foreach(var batch in batches)
        {
            UInt128 time=VerilogTime.Parse(batch.Key).Femtoseconds;Add(time==previous?"#0;":"#(64'd"+(time-previous).ToString(CultureInfo.InvariantCulture)+");");previous=time;
            foreach(var e in batch.Where(e=>input.Plan.Storage[e.GetProperty("targetId").GetString()!].CanonicalId!=input.Plan.ClockId).OrderBy(e=>e.GetProperty("targetId").GetString(),StringComparer.Ordinal))Drive(e);
            Add("#0;");foreach(var e in batch.Where(e=>input.Plan.Storage[e.GetProperty("targetId").GetString()!].CanonicalId==input.Plan.ClockId))Drive(e);
            Sample(batch.Key,"PreCommit",true);Sample(batch.Key,"Settled",false);
        }
        if(emitted.Count!=origin.Checks.Count)throw VerilogNativeOrigin.Error("UnsupportedStopPoint","A mandatory observation has no exact startup/batch stop point; no vector is dropped.",VerilogStatus.UnsupportedComparison);
        Add("$strobe(\"CHDL_END|"+marker+origin.Checks.Count.ToString(CultureInfo.InvariantCulture)+"\");");Add("end");Add("endmodule");return text.ToString();
    }
    internal static IReadOnlyList<VerilogValue> Parse(string stdout,VerilogNativeOrigin origin,JsonElement limits,CancellationToken token)
    {
        if(!stdout.EndsWith('\n'))throw VerilogNativeOrigin.Error("TruncatedTransport","Simulator output has no complete terminal line.",VerilogStatus.Incomplete);
        var lines=stdout.Split('\n');if(lines.Length<2||lines[^2]!="CHDL_END|"+origin.Checks.Count.ToString(CultureInfo.InvariantCulture))throw VerilogNativeOrigin.Error("MissingFooter","Actual simulator completion footer is missing or differs.",VerilogStatus.Incomplete);
        if(lines.Length-2<origin.Checks.Count)throw VerilogNativeOrigin.Error("MissingSamples","Simulator omitted required actual observations.",VerilogStatus.Incomplete);
        if(lines.Length-2!=origin.Checks.Count||origin.Checks.Count>limits.GetProperty("maxObservationRecords").GetInt32())throw VerilogNativeOrigin.Error("ExtraSamples","Simulator record count differs from the fixed nonempty plan.",VerilogStatus.InvalidResult);
        var values=new VerilogValue?[origin.Checks.Count];
        foreach(string line in lines.Take(lines.Length-2))
        {
            token.ThrowIfCancellationRequested();var parts=line.Split('|');if(parts.Length!=5||parts[0]!="CHDL"||!int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out int index)||index<0||index>=values.Length||index.ToString(CultureInfo.InvariantCulture)!=parts[1]||values[index] is not null)throw VerilogNativeOrigin.Error("SampleTransport","Malformed/duplicate/foreign simulator sample identity.",VerilogStatus.InvalidResult);
            var c=origin.Checks[index];if(parts[2]!=c.Time||parts[3]!=c.Phase)throw VerilogNativeOrigin.Error("SampleContext","Simulator sample time/phase differs from the exact requested stop point.",VerilogStatus.InvalidResult);
            string bits=parts[4].ToUpperInvariant();try{values[index]=new(c.Expected.Width,c.Expected.Signed,c.Expected.Domain,bits);}catch(VerilogContractException){throw VerilogNativeOrigin.Error("SampleType","Simulator bits/width/domain differ from the mandatory typed observation.",VerilogStatus.InvalidResult);}
        }
        if(values.Any(v=>v is null))throw VerilogNativeOrigin.Error("MissingSamples","Not every fixed required sample was actually observed.",VerilogStatus.Incomplete);return Array.AsReadOnly(values.Select(v=>v!).ToArray());
    }
    internal static void ReadEvidence(string stdout,VerilogNativeOrigin origin,string runId,CancellationToken token,
        Action<int,VerilogValue> record)
    {
        SimulatorComparisonTransport.Read(stdout,runId,origin.Checks.Count,token,(index,time,phase,bits)=>
        {
            var check=origin.Checks[index];
            if(time!=check.Time||phase!=check.Phase)
                throw VerilogNativeOrigin.Error("SampleContext","Actual sample time or phase differs from the mandatory stop point.",VerilogStatus.InvalidResult);
            VerilogValue value;
            try { value=new(check.Expected.Width,check.Expected.Signed,check.Expected.Domain,bits.ToUpperInvariant()); }
            catch(VerilogContractException)
            { throw VerilogNativeOrigin.Error("SampleType","Actual bits differ from the mandatory sample type.",VerilogStatus.InvalidResult); }
            record(index,value);
        },(code,incomplete)=>VerilogNativeOrigin.Error(code,"Ordered simulator records do not match the owned run and its complete check set.",
            incomplete?VerilogStatus.Incomplete:VerilogStatus.InvalidResult));
    }

}
