using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Comparison;

namespace CSharpHDL.Vhdl.Comparison;

/// <summary>Independent stimulus/observation consumer of complete DUT units; expected bits never enter this text.</summary>
internal static class VhdlHarness
{
    internal static string Create(VhdlNativeOrigin origin,JsonElement limits,CancellationToken token,string? runId=null,TextWriter? stimulus=null)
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
        Add("process\nprocedure settle is variable previous:std_ulogic_vector(watch'range);variable quiet:natural:=0;begin for budget in 1 to "+(L("maxForeignSettleDeltas")-1).ToString(CultureInfo.InvariantCulture)+" loop previous:=watch;wait for 0 fs;if watch=previous then quiet:=quiet+1;else quiet:=0;end if;if quiet=2 then assert chdl_native(watch) report \"M09_DOMAIN|observation|\"&to_string(watch) severity failure;return;end if;end loop;assert false report \"M09_SETTLE_BUDGET\" severity failure;end;");
        var checksByPosition=origin.Checks.Select((check,index)=>(check,index))
            .ToLookup(item=>(item.check.Time,item.check.Phase));
        if(runId is not null)
        {
            EmitTables(runId);
            return text.ToString();
        }
        Add("variable output_line:line;begin\nsettle;");
        var emitted=new HashSet<int>();
        void Sample(string time,string phase)
        {
            foreach(var (check,i) in checksByPosition[(time,phase)])
            {
                if(!emitted.Add(i))throw Error("DuplicateObservation","A fixed original stop point would be emitted twice.",VhdlStatus.InvalidResult);
                var cell=input.Plan.Storage[check.StorageId];var canonical=input.Plan.Storage[cell.CanonicalId];var span=slices[check.StorageId];
                string observed=phase=="PreCommit"&&canonical.Owner==VhdlCellOwner.ExternalInput?(canonical.Original.Type.Domain==IrDomain.Logic4?"std_ulogic_vector'(0=>i_"+canonical.Original.Id+")":"i_"+canonical.Original.Id):"watch("+span.High.ToString(CultureInfo.InvariantCulture)+" downto "+span.Low.ToString(CultureInfo.InvariantCulture)+")";
                string ordinal=i.ToString(CultureInfo.InvariantCulture);
                Add("write(output_line,string'(\"CHDL|"+ordinal+"|\"));write(output_line,time'image(now));write(output_line,string'(\"|"+phase+"|\"));write(output_line,to_string("+observed+"));writeline(output,output_line);");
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

        void EmitTables(string nonce)
        {
            // Keep the stimulus and selectors as bounded data. The expected
            // values do not enter either the harness or its stimulus file.
            ArgumentNullException.ThrowIfNull(stimulus);
            string Number(int n)=>n.ToString(CultureInfo.InvariantCulture);
            int busWidth=Math.Max(1,ports.Select(port=>port.Original.Type.Width).DefaultIfEmpty().Max());
            var indices=ports.Select((port,index)=>(port.Original.Id,index)).ToDictionary(item=>item.Id,item=>item.index,StringComparer.Ordinal);
            var sampleKinds=new Dictionary<string,int>(StringComparer.Ordinal);
            int records=0,dataBytes=0;
            void Write(string line)
            {
                token.ThrowIfCancellationRequested();
                int size=Encoding.UTF8.GetByteCount(line)+1;
                if(size>L("maxToolInputBytes")-dataBytes)
                    throw Error("HarnessBytes","Authored stimulus exceeds the bounded tool input.",VhdlStatus.ResourceLimit);
                dataBytes+=size;
                stimulus.Write(line);
                stimulus.Write('\n');
            }
            void WriteSample((NativeCheck check,int index) item)
            {
                var cell=input.Plan.Storage[item.check.StorageId];var canonical=input.Plan.Storage[cell.CanonicalId];
                var span=slices[item.check.StorageId];
                string expression=item.check.Phase=="PreCommit"&&canonical.Owner==VhdlCellOwner.ExternalInput
                    ? canonical.Original.Type.Domain==IrDomain.Logic4 ? "std_ulogic_vector'(0=>i_"+canonical.Original.Id+")" : "i_"+canonical.Original.Id
                    : "watch("+Number(span.High)+" downto "+Number(span.Low)+")";
                if(!sampleKinds.TryGetValue(expression,out int kind))
                {
                    kind=sampleKinds.Count;
                    sampleKinds.Add(expression,kind);
                }
                Write(Number(item.index)+" "+Number(kind));
                records++;
            }
            void WriteDrive(JsonElement e)
            {
                string id=e.GetProperty("targetId").GetString()!;
                Write(Number(indices[id])+" "+Input(e).Bits.PadLeft(busWidth,'0'));
            }
            var startup=checksByPosition[("0","StartupSettled")].ToArray();
            Write(Number(startup.Length));
            foreach(var item in startup)WriteSample(item);
            foreach(var batch in batches)
            {
                bool IsClock(JsonElement e)=>input.Plan.Storage[e.GetProperty("targetId").GetString()!].CanonicalId==input.Plan.ClockId;
                var regular=batch.Where(e=>!IsClock(e)).OrderBy(e=>e.GetProperty("targetId").GetString(),StringComparer.Ordinal).ToArray();
                var clocks=batch.Where(IsClock).ToArray();
                var pre=checksByPosition[(batch.Key,"PreCommit")].ToArray();
                var settled=checksByPosition[(batch.Key,"Settled")].ToArray();
                UInt128 time=VhdlTime.Parse(batch.Key).Femtoseconds;
                string stamp=string.Join(" ",new[]{time/1_000_000_000_000_000,time/1_000_000%1_000_000_000,time%1_000_000}
                    .Select(part=>part.ToString(CultureInfo.InvariantCulture)));
                Write(stamp+" "+string.Join(" ",new[]{regular.Length,clocks.Length,pre.Length,settled.Length}.Select(Number)));
                foreach(var e in regular)WriteDrive(e);
                foreach(var e in clocks)WriteDrive(e);
                foreach(var item in pre)WriteSample(item);
                foreach(var item in settled)WriteSample(item);
            }
            if(records!=origin.Checks.Count)
                throw Error("UnsupportedStopPoint","A mandatory original observation has no exact startup/batch stop point; none is dropped.",VhdlStatus.UnsupportedComparison);

            Add("file plan:text open read_mode is \"comparison-plan.txt\";");
            Add("procedure sample(ordinal:natural;phase:string;value:std_ulogic_vector) is variable sample_line:line;begin "+
                "write(sample_line,string'(\"CHDL|"+nonce+"|\"));write(sample_line,ordinal);write(sample_line,string'(\"|\"));"+
                "write(sample_line,time'image(now));write(sample_line,string'(\"|\"));write(sample_line,phase);"+
                "write(sample_line,string'(\"|\"));write(sample_line,to_string(value));writeline(output,sample_line);end;");
            Add("procedure observe(count:natural;phase:string) is variable data_line:line;variable ordinal,selector:natural;begin "+
                "for j in 1 to count loop readline(plan,data_line);read(data_line,ordinal);read(data_line,selector);case selector is");
            foreach(var (expression,kind) in sampleKinds)
                Add("when "+Number(kind)+"=>sample(ordinal,phase,"+expression+");");
            Add("when others=>assert false report \"CHDL_SELECTOR\" severity failure;end case;end loop;end;");
            void EmitDrives(string count)
            {
                Add("for j in 1 to "+count+" loop readline(plan,row);read(row,target);read(row,value);case target is");
                for(int i=0;i<ports.Length;i++)
                {
                    var port=ports[i];
                    string value=port.Original.Type.Domain==IrDomain.Logic4?"value(0)":
                        "value("+Number(port.Original.Type.Width-1)+" downto 0)";
                    Add("when "+Number(i)+"=>i_"+port.Original.Id+" <= "+value+";");
                }
                Add("when others=>assert false report \"CHDL_DRIVE\" severity failure;end case;end loop;");
            }
            Add("variable row,footer:line;variable stamp:time;variable seconds,ns_part,fs_part,startup,regular,clocked,pre,settled,target:natural;"+
                "variable value:std_ulogic_vector("+Number(busWidth-1)+" downto 0);begin "+
                "settle;readline(plan,row);read(row,startup);observe(startup,\"StartupSettled\");");
            Add("while not endfile(plan) loop readline(plan,row);read(row,seconds);read(row,ns_part);read(row,fs_part);"+
                "stamp:=seconds*1 sec+ns_part*1 ns+fs_part*1 fs;read(row,regular);read(row,clocked);"+
                "read(row,pre);read(row,settled);if stamp>now then wait for stamp-now;end if;");
            EmitDrives("regular");
            Add("wait for 0 fs;settle;");
            EmitDrives("clocked");
            Add("wait for 0 fs;observe(pre,\"PreCommit\");settle;observe(settled,\"Settled\");end loop;");
            Add("file_close(plan);write(footer,string'(\"CHDL_END|"+nonce+"|"+Number(origin.Checks.Count)+"\"));"+
                "writeline(output,footer);wait;end process;end architecture;");
        }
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
    internal static void ReadEvidence(string stdout,VhdlNativeOrigin origin,string runId,CancellationToken token,
        Action<int,VhdlValue> record)
    {
        SimulatorComparisonTransport.Read(stdout,runId,origin.Checks.Count,token,(index,time,phase,bits)=>
        {
            var check=origin.Checks[index];
            if(time!=check.Time+" fs"||phase!=check.Phase)
                throw Error("SampleContext","Actual sample time or phase differs from the mandatory stop point.",VhdlStatus.InvalidResult);
            if(bits.Any(c=>"UWLH-".Contains(c,StringComparison.Ordinal)))
                throw Error("ForeignValueDomain","Actual observation is outside native 01XZ.",VhdlStatus.UnsupportedComparison);
            VhdlValue value;
            try { value=new(check.Expected.Width,check.Expected.Signed,check.Expected.Domain,bits); }
            catch(VhdlContractException)
            { throw Error("SampleType","Actual bits differ from the mandatory sample type.",VhdlStatus.InvalidResult); }
            record(index,value);
        },(code,incomplete)=>Error(code,"Ordered simulator records do not match the owned run and its complete check set.",
            incomplete?VhdlStatus.Incomplete:VhdlStatus.InvalidResult));
    }

    private static VhdlContractException Error(string code,string message,VhdlStatus status)=>VhdlNativeOrigin.Error(code,message,status);
}
