using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;

namespace CSharpHDL.Vhdl.Comparison;

/// <summary>Independent stimulus/observation consumer of complete DUT units; expected bits never enter this text.</summary>
internal static class VhdlHarness
{
    internal static string Create(VhdlNativeOrigin origin,JsonElement limits,CancellationToken token)
    {
        var input=origin.Model;int L(string key)=>limits.GetProperty(key).GetInt32();
        if(origin.Checks.Count is <1||origin.Checks.Count>L("maxObservationRecords")||origin.Checks.Count>L("maxChecks"))throw Error("SampleBudget","Mandatory complete observations exceed the selected cap.",VhdlStatus.ResourceLimit);
        var captured=origin.CapturedInputs;var events=captured.GetProperty("events").EnumerateArray().ToArray();var batches=events.GroupBy(e=>e.GetProperty("time").GetString()!).OrderBy(g=>VhdlTime.Parse(g.Key)).ToArray();
        if(events.Length>L("maxInputEvents")||batches.Length>L("maxInputBatches"))throw Error("InputBudget","Original concrete input closure exceeds the selected cap.",VhdlStatus.ResourceLimit);
        UInt128 maximum=VhdlTime.Parse(limits.GetProperty("maxPhysicalTimeFs").GetString()!).Femtoseconds;
        foreach(string time in batches.Select(b=>b.Key).Concat(origin.Checks.Select(c=>c.Time)))if(VhdlTime.Parse(time).Femtoseconds>maximum)throw Error("ForeignTime","Successful native time lies outside the selected exact VHDL range; the native result is preserved.",VhdlStatus.UnsupportedComparison);
        var ports=input.Plan.Storage.Values.Where(s=>s.Port==VhdlPortDirection.Input).OrderBy(s=>s.Original.Id,StringComparer.Ordinal).ToArray();
        var seeds=captured.GetProperty("initialInputs").EnumerateArray().ToDictionary(s=>s.GetProperty("targetId").GetString()!,StringComparer.Ordinal);
        if(ports.Length!=seeds.Count||ports.Any(p=>!seeds.ContainsKey(p.Original.Id)))throw Error("IncompleteSeeds","Foreign comparison requires the complete original concrete root input seeds; no later defaults are invented.",VhdlStatus.UnsupportedComparison);
        var text=new StringBuilder("library ieee;use ieee.std_logic_1164.all;use std.textio.all;use work.chdl_rules.all;\nentity chdl_m09_tb is end;architecture proof of chdl_m09_tb is\n");
        int bytes=Encoding.UTF8.GetByteCount(text.ToString());
        void Add(string line){token.ThrowIfCancellationRequested();int size=Encoding.UTF8.GetByteCount(line)+1;if(size>L("maxToolInputBytes")-bytes)throw Error("HarnessBytes","Complete trusted bench exceeds its byte cap.",VhdlStatus.ResourceLimit);bytes+=size;text.Append(line).Append('\n');}
        VhdlValue Input(JsonElement item)
        {
            string id=item.GetProperty("targetId").GetString()!;var cell=input.Plan.Storage[id];var value=VhdlValue.FromJson(item.GetProperty("value"));
            if(cell.Port!=VhdlPortDirection.Input||cell.IsAlias||!cell.Original.Type.Equals(value.Type))throw Error("HarnessInput","Captured root input/type/ownership differs.",VhdlStatus.ForeignContext);return value;
        }
        foreach(var port in ports){var seed=Input(seeds[port.Original.Id]);Add("signal i_"+port.Original.Id+": "+VhdlExpressions.TypeText(seed.Type)+" := "+VhdlExpressions.Literal(seed.Type,seed.Bits)+";");}
        var storage=input.Plan.Storage.Values.OrderBy(s=>s.Original.Id,StringComparer.Ordinal).ToArray();int width=storage.Sum(s=>s.Original.Type.Width),next=width;var slices=new Dictionary<string,(int High,int Low)>(StringComparer.Ordinal);
        foreach(var cell in storage){slices.Add(cell.Original.Id,(next-1,next-cell.Original.Type.Width));next-=cell.Original.Type.Width;}
        Add("signal watch:std_ulogic_vector("+(width-1).ToString(CultureInfo.InvariantCulture)+" downto 0):=(others=>'X');\nbegin");
        Add("dut:entity work."+input.Plan.EntityName+"(rtl) port map("+string.Join(", ",ports.Select(p=>p.Name+"=>i_"+p.Original.Id).Concat(input.Plan.Storage.Values.Where(s=>s.Port==VhdlPortDirection.Output).OrderBy(s=>s.Original.Id,StringComparer.Ordinal).Select(s=>s.Name+"=>open")).Append(VhdlLayout.ObservationPort+"=>watch"))+");");
        Add("process\nprocedure settle is variable previous:std_ulogic_vector(watch'range);variable quiet:natural:=0;begin for budget in 1 to "+(L("maxForeignSettleDeltas")-1).ToString(CultureInfo.InvariantCulture)+" loop previous:=watch;wait for 0 fs;if watch=previous then quiet:=quiet+1;else quiet:=0;end if;if quiet=2 then assert chdl_native(watch) report \"M09_DOMAIN|observation|\"&to_string(watch) severity failure;return;end if;end loop;assert false report \"M09_SETTLE_BUDGET\" severity failure;end;\nvariable output_line:line;begin\nsettle;");
        var emitted=new HashSet<int>();
        void Sample(string time,string phase)
        {
            for(int i=0;i<origin.Checks.Count;i++)
            {
                var check=origin.Checks[i];if(check.Time!=time||check.Phase!=phase)continue;if(!emitted.Add(i))throw Error("DuplicateObservation","A fixed original stop point would be emitted twice.",VhdlStatus.InvalidResult);
                var cell=input.Plan.Storage[check.StorageId];var canonical=input.Plan.Storage[cell.CanonicalId];var span=slices[check.StorageId];
                string observed=phase=="PreCommit"&&canonical.Owner==VhdlCellOwner.ExternalInput?(canonical.Original.Type.Domain==IrDomain.Logic4?"std_ulogic_vector'(0=>i_"+canonical.Original.Id+")":"i_"+canonical.Original.Id):"watch("+span.High.ToString(CultureInfo.InvariantCulture)+" downto "+span.Low.ToString(CultureInfo.InvariantCulture)+")";
                Add("write(output_line,string'(\"CHDL|"+i.ToString(CultureInfo.InvariantCulture)+"|\"));write(output_line,time'image(now));write(output_line,string'(\"|"+phase+"|\"));write(output_line,to_string("+observed+"));writeline(output,output_line);");
            }
        }
        void Drive(JsonElement e){var v=Input(e);Add("i_"+e.GetProperty("targetId").GetString()+" <= "+VhdlExpressions.Literal(v.Type,v.Bits)+";");}
        Sample("0","StartupSettled");UInt128 previous=0;
        foreach(var batch in batches)
        {
            UInt128 time=VhdlTime.Parse(batch.Key).Femtoseconds;if(time>previous)Add("wait for "+(time-previous).ToString(CultureInfo.InvariantCulture)+" fs;");previous=time;
            foreach(var e in batch.Where(e=>input.Plan.Storage[e.GetProperty("targetId").GetString()!].CanonicalId!=input.Plan.ClockId).OrderBy(e=>e.GetProperty("targetId").GetString(),StringComparer.Ordinal))Drive(e);
            Add("wait for 0 fs;settle;");foreach(var e in batch.Where(e=>input.Plan.Storage[e.GetProperty("targetId").GetString()!].CanonicalId==input.Plan.ClockId))Drive(e);
            Add("wait for 0 fs;");Sample(batch.Key,"PreCommit");Add("settle;");Sample(batch.Key,"Settled");
        }
        if(emitted.Count!=origin.Checks.Count)throw Error("UnsupportedStopPoint","A mandatory original observation has no exact startup/batch stop point; none is dropped.",VhdlStatus.UnsupportedComparison);
        Add("write(output_line,string'(\"CHDL_END|"+origin.Checks.Count.ToString(CultureInfo.InvariantCulture)+"\"));writeline(output,output_line);wait;end process;end architecture;");return text.ToString();
    }
    internal static IReadOnlyList<VhdlValue> Parse(string stdout,VhdlNativeOrigin origin,JsonElement limits,CancellationToken token)
    {
        if(!stdout.EndsWith('\n'))throw Error("TruncatedTransport","Actual simulator output lacks a complete terminal line.",VhdlStatus.Incomplete);
        var lines=stdout.Split('\n');if(lines.Length<2||lines[^2]!="CHDL_END|"+origin.Checks.Count.ToString(CultureInfo.InvariantCulture))throw Error("MissingFooter","Actual simulation completion footer is absent or differs.",VhdlStatus.Incomplete);
        if(lines.Length-2<origin.Checks.Count)throw Error("MissingSamples","Actual simulator omitted mandatory observations.",VhdlStatus.Incomplete);
        if(lines.Length-2!=origin.Checks.Count||origin.Checks.Count>limits.GetProperty("maxObservationRecords").GetInt32())throw Error("ExtraSamples","Actual simulator record set differs from the fixed nonempty plan.",VhdlStatus.InvalidResult);
        var values=new VhdlValue?[origin.Checks.Count];
        foreach(string line in lines.Take(lines.Length-2))
        {
            token.ThrowIfCancellationRequested();var parts=line.Split('|');if(parts.Length!=5||parts[0]!="CHDL"||!int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out int i)||i<0||i>=values.Length||i.ToString(CultureInfo.InvariantCulture)!=parts[1]||values[i] is not null)throw Error("SampleTransport","Malformed, duplicate or foreign actual sample identity.",VhdlStatus.InvalidResult);
            var check=origin.Checks[i];if(parts[2]!=check.Time+" fs"||parts[3]!=check.Phase)throw Error("SampleContext","Actual physical time/phase differs from the exact original stop point.",VhdlStatus.InvalidResult);
            if(parts[4].Any(c=>"UWLH-".Contains(c,StringComparison.Ordinal)))throw Error("ForeignValueDomain","Actual observation contains U/W/L/H/- outside native 01XZ; it is not normalized.",VhdlStatus.UnsupportedComparison);
            try{values[i]=new(check.Expected.Width,check.Expected.Signed,check.Expected.Domain,parts[4]);}catch(VhdlContractException){throw Error("SampleType","Actual bits/width/sign/domain differ from the original typed observation.",VhdlStatus.InvalidResult);}
        }
        if(values.Any(v=>v is null))throw Error("MissingSamples","Not every fixed required original sample was observed.",VhdlStatus.Incomplete);return Array.AsReadOnly(values.Select(v=>v!).ToArray());
    }
    private static VhdlContractException Error(string code,string message,VhdlStatus status)=>VhdlNativeOrigin.Error(code,message,status);
}
