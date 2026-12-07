using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalBenchResult(bool Success,string Code,IReadOnlyList<Ecp5ManagedFile> Files);
public sealed record Ecp5PhysicalTraceResult(bool Success,string Code,string ReportJson);

/// <summary>Pure measurement-bench emission and independent integer pin oracle.</summary>
public static class Ecp5PhysicalMappedBench
{
    public const int RisingRecords=277761;
    public const int TraceBytes=833310;
    public const string Header="CHDL-M13-PINS01\n";
    public const string Trailer="CHDL-END\n";
    public static Ecp5ManagedFile CreatePrimitiveTranslationUnit(IReadOnlyDictionary<string,string> sources)
    {
        Ecp5PhysicalSynthesisVerification.ValidatePrimitiveSources(sources);
        var active=new HashSet<string>(StringComparer.Ordinal);var visited=new HashSet<string>(StringComparer.Ordinal);
        string Expand(string name,int depth)
        {
            PhysicalWire.Require(depth<=5&&sources.ContainsKey(name)&&active.Add(name),"PrimitiveIncludeGraph");visited.Add(name);
            string expanded=Regex.Replace(sources[name],@"(?m)^\s*`include\s+""([A-Za-z0-9_.]+)""\s*$",m=>Expand(m.Groups[1].Value,depth+1),RegexOptions.CultureInvariant);
            PhysicalWire.Require(!expanded.Contains("`include",StringComparison.Ordinal),"PrimitiveIncludeGraph");active.Remove(name);
            return "// Original primitive source "+name+" rawSHA256="+PhysicalWire.Hash(sources[name])+"\n"+expanded+"\n";
        }
        string content="`timescale 1ps/1ps\n// One explicit zero-delay translation unit; original source bytes remain unchanged.\n// No GSR/PUR pulse, force, state injection, define or timing-specify simulation.\n"+Expand("cells_sim.v",0);
        PhysicalWire.Require(visited.Count==5,"PrimitiveIncludeGraph");
        return File("scripts/primitive-models.v",content);
    }
    public static Ecp5PhysicalBenchResult Generate(Ecp5PhysicalVerificationInput input,CancellationToken token=default)
    {
        var verified=Ecp5PhysicalSynthesisVerification.Verify(input,token);
        if(!verified.Success)return new(false,verified.Code,Array.Empty<Ecp5ManagedFile>());
        return new(true,"MappedBenchGenerated",Array.AsReadOnly(new[]{File("scripts/mapped-bench.v",EmitTranslationUnit(input.MappedVerilog,verified.FlipFlops,verified.MappingIdentity!)),CreatePrimitiveTranslationUnit(input.PrimitiveSources)}));
    }
    private static Ecp5ManagedFile File(string name,string content)=>new(name,content,PhysicalWire.Hash(content),Encoding.UTF8.GetByteCount(content));
    internal static string EmitTranslationUnit(string mappedVerilog,IReadOnlyList<Ecp5PhysicalFlipFlop> ffs,string identity)
    {
        // Preserve the native producer artifact byte-for-byte as a contiguous
        // substring. Only this explicitly derived simulation file adds context.
        // Compile it once; also compiling the original would duplicate the DUT.
        string content="`timescale 1ps/1ps\n// Actual mapped producer rawSHA256="+PhysicalWire.Hash(mappedVerilog)+"\n"+
            mappedVerilog+"\n"+EmitBench(ffs,identity);
        PhysicalWire.Limit(content,8388608);return content;
    }
    internal static string EmitBench(IReadOnlyList<Ecp5PhysicalFlipFlop> ffs,string identity)
    {
        PhysicalWire.HashShape(identity);PhysicalWire.Require(ffs.Count is >0 and <=128,"FlipFlopInventory");
        var q=ffs.Select(f=>"dut."+PhysicalWire.VerilogName(f.CellId)+".Q").ToArray();
        string initial=string.Join("\n",ffs.Select((f,n)=>"    if ("+q[n]+" !== 1'b"+f.Initialization+") $fatal(1, \"MappedInitialization\");"));
        string state="{"+string.Join(", ",new[]{"led","uart_tx"}.Concat(q))+"}";
        return "`timescale 1ps/1ps\n`default_nettype none\n// mappingIdentity="+identity+"\n"+
            "// Actual mapped FF-Qs are generic observations, not invented Count/Frame hierarchies.\n"+
            "module chdl_m13_mapped_bench;\n  reg clk;\n  wire led, uart_tx;\n  integer fd, edge_index;\n  reg saved_led, saved_uart;\n  reg ["+(ffs.Count+1)+":0] saved_state;\n"+
            "  chdl_reference dut (.clk(clk), .led(led), .uart_tx(uart_tx));\n"+
            "  task check_known; begin if ((^"+state+") === 1'bx) $fatal(1, \"MappedUnknown\"); end endtask\n"+
            "  task check_hold; begin check_known; if ("+state+" !== saved_state) $fatal(1, \"MappedHold\"); end endtask\n"+
            "  initial begin\n    clk = 1'b0;\n    #1;\n    check_known;\n"+initial+"\n"+
            "    if (led !== 1'b0 || uart_tx !== 1'b1) $fatal(1, \"MappedStartup\");\n"+
            "    fd = $fopen(\"build/mapped-trace.bin\", \"wb\");\n    if (fd == 0) $fatal(1, \"MappedTraceOpen\");\n"+
            "    $fwrite(fd, \"CHDL-M13-PINS01\\n\");\n    $fwrite(fd, \"%c%c\", led, uart_tx);\n    saved_state = "+state+";\n"+
            "    #19998;\n    check_hold;\n    #1;\n    for (edge_index = 0; edge_index < 277761; edge_index = edge_index + 1) begin\n"+
            "      clk = 1'b1;\n      #1;\n      check_known;\n      saved_led = led; saved_uart = uart_tx; saved_state = "+state+";\n"+
            "      #19999;\n      clk = 1'b0;\n      #1;\n      check_hold;\n      #19998;\n      check_hold;\n"+
            "      $fwrite(fd, \"%c%c%c\", saved_led, saved_uart, 8'd0);\n      #1;\n    end\n"+
            "    $fwrite(fd, \"CHDL-END\\n\");\n    $fflush(fd);\n    $fclose(fd);\n    $finish(0);\n  end\nendmodule\n`default_nettype wire\n";
    }
    public static Ecp5PhysicalTraceResult VerifyExternalTrace(Ecp5PhysicalVerificationInput input,ReadOnlyMemory<byte> trace,CancellationToken token=default)
    {
        var mapping=Ecp5PhysicalSynthesisVerification.Verify(input,token);
        if(!mapping.Success)return new(false,mapping.Code,mapping.ReportJson);
        return InspectTrace(trace,mapping.MappingIdentity!,PhysicalWire.Hash(input.ContextJson),token);
    }
    internal static Ecp5PhysicalTraceResult InspectTrace(ReadOnlyMemory<byte> trace,string mappingIdentity,string contextHash,CancellationToken token=default)
    {
        try
        {
            PhysicalWire.HashShape(mappingIdentity);PhysicalWire.HashShape(contextHash);
            var bytes=trace.Span;var header=Encoding.ASCII.GetBytes(Header);var trailer=Encoding.ASCII.GetBytes(Trailer);
            PhysicalWire.Require(header.Length==16&&trailer.Length==9&&bytes.Length==TraceBytes&&TraceBytes==16+2+RisingRecords*3+9,"MappedTraceLength");
            PhysicalWire.Require(bytes[..16].SequenceEqual(header)&&bytes[^9..].SequenceEqual(trailer),"MappedTraceFraming");
            PhysicalWire.Require(bytes[16]==0&&bytes[17]==1,"MappedTraceStartup");
            using var actual=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);using var wanted=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var samples=SampleEdges();int comparedSamples=0,mismatchSamples=0,mismatches=0;object? first=null;long canonicalBytes=0;
            for(int edge=0;edge<RisingRecords;edge++)
            {
                if((edge&1023)==0)token.ThrowIfCancellationRequested();int position=18+edge*3;int led=bytes[position],tx=bytes[position+1];
                PhysicalWire.Require(led is 0 or 1&&tx is 0 or 1,"MappedTraceUnknown");PhysicalWire.Require(bytes[position+2]==0,"MappedTraceHold");
                var expected=Expected(edge);bool differs=led!=expected.Led||tx!=expected.Tx;
                if(differs){mismatches++;first??=new{edge,expectedLed=expected.Led,actualLed=led,expectedTx=expected.Tx,actualTx=tx};}
                if(samples.Contains(edge)){comparedSamples++;if(differs)mismatchSamples++;}
                byte[] measured=Encoding.ASCII.GetBytes("{\"edge\":"+edge.ToString(System.Globalization.CultureInfo.InvariantCulture)+",\"led\":"+led+",\"uartTx\":"+tx+"}\n");
                byte[] oracle=Encoding.ASCII.GetBytes("{\"edge\":"+edge.ToString(System.Globalization.CultureInfo.InvariantCulture)+",\"led\":"+expected.Led+",\"uartTx\":"+expected.Tx+"}\n");
                actual.AppendData(measured);wanted.AppendData(oracle);canonicalBytes+=measured.Length;
            }
            string actualHash=Convert.ToHexString(actual.GetHashAndReset()).ToLowerInvariant(),expectedHash=Convert.ToHexString(wanted.GetHashAndReset()).ToLowerInvariant();
            PhysicalWire.Require(expectedHash==Ecp5PhysicalSynthesisVerification.ExternalOracleHash&&comparedSamples==3869&&canonicalBytes==9610525,"IndependentOracleDefinition");
            bool pass=mismatches==0&&actualHash==expectedHash;
            return new(pass,pass?"MappedFunctionalVerified":"MappedSemanticMismatch",PhysicalWire.Json(new{schema="chdl.ecp5-mapped-functional-verification.v1",success=pass,status=pass?"MappedFunctionalVerified":"MappedSemanticMismatch",mappingIdentity,contextHash,stage="MappedSynthesisFunctional",units="RootClockRisingEdgeAndLogicalPin",originalGoalHash=Ecp5PhysicalSynthesisVerification.GoalHash,traceBytes=TraceBytes,traceHash=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),risingRecords=RisingRecords,fallingHoldsChecked=RisingRecords,idleHoldsChecked=RisingRecords,startupChecked=true,canonicalRecords=RisingRecords,canonicalBytes,canonicalHash=actualHash,expectedCanonicalHash=expectedHash,selectedSamples=comparedSamples,mismatchingSamples=mismatchSamples,mismatchingRecords=mismatches,firstMismatch=first,knownPins=true,physicalTimingQualified=false,physicalInitializationQualified=false,clockRailCarrierQualified=false,programmed=false}));
        }
        catch(Ecp5PhysicalVerificationException e){return new(false,e.Code,PhysicalWire.Json(new{schema="chdl.ecp5-mapped-functional-verification.v1",success=false,status=e.Code,physicalTimingQualified=false,programmed=false}));}
    }
    internal static (int Led,int Tx) Expected(int edge)
    {
        int frame=edge/2170,offset=edge%2170,frameByte=frame*122%256,symbol=offset/217;
        return (((edge+1)%256)>>7,symbol==0?0:symbol==9?1:(frameByte>>(symbol-1))&1);
    }
    internal static HashSet<int> SampleEdges()
    {
        var edges=new HashSet<int>{277759,277760,126,127,128,2174,2175,2176};
        for(int n=0;n<1280;n++){int boundary=n*217;edges.Add(boundary);if(boundary>0)edges.Add(boundary-1);edges.Add(boundary+108);}
        foreach(int wrap in new[]{1,2,8,9,542,543,1084,1085})for(int d=-1;d<=1;d++)edges.Add(256*wrap-1+d);
        return edges;
    }
}
