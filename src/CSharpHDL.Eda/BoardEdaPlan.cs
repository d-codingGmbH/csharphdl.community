using System.Collections.ObjectModel;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog;
using static CSharpHDL.Eda.BoardEdaData;

namespace CSharpHDL.Eda;

/// <summary>New R1-only passive preparation. A fresh provider and an actual
/// functional prerequisite are retained as live objects, never deserialized.</summary>
public sealed class BoardEdaPlan
{
    public const string Family = "m17-r1-source-bound-board-v1";
    public const string Top = "chdl_r1_board";
    public const string BoardProfileHash = "4de328c5271e85e4c93141093007c1ae0a2d19f1dcc878c487ae0e3d0b335b6a";
    public const string FullTimingProfileHash = "6cbf3b2a55b65166602186a09ac632a9b49e3ab1c28ff64757e143ac6e46ffbc";
    public const string PaddingProfileHash = "2bc265fc70259cb512e44180846aba83bc26a6eeaab131497889fbcdceaeea7a";
    public const int DefaultRouteProcessMilliseconds = 180_000;
    public const int MinimumRouteProcessMilliseconds = 100;
    private readonly Func<CancellationToken,BoardEdaInput> refresh;
    private readonly IReadOnlyDictionary<string,ReadOnlyMemory<byte>> files;
    private int attempted;
    private BoardEdaPlan(BoardEdaInput input, Func<CancellationToken,BoardEdaInput> refresh,
        BoardEdaFunctionalPrerequisite functional, Dictionary<string,ReadOnlyMemory<byte>> files, string identity, VerifiedVerilogModel verified,
        int routeProcessMilliseconds)
    { Input=input;this.refresh=refresh;Functional=functional;this.files=new ReadOnlyDictionary<string,ReadOnlyMemory<byte>>(files);Identity=identity;Verified=verified;RouteProcessMilliseconds=routeProcessMilliseconds; }
    internal BoardEdaInput Input { get; }
    internal VerifiedVerilogModel Verified { get; }
    internal BoardEdaFunctionalPrerequisite Functional { get; }
    public string Identity { get; }
    public int RouteProcessMilliseconds { get; }
    public string InputIdentity => BoardEdaInputBinding.Identity(Input);
    public string SourceProducerFingerprint => Input.SourceProducerFingerprint;
    public IReadOnlyDictionary<string,ReadOnlyMemory<byte>> Files => new ReadOnlyDictionary<string,ReadOnlyMemory<byte>>(
        files.ToDictionary(p=>p.Key,p=>(ReadOnlyMemory<byte>)p.Value.ToArray(),StringComparer.Ordinal));
    internal IReadOnlyDictionary<string,ReadOnlyMemory<byte>> Material => files;
    internal void ConsumeAttempt() { Require(Interlocked.CompareExchange(ref attempted,1,0)==0,"R1AttemptConsumed"); }
    public static BoardEdaPlan Prepare(BoardEdaInput input, Func<CancellationToken,BoardEdaInput> refresh,
        BoardEdaFunctionalPrerequisite functional, CancellationToken cancellationToken=default)
        => Prepare(input, refresh, functional, DefaultRouteProcessMilliseconds, cancellationToken);

    public static BoardEdaPlan Prepare(BoardEdaInput input, Func<CancellationToken,BoardEdaInput> refresh,
        BoardEdaFunctionalPrerequisite functional, int routeProcessMilliseconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);ArgumentNullException.ThrowIfNull(refresh);ArgumentNullException.ThrowIfNull(functional);
        Require(routeProcessMilliseconds is >= MinimumRouteProcessMilliseconds and <= DefaultRouteProcessMilliseconds,"R1RouteProcessBudget");
        cancellationToken.ThrowIfCancellationRequested(); Validate(input,cancellationToken);
        Require(functional.Owned(BoardEdaInputBinding.Identity(input),cancellationToken),"R1FunctionalOwnership");
        var fresh=refresh(cancellationToken);Validate(fresh,cancellationToken);
        Require(CompleteIdentity(fresh)==CompleteIdentity(input),"R1StaleCurrentInput");
        long total=0;var files=new Dictionary<string,ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        foreach(var pair in input.Files.OrderBy(p=>p.Key,StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();EdaOfflinePlanner.CheckPath(pair.Key);
            Require(files.Count<128 && pair.Value.Length<=16_777_216 && (total=checked(total+pair.Value.Length))<=67_108_864,"R1PlanMaterialLimit");
            files.Add(pair.Key,pair.Value.ToArray());
        }
        var immutable=input with {CurrentSources=new ReadOnlyDictionary<string,IrSourceFile>(input.CurrentSources.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)),
            OriginalBuffers=new ReadOnlyDictionary<string,string>(input.OriginalBuffers.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)),
            Buffers=new ReadOnlyDictionary<string,string>(input.Buffers.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal)),Files=new ReadOnlyDictionary<string,ReadOnlyMemory<byte>>(files)};
        string identity=BoardEdaData.Identity(new{schema="chdl.r1.eda.plan.v1",family=Family,input=CompleteIdentity(immutable),
            functional=functional.Identity,boardProfile=BoardProfileHash,paddingPolicy=PaddingProfileHash,timingPolicy=FullTimingProfileHash,seed=1,candidates=1,attempts=1});
        if(routeProcessMilliseconds!=DefaultRouteProcessMilliseconds)
            identity=BoardEdaData.Identity(new{schema="chdl.r1.eda.route-budget.v1",originalPlan=identity,routeProcessMilliseconds});
        var request=VerilogNativeWire.Request(immutable.CurrentModel);
        var verified=new VerilogAdmission().AdmitM17(immutable.CurrentModel,immutable.CurrentSources,request,cancellationToken);
        var regenerated=new VerilogEmitter().EmitM17(verified,request,cancellationToken);
        Require(regenerated.Map.Identity==immutable.ExpandedExport.Map.Identity&&regenerated.Manifest.Identity==immutable.ExpandedExport.Manifest.Identity&&regenerated.Files.Select(f=>f.Hash).SequenceEqual(immutable.ExpandedExport.Files.Select(f=>f.Hash)),"R1RegeneratedExport");
        ValidatePhysicalFiles(immutable,verified);
        return new(immutable,refresh,functional,files,identity,verified,routeProcessMilliseconds);
    }
    internal void Revalidate(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();var current=refresh(token);Validate(current,token);
        Require(CompleteIdentity(current)==CompleteIdentity(Input),"R1StaleCurrentInput");
        Require(Functional.Owned(BoardEdaInputBinding.Identity(current),token),"R1FunctionalOwnership");
        token.ThrowIfCancellationRequested();
    }
    private static string CompleteIdentity(BoardEdaInput input) => BoardEdaData.Identity(new {
        functionalInput=BoardEdaInputBinding.Identity(input),boardPlanHash=Hash(input.BoardPlanJson),
        exportMap=input.ExpandedExport.Map.Identity,exportManifest=input.ExpandedExport.Manifest.Identity,
        files=input.Files.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>new{path=p.Key,bytes=p.Value.Length,sha256=Hash(p.Value.Span)}) });
    private static void Validate(BoardEdaInput input,CancellationToken token)
    {
        Require(input.CurrentModel is not null && IrProfile.IsM17(input.CurrentModel.Profile),"R1NativeProfile");
        Require(input.CurrentSources is not null&&input.CurrentSources.Count<=64&&input.OriginalBuffers is not null&&input.Buffers is not null&&input.Buffers.Count<=64,"R1SourceLimit");
        _=SourceInventory(input.OriginalBuffers);_=SourceInventory(input.Buffers);HashShape(input.SourceProducerFingerprint);
        Require(IrVerifier.Verify(input.CurrentModel,input.CurrentSources,token).Count==0,"R1NativeVerification");
        foreach(var source in input.CurrentModel.Sources)
            Require(input.Buffers.TryGetValue(source.Path,out string? text)&&source.Hash==IrIdentity.Hash(text)&&source.Utf16Length==text.Length,"R1CurrentSource");
        Require(input.Files is not null&&input.Files.Count is >0 and <=128,"R1PlanMaterialLimit");
        Limit(input.BoardPlanJson,65_536);var plan=Parse(input.BoardPlanJson,65_536);
        Require(plan.GetProperty("schema").GetString()=="chdl.r1.board.plan.v1"&&plan.GetProperty("family").GetString()==Family&&
            plan.GetProperty("boardProfileSha256").GetString()==BoardProfileHash,"R1BoardPlan");
        var manifest=plan.GetProperty("files");Require(manifest.GetArrayLength()==input.Files.Count,"R1PlanMaterial");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        long total=0;
        foreach(var row in manifest.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();string path=row.GetProperty("path").GetString()!;EdaOfflinePlanner.CheckPath(path);Require(seen.Add(path),"R1PlanMaterial");
            Require(input.Files.TryGetValue(path,out var bytes)&&bytes.Length==row.GetProperty("bytes").GetInt32()&&Hash(bytes.Span)==row.GetProperty("sha256").GetString(),"R1PlanMaterial");
            Require((total=checked(total+bytes.Length))<=67_108_864,"R1PlanMaterialLimit");
        }
        Require(seen.SetEquals(input.Files.Keys),"R1PlanMaterial");
        Require(Hash(input.Files["board-profile.json"].Span)==BoardProfileHash,"R1BoardProfile");
        var actual=new VerilogEmission(input.ExpandedExport.Files,VerilogNativeWire.Parse(input.ExpandedExport.Map.Json,token),VerilogNativeWire.Parse(input.ExpandedExport.Manifest.Json,token));
        Require(actual.Map.Data.GetProperty("nativeCanonicalIr").GetString()==CanonicalIr.Serialize(input.CurrentModel,token),"R1ExportNative");
        foreach(var file in actual.Files)Require(input.Files.TryGetValue("verilog/"+file.Path,out var bytes)&&Hash(bytes.Span)==file.Hash,"R1ExportFiles");
        Require(Hash(input.Files["verilog/map.json"].Span)==Hash(actual.Map.Json)&&Hash(input.Files["verilog/manifest.json"].Span)==Hash(actual.Manifest.Json),"R1ExportFiles");
        foreach(var source in input.Buffers)Require(input.Files.TryGetValue("sources/"+source.Key,out var bytes)&&Hash(bytes.Span)==Hash(source.Value),"R1SourceMaterial");
        Require(Hash(input.Files["native/model.xml"].Span)==Hash(CanonicalIr.Serialize(input.CurrentModel,token)),"R1NativeMaterial");
        Require(input.CurrentModel.MemoryMetadata.Memories.Count==1&&input.CurrentModel.MemoryMetadata.Memories[0].Depth==4&&input.CurrentModel.MemoryMetadata.FifoContracts.Count==1&&input.CurrentModel.RegisterMetadata.Banks.Count==1,"R1BoardShape");
        Require(Hash(Resource("Board.FullTimingProfile.v1.json",65_536))==FullTimingProfileHash,"R1FullTimingPolicy");
        string policy=Resource("Board.IdentityPadding.v1.json",65_536);Require(Hash(policy)==PaddingProfileHash,"R1PaddingPolicy");
    }
    private static void ValidatePhysicalFiles(BoardEdaInput input,VerifiedVerilogModel verified)
    {
        var root=input.CurrentModel.Storage.Where(s=>s.Instance==input.CurrentModel.Root&&s.Kind is IrStorageKind.Input or IrStorageKind.Output).ToArray();
        Require(root.Length==3,"R1PhysicalPorts");
        string Port(string name)=>verified.Plan.Storage[root.Single(s=>s.Key[(s.Key.LastIndexOf('.')+1)..]==name).Id].Name;
        string wrapper="`default_nettype none\nmodule chdl_r1_board(input wire clk, output wire uart_tx, output wire pwm);\n"+
            verified.Plan.ModuleName+" dut (."+Port("clk")+"(clk), ."+Port("uart_tx")+"(uart_tx), ."+Port("pwm")+"(pwm));\nendmodule\n";
        const string pins="LOCATE COMP \"clk\" SITE \"P3\";\nLOCATE COMP \"uart_tx\" SITE \"J17\";\nLOCATE COMP \"pwm\" SITE \"L2\";\nIOBUF PORT \"clk\" IO_TYPE=LVCMOS33;\nIOBUF PORT \"uart_tx\" IO_TYPE=LVCMOS33;\nIOBUF PORT \"pwm\" IO_TYPE=LVCMOS33;\nFREQUENCY PORT \"clk\" 25 MHZ;\n";
        const string clock="create_clock -name root -period 40.000 [get_ports clk]\nset_clock_uncertainty -setup 0.600 [get_clocks root]\nset_clock_uncertainty -hold 0.600 [get_clocks root]\n";
        Require(Hash(input.Files["board/top.v"].Span)==Hash(wrapper)&&Hash(input.Files["board/pins.lpf"].Span)==Hash(pins)&&Hash(input.Files["board/clock.sdc"].Span)==Hash(clock),"R1PhysicalMaterial");
    }
    internal static string Resource(string name,int max)
    {
        using var stream=typeof(BoardEdaPlan).Assembly.GetManifestResourceStream(name)??throw Error("R1ProductResource");
        Require(stream.Length<=max,"R1ProductResource");var bytes=new byte[(int)stream.Length];stream.ReadExactly(bytes);return Utf8.GetString(bytes);
    }
}
