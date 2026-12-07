using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

[assembly: InternalsVisibleTo("CSharpHDL.Eda.M13.Tests")]

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalVerificationInput(string MappedJson,string StatisticsJson,string MappedVerilog,
    string OriginalVerilog,string GoalJson,string ContextJson,IReadOnlyDictionary<string,string> PrimitiveSources);
public sealed record Ecp5PhysicalFlipFlop(string CellId,string DataBit,string OutputBit,string ClockBit,
    string Enable,string Reset,string Initialization,string ClockMux,string GsrModelScope,
    IReadOnlyList<Ecp5PhysicalControlEndpoint> ControlEndpoints)
{
    public string DataEndpoint=>CellId+"/DI";
    public string LaunchEndpoint=>CellId+"/Q";
    public string ClockEndpoint=>CellId+"/CLK";
}
public sealed record Ecp5PhysicalControlEndpoint(string Id,string Pin,string? Bit,string Applicability,string Rationale);
public sealed record Ecp5PhysicalPort(string Name,string Direction,string Bit,string Requirement,string Role);
public sealed record Ecp5PhysicalInitializationBinding(string SourceNet,string InitialBits,IReadOnlyList<string> ActualBits,
    IReadOnlyList<Ecp5PhysicalBitAncestry> BitAncestry);
public sealed record Ecp5PhysicalBitAncestry(int SourceBit,IReadOnlyList<string> ActualBits,IReadOnlyList<string> AliasWitnesses);
public sealed record Ecp5PhysicalVerificationResult(bool Success,string Code,string ReportJson,
    IReadOnlyDictionary<string,int> CellCounts,IReadOnlyList<Ecp5PhysicalFlipFlop> FlipFlops,string? MappingIdentity);
public sealed class Ecp5PhysicalVerificationException(string code):Exception(code)
{public string Code{get;}=code;}

/// <summary>Pure byte/object reconciliation. No process, filesystem or hardware authority.</summary>
public static class Ecp5PhysicalSynthesisVerification
{
    public const string GoalHash="e25d1f8936e988333f725d910a0d91a94c288b2a6c3ed2795e6fa8b71c0086f1";
    public const string OriginalRtlHash="5ce286cd8d6828030533d3af701d77ea981cf559311ff4328ff2c389433f158a";
    public const string ExternalOracleHash="b243647cebd9237756ecf0b5ce0fafada7be25cd3c5ff67c4a9563af177ec1c2";
    public const string NativeToolProfileHash="7970735c399502f1b0e675779c5a66f5d40aa83538972147087e0e17739fc9b0";
    private static readonly IReadOnlyDictionary<string,string> PrimitiveHashes=new ReadOnlyDictionary<string,string>(new SortedDictionary<string,string>(StringComparer.Ordinal)
    {
        ["cells_sim.v"]="26a9e84042ec9f5ecbbe1dcacc34e610c0cadfe9a83d52193a6d2be83191f11d",
        ["common_sim.vh"]="3d55fcb1b659f9a99e081d0e8cd3e0a74fb8d659644103db9ad10b04a64ce75d",
        ["ccu2c_sim.vh"]="178b1310b2e70768114e1c795118529055799df1ad650a09d0613b3856a81ccc",
        ["cells_ff.vh"]="9d3c49d7a470d87a8888ffef5312334f5a4b9567d71bffb33782f88a59c296f4",
        ["cells_io.vh"]="bbc7bb1406ed0d249ac588f1216c3c3964eb98a802816a4a21b14703d8dae62b"
    });
    public static string LibraryManifestJson=>PhysicalWire.Json(new{schema="chdl.ecp5-primitive-source-closure.v1",files=PrimitiveHashes});
    public static string LibraryManifestHash=>PhysicalWire.Hash(LibraryManifestJson);
    public static string LibraryTimescaleContextJson=>"{\"schema\":\"chdl.ecp5-primitive-timescale.v1\",\"timescale\":\"1ps/1ps\",\"includeMode\":\"ExactFiveFileExpansion\",\"defines\":[],\"specifyEnabled\":false,\"globalResetInjected\":false}";
    public static string LibraryTimescaleContextHash=>PhysicalWire.Hash(LibraryTimescaleContextJson);
    private static readonly IReadOnlyDictionary<string,string> FixedContext=new Dictionary<string,string>(StringComparer.Ordinal)
    {
        ["goalRawHash"]=GoalHash,["policyRawHash"]="682cda8fe16d1f6682447da5566ed56c69ff0e0ac9978aaa9e93302a81a840a8",
        ["sourceHash"]="697bfa2f7c3940da0744899556fd952473a8dc269f58af3708b480950b1bbb6b",
        ["modelHash"]="1f030f7c1d4b6da80455b749d7752dcf9d2f4c4618391def92eb0975e6a842a2",
        ["rtlHash"]=OriginalRtlHash,["provenanceHash"]="801a54ec2c26ba04719804a572915f93cca3daad36434ed60f1c02cf48a5c050",
        ["parentQualificationHash"]="ece48a136c6503eb7d14bf911019f33e66561db388be793d4c3349726aa0887e",
        ["parentHandoffHash"]="1ab7d39e52de86a666e29682ae9b56c7d463907b590aa6bf428b44d6f929c59c",
        ["boardDeclarationHash"]="bc4fafa787b82202fb088d7f5b81fabec9e0ec17144375613dfbdac341293470",
        ["boardProfileRawHash"]="ede4c64ef780b77e99aa559ce008c3c77b3ed35358ac99512431003b589f4049",
        ["requirementsRawHash"]="ef277309eff243a95c973294464eeec9386256f6813bacf2d097b91603499b21",
        ["observationRationaleHash"]="0743611762571d97a60c796ddedcf90a27fb0264f300191ad21a4abdf6f301bb",
        ["clockAssumptionsHash"]="99214c9b45a3550dc4408a81da499246810bd5bcfd6a36bfb3549da5a92475df"
    };
    public static Ecp5PhysicalVerificationResult Verify(Ecp5PhysicalVerificationInput input,CancellationToken token=default)
    {
        try
        {
            token.ThrowIfCancellationRequested();ArgumentNullException.ThrowIfNull(input);
            PhysicalWire.Limit(input.GoalJson,1048576);PhysicalWire.Limit(input.ContextJson,65536);
            PhysicalWire.Require(PhysicalWire.Hash(input.GoalJson)==GoalHash,"ChangedGoal");
            PhysicalWire.Require(PhysicalWire.Hash(input.OriginalVerilog)==OriginalRtlHash,"StaleOriginalRtl");
            ValidatePrimitiveSources(input.PrimitiveSources);
            var context=PhysicalWire.Parse(input.ContextJson,65536);
            PhysicalWire.Require(PhysicalWire.Text(context,"schema")=="chdl.eda.ecp5-physical-synthesis-context.v1","ContextSchema");
            ValidateNativeToolProfile(PhysicalWire.Text(context,"nativeToolProfileHash"));
            foreach(var pair in FixedContext)PhysicalWire.Require(PhysicalWire.Text(context,pair.Key)==pair.Value,"ChangedContext:"+pair.Key);
            PhysicalWire.Require(PhysicalWire.Text(context,"libraryManifestHash")==LibraryManifestHash&&PhysicalWire.Text(context,"libraryTimescaleContextHash")==LibraryTimescaleContextHash,"PrimitiveContext");
            foreach(string name in new[]{"nativeToolProfileHash","toolBindingsHash","resourceBindingsHash","jobPlanHash","synthesisReceiptHash"})PhysicalWire.HashShape(PhysicalWire.Text(context,name));
            foreach(string name in new[]{"jobId","attemptId"})PhysicalWire.Require(Guid.TryParseExact(PhysicalWire.Text(context,name),"D",out var id)&&id!=Guid.Empty,"ContextIdentity");
            PhysicalWire.Require(PhysicalWire.Int(context,"seed") is 1 or 2,"Seed");
            PhysicalWire.Require(PhysicalWire.Text(context,"processOutcome")=="ProcessCompleted"&&PhysicalWire.Int(context,"nativeExitCode")==0&&context.GetProperty("terminationConfirmed").ValueKind==JsonValueKind.True,"ProducerNonSuccess");
            PhysicalWire.Require(PhysicalWire.Text(context,"mappedJsonHash")==PhysicalWire.Hash(input.MappedJson)&&PhysicalWire.Text(context,"statisticsHash")==PhysicalWire.Hash(input.StatisticsJson)&&PhysicalWire.Text(context,"mappedVerilogHash")==PhysicalWire.Hash(input.MappedVerilog),"StaleMappedArtifact");
            var inspected=InspectCore(input.MappedJson,input.StatisticsJson,input.OriginalVerilog,PhysicalWire.Text(context,"variant"),token);
            PhysicalWire.Limit(input.MappedVerilog,8388608);
            PhysicalWire.Require(Regex.IsMatch(input.MappedVerilog,@"\bmodule\s+chdl_reference\s*\(",RegexOptions.CultureInvariant),"MappedVerilogTop");
            foreach(var ff in inspected.FlipFlops)
                PhysicalWire.Require(input.MappedVerilog.Contains(PhysicalWire.VerilogName(ff.CellId)+" (",StringComparison.Ordinal)||Regex.IsMatch(input.MappedVerilog,Regex.Escape(PhysicalWire.VerilogName(ff.CellId))+@"\s*\(",RegexOptions.CultureInvariant),"MappedVerilogCellIdentity");
            string identity=PhysicalWire.Hash(PhysicalWire.Json(new{contextHash=PhysicalWire.Hash(input.ContextJson),mappedJsonHash=PhysicalWire.Hash(input.MappedJson),statisticsHash=PhysicalWire.Hash(input.StatisticsJson),mappedVerilogHash=PhysicalWire.Hash(input.MappedVerilog),cells=inspected.CellCounts,ffs=inspected.FlipFlops}));
            string report=PhysicalWire.Json(new{schema="chdl.ecp5-physical-mapping-verification.v1",success=true,status="MappingObjectsVerified",mappingIdentity=identity,stage="MappedSynthesis",units="PrimitiveCountsAndBitEndpoints",context,cellCounts=inspected.CellCounts,resourceMetrics=new{lut4=inspected.CellCounts.GetValueOrDefault("LUT4"),flipFlop=inspected.FlipFlops.Count,ccu2c=inspected.CellCounts.GetValueOrDefault("CCU2C"),blockRam=0,dsp=0,pll=0,packedSlices=(int?)null},flipFlops=inspected.FlipFlops,sourceInitializationBitsCompared=inspected.InitializationBits,initializationBindings=inspected.InitializationBindings,topPorts=inspected.Ports,clockBit=inspected.ClockBit,initialPins=new{led=0,uartTx=1},allRegisterDataChecks=new[]{"setup","hold"},controlEndpointsRetained=true,setupHoldTimingQualified=false,mappedFunctionalQualified=false,physicalInitializationQualified=false,gsrPurPhysicalBehaviorQualified=false,clockRailCarrierQualified=false,programmed=false});
            return new(true,"MappingObjectsVerified",report,inspected.CellCounts,inspected.FlipFlops,identity);
        }
        catch(Ecp5PhysicalVerificationException e){return Failure(e.Code);}
        catch(Exception e)when(e is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or NullReferenceException)
        {return Failure("MalformedInput");}
    }
    private static Ecp5PhysicalVerificationResult Failure(string code)=>new(false,code,PhysicalWire.Json(new{schema="chdl.ecp5-physical-mapping-verification.v1",success=false,status=code,mappedFunctionalQualified=false,setupHoldTimingQualified=false,programmed=false}),new ReadOnlyDictionary<string,int>(new Dictionary<string,int>()),Array.Empty<Ecp5PhysicalFlipFlop>(),null);
    internal static void ValidateNativeToolProfile(string hash)=>PhysicalWire.Require(hash==NativeToolProfileHash,"ChangedNativeToolProfile");
    internal static void ValidatePrimitiveSources(IReadOnlyDictionary<string,string> sources)
    {
        PhysicalWire.Require(sources is not null&&sources.Count==5&&sources.Keys.Order(StringComparer.Ordinal).SequenceEqual(PrimitiveHashes.Keys.Order(StringComparer.Ordinal)),"MissingPrimitiveLibrary");
        foreach(var pair in PrimitiveHashes){PhysicalWire.Limit(sources[pair.Key],65536);PhysicalWire.Require(PhysicalWire.Hash(sources[pair.Key])==pair.Value,"ChangedPrimitiveModel");}
    }
    internal sealed record Inspection(IReadOnlyDictionary<string,int> CellCounts,IReadOnlyList<Ecp5PhysicalFlipFlop> FlipFlops,string ClockBit,int InitializationBits,IReadOnlyList<Ecp5PhysicalPort> Ports,IReadOnlyList<Ecp5PhysicalInitializationBinding> InitializationBindings);
    internal static Inspection InspectCore(string mappedJson,string statisticsJson,string originalVerilog,string variant,CancellationToken token=default)
    {
        PhysicalWire.Require(variant is "A" or "B","Variant");
        var root=PhysicalWire.Parse(mappedJson,16777216);var modules=root.GetProperty("modules");
        PhysicalWire.Require(modules.ValueKind==JsonValueKind.Object&&modules.TryGetProperty("chdl_reference",out _),"MappedTop");
        var top=modules.GetProperty("chdl_reference");
        if(top.TryGetProperty("attributes",out var attributes)&&attributes.TryGetProperty("blackbox",out var box))PhysicalWire.Require(!PhysicalWire.Flag(box),"BlackboxTop");
        var ports=top.GetProperty("ports");PhysicalWire.Require(ports.EnumerateObject().Select(p=>p.Name).Order(StringComparer.Ordinal).SequenceEqual(new[]{"clk","led","uart_tx"}),"PortSet");
        foreach(var p in ports.EnumerateObject())PhysicalWire.Require(PhysicalWire.Text(p.Value,"direction")== (p.Name=="clk"?"input":"output")&&p.Value.GetProperty("bits").GetArrayLength()==1,"PortShape");
        string clock=PhysicalWire.Bit(ports.GetProperty("clk").GetProperty("bits")[0]);PhysicalWire.Require(clock.StartsWith('n'),"ClockLost");
        var cells=top.GetProperty("cells");PhysicalWire.Require(cells.ValueKind==JsonValueKind.Object&&cells.EnumerateObject().Count() is >0 and <=10000,"EmptyOrExcessiveNetlist");
        var counts=new SortedDictionary<string,int>(StringComparer.Ordinal);var ffList=new List<Ecp5PhysicalFlipFlop>();var drivers=new Dictionary<string,string>(StringComparer.Ordinal);var values=new Dictionary<string,int>(StringComparer.Ordinal){{clock,0}};
        var cellList=cells.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal).ToArray();
        string[] allowed=["LUT4","TRELLIS_FF","CCU2C","PFUMX","L6MUX21","VLO","VHI"];
        foreach(var property in cellList)
        {
            token.ThrowIfCancellationRequested();PhysicalWire.VerilogName(property.Name);
            var cell=property.Value;string type=PhysicalWire.Text(cell,"type");PhysicalWire.Require(allowed.Contains(type,StringComparer.Ordinal),"UnsupportedOrUnresolvedPrimitive");
            string[] parameterNames=type switch{"LUT4"=>["INIT"],"CCU2C"=>["INIT0","INIT1","INJECT1_0","INJECT1_1"],"TRELLIS_FF"=>["GSR","CEMUX","CLKMUX","LSRMUX","SRMODE","REGSET","LSRMODE"],_=>[]};
            PhysicalWire.Require(cell.GetProperty("parameters").EnumerateObject().All(p=>parameterNames.Contains(p.Name,StringComparer.Ordinal)),"UnsupportedPrimitiveParameter");
            counts[type]=counts.GetValueOrDefault(type)+1;var con=cell.GetProperty("connections");
            string[] expectedInputs=type switch{"LUT4"=>["A","B","C","D"],"CCU2C"=>["CIN","A0","B0","C0","D0","A1","B1","C1","D1"],"PFUMX"=>["ALUT","BLUT","C0"],"L6MUX21"=>["D0","D1","SD"],"TRELLIS_FF"=>["CLK","DI","LSR"],_=>[]};
            string[] outputs=type switch{"CCU2C"=>["S0","S1","COUT"],"TRELLIS_FF"=>["Q"],_=>["Z"]};
            foreach(string name in expectedInputs.Concat(outputs))PhysicalWire.Require(con.TryGetProperty(name,out var bits)&&bits.ValueKind==JsonValueKind.Array&&bits.GetArrayLength()==1,"PrimitivePort");
            foreach(var port in con.EnumerateObject())PhysicalWire.Require((expectedInputs.Concat(outputs).Contains(port.Name,StringComparer.Ordinal)||type=="TRELLIS_FF"&&port.Name is "CE" or "M")&&port.Value.GetArrayLength()==1,"PrimitivePort");
            foreach(string output in outputs)
            {
                string bit=PhysicalWire.Connection(cell,output);PhysicalWire.Require(bit.StartsWith('n')&&bit!=clock&&drivers.TryAdd(bit,property.Name+"/"+output),"MultipleOrInvalidDriver");
            }
            if(type=="TRELLIS_FF")
            {
                string clk=PhysicalWire.Connection(cell,"CLK"),di=PhysicalWire.Connection(cell,"DI"),q=PhysicalWire.Connection(cell,"Q"),lsr=PhysicalWire.Connection(cell,"LSR");
                string clkMux=PhysicalWire.Parameter(cell,"CLKMUX","CLK"),lsrMux=PhysicalWire.Parameter(cell,"LSRMUX","LSR"),ceMux=PhysicalWire.Parameter(cell,"CEMUX","1"),regSet=PhysicalWire.Parameter(cell,"REGSET","RESET"),lsrMode=PhysicalWire.Parameter(cell,"LSRMODE","LSR"),srMode=PhysicalWire.Parameter(cell,"SRMODE","LSR_OVER_CE");
                PhysicalWire.Require(clk==clock&&clkMux=="CLK","ClockLost");PhysicalWire.Require(lsrMux is "LSR" or "INV"&&lsr is not("x" or "z"),"UnknownResetControl");
                PhysicalWire.Require(srMode is "ASYNC" or "LSR_OVER_CE"&&lsrMode is "LSR" or "PRLD"&&regSet is "RESET" or "SET","UnsupportedFlipFlopMode");
                bool inactiveReset=lsr is "0" or "1"&&!((lsr=="1")^(lsrMux=="INV"));
                PhysicalWire.Require(srMode!="ASYNC"||inactiveReset,"UnexpectedAsynchronousReset");
                PhysicalWire.Require(PhysicalWire.Parameter(cell,"GSR","ENABLED") is "ENABLED" or "DISABLED","UnsupportedFlipFlopMode");
                string enable=ceMux switch{"1"=>"constant1","0"=>"constant0","CE" or "INV"=>ceMux+":"+PhysicalWire.Connection(cell,"CE"),_=>throw new Ecp5PhysicalVerificationException("UnsupportedEnable")};
                PhysicalWire.Require(di is not("x" or "z")&&!enable.EndsWith(":x",StringComparison.Ordinal)&&!enable.EndsWith(":z",StringComparison.Ordinal),"UnknownRegisterInput");
                string initial=lsrMode=="PRLD"?PhysicalWire.Connection(cell,"M"):regSet=="SET"?"1":"0";PhysicalWire.Require(initial is "0" or "1","UnknownInitialization");
                string? OptionalConnection(string name)=>con.TryGetProperty(name,out _)?PhysicalWire.Connection(cell,name):null;
                var endpoints=new Ecp5PhysicalControlEndpoint[]{
                    new(property.Name+"/CE","CE",OptionalConnection("CE"),ceMux is "CE" or "INV"?"ActiveEnableTimingEndpoint":"DeclaredNotApplicable",ceMux is "CE" or "INV"?"Pinned model selects CE; retain setup/hold control obligation":"Pinned model CEMUX="+ceMux+" ignores CE; missing pin is not interpreted as zero"),
                    new(property.Name+"/LSR","LSR",lsr,inactiveReset?"ConstantInactiveReset":"ActiveSynchronousResetTimingEndpoint",inactiveReset?lsrMux+" selects the verified inactive constant; retain pin and classification":"Pinned synchronous root-clock model selects LSR; retain setup/hold control obligation"),
                    new(property.Name+"/M","M",OptionalConnection("M"),lsrMode=="PRLD"?"ConstantPreload":"DeclaredNotApplicable",lsrMode=="PRLD"?"Pinned PRLD initialization uses the explicitly known M bit":"Pinned LSRMODE=LSR uses REGSET="+regSet+"; M is ignored, never defaulted to zero")};
                values.Add(q,initial=="1"?1:0);ffList.Add(new(property.Name,di,q,clk,enable,(inactiveReset?"inactive:":"synchronous:")+lsrMux+":"+lsr+":"+srMode,initial,clkMux,"Pinned model initial-Q; GSR parameter has no modeled behavior; physical PUR/GSR unqualified",Array.AsReadOnly(endpoints)));
            }
        }
        PhysicalWire.Require(ffList.Count>0,"NoSequentialState");
        PhysicalWire.Require(counts.GetValueOrDefault("LUT4")<=512&&ffList.Count<=128&&counts.GetValueOrDefault("CCU2C")<=64,"ResourceCap");
        PhysicalWire.Require(variant=="A"?counts.GetValueOrDefault("CCU2C")>0:counts.GetValueOrDefault("CCU2C")==0,"VariantStructure");
        foreach(var cell in cellList)
            foreach(var port in cell.Value.GetProperty("connections").EnumerateObject())
                foreach(var b in port.Value.EnumerateArray())
                {string bit=PhysicalWire.Bit(b);PhysicalWire.Require(!bit.StartsWith('n')||bit==clock||drivers.ContainsKey(bit),"UndrivenNet");}
        var stats=PhysicalWire.Parse(statisticsJson,1048576);var sm=stats.GetProperty("modules");
        var statRows=sm.EnumerateObject().Where(p=>p.Name is "chdl_reference" or "\\chdl_reference").ToArray();PhysicalWire.Require(statRows.Length==1,"StatisticsTop");var st=statRows[0].Value;
        var observedStats=st.GetProperty("num_cells_by_type").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetInt32(),StringComparer.Ordinal);
        PhysicalWire.Require(PhysicalWire.Int(st,"num_cells")==cellList.Length&&observedStats.Count==counts.Count&&counts.All(p=>observedStats.TryGetValue(p.Key,out int n)&&n==p.Value),"StatisticsMismatch");
        foreach(string name in new[]{"num_memories","num_processes"})PhysicalWire.Require(PhysicalWire.Int(st,name)==0,"UnmappedObjects");
        // Evaluate only initialization of the already mapped primitive network.
        // This is not a substitute waveform model; the independent HDL run must
        // still compare every external edge against the original oracle.
        int work=0;
        for(int round=0;round<=cellList.Length;round++)
        {
            token.ThrowIfCancellationRequested();int before=values.Count;
            foreach(var p in cellList)Evaluate(p.Value,values,ref work);
            if(values.Count==before)break;
        }
        int? Lookup(string bit)=>PhysicalWire.Known(bit,values);
        foreach(var ff in ffList)
        {
            PhysicalWire.Require(Lookup(ff.OutputBit).HasValue,"UnknownInitialization");
            foreach(var endpoint in ff.ControlEndpoints.Where(e=>e.Applicability.StartsWith("Active",StringComparison.Ordinal)))PhysicalWire.Require(endpoint.Bit is not null&&Lookup(endpoint.Bit).HasValue,"UnknownInitialControl");
        }
        foreach(var output in new[]{("led",0),("uart_tx",1)})PhysicalWire.Require(Lookup(PhysicalWire.Bit(ports.GetProperty(output.Item1).GetProperty("bits")[0]))==output.Item2,"WrongInitialPins");
        var aliases=top.GetProperty("netnames");int initialBits=0,registers=0;var initializationBindings=new List<Ecp5PhysicalInitializationBinding>();
        var sourceAliases=new SourceBitAliases(originalVerilog);
        foreach(Match match in Regex.Matches(originalVerilog,@"(?m)^\s*(s_[a-f0-9]{64})\s*=\s*([0-9]+)'b([01]+);\s*$",RegexOptions.CultureInvariant))
        {
            string name=match.Groups[1].Value,bits=match.Groups[3].Value;int width=int.Parse(match.Groups[2].Value,System.Globalization.CultureInfo.InvariantCulture);
            PhysicalWire.Require(width==bits.Length,"InitializationWidth");
            var actualBits=new List<string>();var ancestry=new List<Ecp5PhysicalBitAncestry>();
            for(int n=0;n<width;n++)
            {
                // Yosys may choose any equal wire as the retained net name.
                // Recover equality only from the fixed source's direct assigns
                // and exact bit slices, never FF names/counts or wanted values.
                var witnesses=sourceAliases.Resolve(name,n,aliases);
                PhysicalWire.Require(witnesses.Count>0,"MissingInitializationAncestry");
                var actual=witnesses.Select(w=>w.ActualBit).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var known=actual.Select(Lookup).ToArray();
                PhysicalWire.Require(known.All(v=>v.HasValue),"UnknownInitializationAncestry");
                PhysicalWire.Require(known.Distinct().Count()==1,"ConflictingInitializationAncestry");
                PhysicalWire.Require(known[0]==bits[width-n-1]-'0',"WrongInitialization");
                actualBits.Add(actual[0]);
                ancestry.Add(new(n,Array.AsReadOnly(actual),Array.AsReadOnly(witnesses.Select(w=>w.SourceAlias).ToArray())));
            }
            initializationBindings.Add(new(name,bits,Array.AsReadOnly(actualBits.ToArray()),Array.AsReadOnly(ancestry.ToArray())));
            initialBits+=width;registers++;
        }
        PhysicalWire.Require(registers==5&&initialBits==29,"SourceInitializationSet");
        var portObjects=ports.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal).Select(p=>new Ecp5PhysicalPort(p.Name,PhysicalWire.Text(p.Value,"direction"),PhysicalWire.Bit(p.Value.GetProperty("bits")[0]),p.Name=="clk"?"root":p.Name,p.Name=="clk"?"RootClock":"AsyncObservationWithRetainedHashedRationale")).ToArray();
        return new(new ReadOnlyDictionary<string,int>(counts),Array.AsReadOnly(ffList.ToArray()),clock,initialBits,Array.AsReadOnly(portObjects),Array.AsReadOnly(initializationBindings.ToArray()));
    }
    private sealed class SourceBitAliases
    {
        internal sealed record Witness(string SourceAlias,string ActualBit);
        private readonly Dictionary<string,int> widths=new(StringComparer.Ordinal);
        private readonly Dictionary<(string Name,int Bit),int> indices=[];
        private readonly List<int> parent=[];
        internal SourceBitAliases(string source)
        {
            PhysicalWire.Limit(source,8388608);
            foreach(Match m in Regex.Matches(source,@"(?m)^\s*(?:input\s+wire|output\s+wire|wire|reg)\s+(?:signed\s+)?\[([0-9]+):0\]\s+([A-Za-z_][A-Za-z0-9_$]*);\s*$",RegexOptions.CultureInvariant))
                Add(m.Groups[2].Value,checked(int.Parse(m.Groups[1].Value,System.Globalization.CultureInfo.InvariantCulture)+1));
            // Synthetic source fixtures may omit declaration boilerplate. Each
            // real source initializer itself fixes this register's exact width.
            foreach(Match m in Regex.Matches(source,@"(?m)^\s*(s_[a-f0-9]{64})\s*=\s*([0-9]+)'b([01]+);\s*$",RegexOptions.CultureInvariant))
                Add(m.Groups[1].Value,int.Parse(m.Groups[2].Value,System.Globalization.CultureInfo.InvariantCulture));
            foreach(Match m in Regex.Matches(source,@"(?m)^\s*assign\s+([A-Za-z_][A-Za-z0-9_$]*)\s*=\s*([A-Za-z_][A-Za-z0-9_$]*)(?:\[([0-9]+)(?::([0-9]+))?\])?;\s*$",RegexOptions.CultureInvariant))
            {
                string left=m.Groups[1].Value,right=m.Groups[2].Value;
                PhysicalWire.Require(widths.TryGetValue(left,out int leftWidth)&&widths.TryGetValue(right,out _),"SourceAliasShape");
                int low=0,high=widths[right]-1;
                if(m.Groups[3].Success)
                {
                    high=int.Parse(m.Groups[3].Value,System.Globalization.CultureInfo.InvariantCulture);
                    low=m.Groups[4].Success?int.Parse(m.Groups[4].Value,System.Globalization.CultureInfo.InvariantCulture):high;
                }
                PhysicalWire.Require(low>=0&&high>=low&&high<widths[right]&&leftWidth==high-low+1,"SourceAliasWidth");
                for(int bit=0;bit<leftWidth;bit++)Union(indices[(left,bit)],indices[(right,low+bit)]);
            }
        }
        private void Add(string name,int width)
        {
            PhysicalWire.Require(width is >0 and <=4096,"SourceAliasWidth");
            if(widths.TryGetValue(name,out int prior)){PhysicalWire.Require(prior==width,"SourceAliasWidth");return;}
            PhysicalWire.Require(widths.Count<10000&&parent.Count+width<=100000,"SourceAliasWorkLimit");widths.Add(name,width);
            for(int bit=0;bit<width;bit++){indices.Add((name,bit),parent.Count);parent.Add(parent.Count);}
        }
        private int Root(int index)
        {int root=index;while(parent[root]!=root)root=parent[root];while(parent[index]!=index){int next=parent[index];parent[index]=root;index=next;}return root;}
        private void Union(int a,int b){int x=Root(a),y=Root(b);if(x!=y)parent[y]=x;}
        internal IReadOnlyList<Witness> Resolve(string name,int bit,JsonElement actualAliases)
        {
            PhysicalWire.Require(indices.TryGetValue((name,bit),out int source),"MissingInitializationAncestry");int component=Root(source);
            var result=new List<Witness>();
            foreach(var candidate in indices.OrderBy(p=>p.Key.Name,StringComparer.Ordinal).ThenBy(p=>p.Key.Bit))
            {
                if(Root(candidate.Value)!=component||!actualAliases.TryGetProperty(candidate.Key.Name,out var actual))continue;
                var bits=actual.GetProperty("bits");PhysicalWire.Require(bits.GetArrayLength()==widths[candidate.Key.Name],"InitializationWidth");
                result.Add(new(candidate.Key.Name+"["+candidate.Key.Bit.ToString(System.Globalization.CultureInfo.InvariantCulture)+"]",PhysicalWire.Bit(bits[candidate.Key.Bit])));
            }
            return result.AsReadOnly();
        }
    }
    private static void Evaluate(JsonElement cell,Dictionary<string,int> values,ref int work)
    {
        string type=PhysicalWire.Text(cell,"type");if(type=="TRELLIS_FF")return;
        string[] names=type switch{"LUT4"=>["A","B","C","D"],"CCU2C"=>["CIN","A0","B0","C0","D0","A1","B1","C1","D1"],"PFUMX"=>["ALUT","BLUT","C0"],"L6MUX21"=>["D0","D1","SD"],_=>[]};
        int?[] inputs=names.Select(n=>PhysicalWire.Known(PhysicalWire.Connection(cell,n),values)).ToArray();
        string[] outputs=type=="CCU2C"?["S0","S1","COUT"]:["Z"];
        if(outputs.All(o=>values.ContainsKey(PhysicalWire.Connection(cell,o))))return;
        int?[] consensus=new int?[outputs.Length];bool first=true;
        int init=type=="LUT4"?PhysicalWire.BinaryParameter(cell,"INIT",16):0;
        int init0=type=="CCU2C"?PhysicalWire.BinaryParameter(cell,"INIT0",16):0,init1=type=="CCU2C"?PhysicalWire.BinaryParameter(cell,"INIT1",16):0;
        for(int mask=0;mask<(1<<inputs.Length);mask++)
        {
            PhysicalWire.Require(++work<=2000000,"InitializationWorkLimit");
            bool eligible=true;int[] a=new int[inputs.Length];for(int n=0;n<a.Length;n++){a[n]=(mask>>n)&1;if(inputs[n].HasValue&&inputs[n]!=a[n])eligible=false;}if(!eligible)continue;
            int[] result;
            if(type=="LUT4")result=[(init>>mask)&1];
            else if(type=="CCU2C")
            {
                bool inject0=PhysicalWire.Injection(cell,"INJECT1_0"),inject1=PhysicalWire.Injection(cell,"INJECT1_1");
                int lut0=(init0>>(mask>>1&15))&1,lut1=(init1>>(mask>>5&15))&1;
                int low0=(init0>>(mask>>1&3))&1,low1=(init1>>(mask>>5&3))&1;
                int carry0=((1-lut0)&(inject0?0:low0))|(lut0&a[0]);int carry1=((1-lut1)&(inject1?0:low1))|(lut1&carry0);
                result=[lut0^(inject0?0:a[0]),lut1^(inject1?0:carry0),carry1];
            }
            else if(type=="PFUMX")result=[a[2]==1?a[0]:a[1]];
            else if(type=="L6MUX21")result=[a[2]==1?a[1]:a[0]];
            else result=[type=="VHI"?1:0];
            for(int n=0;n<result.Length;n++)consensus[n]=first?result[n]:consensus[n]==result[n]?consensus[n]:null;
            first=false;
        }
        for(int n=0;n<outputs.Length;n++)if(consensus[n] is int v)
        {string bit=PhysicalWire.Connection(cell,outputs[n]);if(values.TryGetValue(bit,out int prior))PhysicalWire.Require(prior==v,"UnstableInitialization");else values.Add(bit,v);}
    }
}

internal static class PhysicalWire
{
    internal static readonly JsonSerializerOptions Options=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    internal static string Json(object value)=>JsonSerializer.Serialize(value,Options);
    internal static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false,true).GetBytes(text))).ToLowerInvariant();
    internal static void Require([DoesNotReturnIf(false)] bool value,string code){if(!value)throw new Ecp5PhysicalVerificationException(code);}
    internal static void Limit(string text,int max){Require(text is not null&&Encoding.UTF8.GetByteCount(text)<=max,"InputByteLimit");}
    internal static void HashShape(string value)=>Require(value.Length==64&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'),"HashShape");
    internal static JsonElement Parse(string text,int max)
    {
        Limit(text,max);using var doc=JsonDocument.Parse(text,new(){MaxDepth=128});
        void Unique(JsonElement e){if(e.ValueKind==JsonValueKind.Object){var set=new HashSet<string>(StringComparer.Ordinal);foreach(var p in e.EnumerateObject()){Require(set.Add(p.Name),"DuplicateJsonKey");Unique(p.Value);}}else if(e.ValueKind==JsonValueKind.Array)foreach(var a in e.EnumerateArray())Unique(a);}
        Unique(doc.RootElement);return doc.RootElement.Clone();
    }
    internal static string Text(JsonElement e,string key)=>e.GetProperty(key).GetString()??throw new Ecp5PhysicalVerificationException("TextShape");
    internal static int Int(JsonElement e,string key)=>e.GetProperty(key).GetInt32();
    internal static bool Flag(JsonElement e)=>e.ValueKind==JsonValueKind.Number?e.GetInt32()!=0:e.ValueKind==JsonValueKind.String&&e.GetString()!.Any(c=>c=='1');
    internal static string Bit(JsonElement e)
    {if(e.ValueKind==JsonValueKind.Number){int n=e.GetInt32();Require(n>=2,"NetBit");return "n"+n.ToString(System.Globalization.CultureInfo.InvariantCulture);}string s=e.GetString()!;Require(s is "0" or "1" or "x" or "z","NetBit");return s;}
    internal static string Connection(JsonElement cell,string name){Require(cell.GetProperty("connections").TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Array&&v.GetArrayLength()==1,"PrimitivePort");return Bit(v[0]);}
    internal static string Parameter(JsonElement cell,string name,string fallback)=>cell.GetProperty("parameters").TryGetProperty(name,out var p)?p.GetString()!.TrimEnd(' '):fallback;
    internal static int BinaryParameter(JsonElement cell,string name,int width)
    {string bits=Parameter(cell,name,new string('0',width));Require(bits.Length==width&&bits.All(c=>c is '0' or '1'),"PrimitiveParameter");return Convert.ToInt32(bits,2);}
    internal static bool Injection(JsonElement cell,string name){string v=Parameter(cell,name,"YES");Require(v is "YES" or "NO","PrimitiveParameter");return v=="YES";}
    internal static int? Known(string bit,Dictionary<string,int> values)=>bit=="0"?0:bit=="1"?1:values.TryGetValue(bit,out int n)?n:null;
    internal static string VerilogName(string name)
    {Require(name.Length is >0 and <=512&&name.All(c=>c is >= '!' and <= '~'&&c!='\\'),"CellIdentifier");return Regex.IsMatch(name,@"^[A-Za-z_][A-Za-z0-9_$]*$",RegexOptions.CultureInvariant)?name:"\\"+name+" ";}
}
