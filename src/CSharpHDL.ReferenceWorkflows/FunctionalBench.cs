using System.Globalization;
using System.Text;
using CSharpHDL.Model;
using CSharpHDL.Runtime;
using CSharpHDL.Verilog;
using CSharpHDL.Vhdl;

namespace CSharpHDL.ReferenceWorkflows;

internal sealed class FunctionalBench
{
    internal const int Edges=8192;
    private readonly FunctionalCase goal;
    private readonly LoadedModel native;
    private readonly string clock,pwm,tx;
    internal FunctionalBench(FunctionalCase goal,LoadedModel native)
    {
        this.goal=goal;this.native=native;
        var ports=native.Model.Storage.Where(s=>s.Instance==native.Model.Root&&s.Kind is IrStorageKind.Input or IrStorageKind.Output).ToArray();
        Functional.Require(ports.Length==3&&ports.All(s=>s.Type.Width==1&&s.Type.Domain==IrDomain.Logic4),"FunctionalPorts","The fixed Board benchmark requires only three genuine scalar clock/UART/PWM ports.");
        IrStorage Port(string name,IrStorageKind kind)=>ports.Single(s=>s.Kind==kind&&s.Key[(s.Key.LastIndexOf('.')+1)..]==name);
        clock=Port("clk",IrStorageKind.Input).Id;pwm=Port("pwm",IrStorageKind.Output).Id;tx=Port("uart_tx",IrStorageKind.Output).Id;
        Functional.Require(native.ClockId is not null&&native.Bindings[native.ClockId].CanonicalId==native.Bindings[clock].CanonicalId,"FunctionalClock","The actual sole native clock must be the declared Board clock.");
    }
    internal string Native(CancellationToken token,Action<string> retainPartial)
    {
        var text=new StringBuilder(600000);
        try
        {
        using var stream=native.CreateFixedClockStream(new FixedClockStreamOptions(Edges),token);stream.Start(token);
        void Print(int index,string phase,RuntimeObservation frame,UInt128 time)
        {
            Functional.Require(frame.IsComplete&&frame.Time.Femtoseconds==time,"FunctionalNativePhase","An actual complete frame at the exact uninterrupted fixed-clock time is required.");
            string Bits(string id)=>frame.Samples.Single(s=>s.Storage.Id==id).Value.Bits;
            text.Append("M17H|").Append(index.ToString(CultureInfo.InvariantCulture)).Append('|').Append(phase).Append('|').Append(Bits(pwm)).Append(Bits(tx)).Append('\n');
        }
        for(int i=0;i<Edges;i++)
        {
            token.ThrowIfCancellationRequested();var rise=stream.Step(token);
            UInt128 time=(UInt128)(2*i+1)*FixedClockStreamOptions.HalfPeriodFemtoseconds;
            Print(i,"B",rise.Single(f=>f.Phase==RuntimePhase.Before),time);
            Print(i,"A",rise.Single(f=>f.Phase==RuntimePhase.Settled),time);
            Print(i,"F",stream.Step(token).Single(f=>f.Phase==RuntimePhase.Settled),(UInt128)(2*i+2)*FixedClockStreamOptions.HalfPeriodFemtoseconds);
        }
        stream.Complete();var result=stream.ReadResult();
        Functional.Require(result.IsSuccessful&&result.RisingEdgesCompleted==Edges&&result.HalfTransitionsCompleted==2*Edges,"FunctionalNativeIncomplete","Every fixed-clock edge must complete in one continuous native bank.");
        text.Append("M17H_END|8192\n");return text.ToString();
        }
        catch(Exception error)
        {
            // An incomplete prefix has no footer and cannot pass Audit. Retain
            // it even when the original cancellation/work failure is terminal.
            try{retainPartial(text.ToString());}
            catch(Exception retention){error.Data["NativePrefixRetentionFailure"]=retention.GetType().Name;}
            throw;
        }
    }
    internal string Verilog(VerifiedVerilogModel model)
    {
        Same(model.Model.Id,model.Identity.GetProperty("model").GetProperty("contentHash").GetString());
        string k=model.Plan.Storage[clock].Name,p=model.Plan.Storage[pwm].Name,t=model.Plan.Storage[tx].Name;
        return "`timescale 1fs/1fs\n`default_nettype none\nmodule chdl_m08_tb;\nreg "+k+";wire p,t;integer i;\n"+
            model.Plan.ModuleName+" dut(."+k+"("+k+"), ."+p+"(p), ."+t+"(t));\ninitial begin\n"+k+"=1'b0;#1;\n"+
            "for(i=0;i<8192;i=i+1)begin\n#19999999;\n$display(\"M17H|%0d|B|%b%b\",i,p,t);\n"+
            k+"=1'b1;#1;\n$display(\"M17H|%0d|A|%b%b\",i,p,t);\n#19999999;\n"+
            k+"=1'b0;#1;\n$display(\"M17H|%0d|F|%b%b\",i,p,t);\nend\n$display(\"M17H_END|8192\");$finish(0);end\nendmodule\n";
    }
    internal string Vhdl(VerifiedVhdlModel model)
    {
        Same(model.Model.Id,model.Identity.GetProperty("model").GetProperty("contentHash").GetString());
        string k=model.Plan.Storage[clock].Name,p=model.Plan.Storage[pwm].Name,t=model.Plan.Storage[tx].Name;
        var text=new StringBuilder("library ieee;use ieee.std_logic_1164.all;use std.textio.all;\nentity chdl_m09_tb is generic(chdl_m17_synthesis:boolean:=false);end;architecture proof of chdl_m09_tb is\nsignal k:std_ulogic:='0';signal p,t:std_ulogic:='X';begin\n");
        text.Append("dut:entity work.").Append(model.Plan.EntityName).Append("(rtl) generic map(").Append(VhdlExportPlan.M17SynthesisGeneric)
            .Append("=>chdl_m17_synthesis) port map(").Append(k).Append("=>k,").Append(p).Append("=>p,").Append(t).Append("=>t,")
            .Append(VhdlLayout.ObservationPort).Append("=>open);\nprocess variable line_out:line;begin\nwait for 1 fs;\nfor i in 0 to 8191 loop\nwait for 19999999 fs;\n");
        void Print(string phase)=>text.Append("write(line_out,string'(\"M17H|\"));write(line_out,i);write(line_out,string'(\"|").Append(phase).Append("|\"));write(line_out,to_string(std_ulogic_vector'(0=>p)));write(line_out,to_string(std_ulogic_vector'(0=>t)));writeline(output,line_out);\n");
        Print("B");text.Append("k<='1';wait for 1 fs;\n");Print("A");text.Append("wait for 19999999 fs;k<='0';wait for 1 fs;\n");Print("F");
        text.Append("end loop;write(line_out,string'(\"M17H_END|8192\"));writeline(output,line_out);wait;end process;end architecture;\n");
        return text.ToString();
    }
    private void Same(string id,string? content)
        =>Functional.Require(id==native.Model.Id&&content==native.ContentHash,"FunctionalExportContext","The fixed bench must target the actual admitted current native model.");
    internal int Audit(string output,CancellationToken token)
    {
        Functional.Require(output.Length<=1048576&&Functional.Utf8.GetByteCount(output)<=1048576,"FunctionalHistoryBytes","The whole raw8192-edge stream exceeds its finite bound.");
        using var reader=new StringReader(output);int records=0;bool footer=false;
        while(reader.ReadLine() is{ } line)
        {
            token.ThrowIfCancellationRequested();
            if(line=="M17H_END|8192")
            {Functional.Require(!footer&&records==3*Edges,"FunctionalHistoryFooter","A single exact footer must follow every coordinate.");footer=true;continue;}
            Functional.Require(!footer&&records<3*Edges&&line.Length<=128,"FunctionalHistoryShape","Unexpected or excessive history data.");
            var parts=line.Split('|');int index=records/3;string phase=new[]{"B","A","F"}[records%3];
            Functional.Require(parts.Length==4&&parts[0]=="M17H"&&parts[1]==index.ToString(CultureInfo.InvariantCulture)&&parts[2]==phase&&parts[3].Length==2,
                "FunctionalHistoryCoordinates","An uninterrupted exact before/after/fall coordinate is required.");
            string bits=parts[3].ToUpperInvariant();Functional.Require(bits.All(c=>c is '0' or '1' or 'X' or 'Z'),"FunctionalHistoryDomain","Only genuine01XZ observations are admitted; U is not normalized.");
            if(phase!="B")Functional.Require(bits[0]==goal.Pwm[index]&&bits[1]==goal.Tx[index],"FunctionalGoalMismatch",
                "Independent Board goal mismatch at CPB"+goal.Cpb+"/"+index+"/"+phase+" expected "+goal.Pwm[index]+goal.Tx[index]+" actual "+bits+".");
            records++;
        }
        Functional.Require(footer&&records==3*Edges,"FunctionalHistoryIncomplete","Every exact continuous8192-edge coordinate and final footer is required.");return records;
    }
}
