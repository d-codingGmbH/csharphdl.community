using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Runner.Native;
using CSharpHDL.Verilog;

namespace CSharpHDL.ReferenceWorkflows;

/// <summary>Passive, source-bound R1 materialization. Files and JSON are data;
/// parsing/copying them grants no execution, live receipt or device authority.</summary>
public sealed class BoardBundle
{
    private readonly Dictionary<string, byte[]> files;
    internal BoardBundle(string planJson, Dictionary<string, byte[]> files, HardwareModel model, VerilogEmission emission)
    { PlanJson = planJson; this.files = files.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal); Model=model;Emission=emission; }
    internal HardwareModel Model { get; }
    internal VerilogEmission Emission { get; }
    public string PlanJson { get; }
    public string PlanSha256 => BoardWorkflow.Hash(Encoding.UTF8.GetBytes(PlanJson));
    public IReadOnlyDictionary<string, byte[]> Files => new ReadOnlyDictionary<string, byte[]>(
        files.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal));
}

public sealed class BoardException(string code, string message) : Exception(message)
{ public string Code { get; } = code; }

/// <summary>Additive M17 R1 family. Planning is pure; historical physical
/// CounterUART and M16 memory adapters are never used as R1 execution proof.</summary>
public static partial class BoardWorkflow
{
    public const string Profile = "m17-colorlight-i9-v71-r1-logic-v1";
    public const string Family = "m17-r1-source-bound-board-v1";
    public const string BoardProfileSha256 = "4de328c5271e85e4c93141093007c1ae0a2d19f1dcc878c487ae0e3d0b335b6a";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static BoardBundle CreatePlan(NativeModelSnapshot snapshot, string boardProfileJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot); ArgumentNullException.ThrowIfNull(boardProfileJson);
        cancellationToken.ThrowIfCancellationRequested();
        if (boardProfileJson.Length > 65_536 || Utf8.GetByteCount(boardProfileJson) > 65_536 ||
            Hash(Utf8.GetBytes(boardProfileJson)) != BoardProfileSha256)
            throw Error("BoardProfile", "The exact frozen R1 board profile bytes are required.");
        byte[] embeddedProfile = Resource("Board.BoardProfile.v1.json", 65_536);
        if (Hash(embeddedProfile) != BoardProfileSha256 || !embeddedProfile.AsSpan().SequenceEqual(Utf8.GetBytes(boardProfileJson)))
            throw Error("ProductProfile", "The installed R1 profile resource differs from the requested frozen profile.");
        // Reuse the complete current-buffer/catalog join, including generated
        // documentation which need not be an executable native source file.
        var admitted = NativeWire.Prepare(snapshot, cancellationToken);
        var model = admitted.Model.Model;
        if (!IrProfile.IsM17(model.Profile) || model.ConfigurationHash != snapshot.CurrentConfigurationHash ||
            IrIdentity.Hash(snapshot.Descriptor.CanonicalIr) != snapshot.CurrentContentHash)
            throw Error("StaleContext", "Current native/source/configuration identities do not agree.");
        // This first physical profile selects the reviewed UART217/master source
        // program, not merely any model with the same number of ports/words.
        // Editing syntax remains supported for native/HDL workflows; a different
        // physical program requires its own independently qualified handoff.
        using var selection = JsonDocument.Parse(Resource("Board.SourceInputs.v1.json", 65_536));
        var selectedSources = selection.RootElement.GetProperty("sources").EnumerateArray().ToArray();
        if (snapshot.OriginalBuffers.Count != selectedSources.Length || selectedSources.Any(s =>
            !snapshot.OriginalBuffers.TryGetValue(s.GetProperty("path").GetString()!, out var text) ||
            Hash(Utf8.GetBytes(text)) != s.GetProperty("sha256").GetString()))
            throw Error("BoardSourceSelection", "The first R1 board profile requires its exact reviewed UART217/master source selection.");
        var root = model.Storage.Where(s => s.Instance == model.Root && s.Kind is IrStorageKind.Input or IrStorageKind.Output)
            .OrderBy(s => s.Key, StringComparer.Ordinal).ToArray();
        static string PortKey(IrStorage storage) => storage.Key[(storage.Key.LastIndexOf('.') + 1)..];
        if (root.Length != 3 || root.Any(s => s.Type.Width != 1 || s.Type.Domain != IrDomain.Logic4) ||
            !root.Any(s => PortKey(s) == "clk" && s.Kind == IrStorageKind.Input) ||
            !root.Any(s => PortKey(s) == "uart_tx" && s.Kind == IrStorageKind.Output) ||
            !root.Any(s => PortKey(s) == "pwm" && s.Kind == IrStorageKind.Output))
            throw Error("BoardPorts", "R1 requires exactly clk input and uart_tx/pwm scalar Logic4 outputs.");
        if (model.MemoryMetadata.Memories.Count != 1 || model.MemoryMetadata.FifoContracts.Count != 1 ||
            model.MemoryMetadata.Memories[0].Depth != 4 || model.MemoryMetadata.FifoContracts[0].Capacity != 4 ||
            model.RegisterMetadata.Banks.Count != 1 || model.RegisterMetadata.Contracts.Count != 1 ||
            model.RegisterMetadata.Words.Count != 16)
            throw Error("BoardShape", "The selected R1 plan requires one actual four-word FIFO and one sixteen-word register bank.");
        var request = VerilogNativeWire.Request(model);
        var verified = new VerilogAdmission().AdmitM17(model, snapshot.Sources, request, cancellationToken);
        if (verified.Plan.Memories.Count != 1 || verified.Plan.Memories.Values.Single().WordType.Width != 8)
            throw Error("BoardMemory", "The actual admitted R1 FIFO must contain four eight-bit entries.");
        var emission = new VerilogEmitter().EmitM17(verified, request, cancellationToken);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Add(string name, byte[] bytes)
        {
            if (name.Length > 256 || name.StartsWith('/') || name.Contains('\\') || name.Split('/').Any(p => p is "" or "." or "..") ||
                files.Count >= 128 || bytes.Length > 16_777_216 || files.Values.Sum(b => (long)b.Length) + bytes.Length > 67_108_864 || !files.TryAdd(name, bytes))
                throw Error("PlanLimit", "The complete owned R1 plan exceeds its finite artifact shape.");
        }
        foreach (var file in emission.Files) Add("verilog/" + file.Path, file.GetBytes());
        Add("verilog/map.json", Utf8.GetBytes(emission.Map.Json));
        Add("verilog/manifest.json", Utf8.GetBytes(emission.Manifest.Json));
        Add("native/model.xml", Utf8.GetBytes(snapshot.Descriptor.CanonicalIr));
        foreach (var source in snapshot.Buffers.OrderBy(p => p.Key, StringComparer.Ordinal)) Add("sources/" + source.Key, Utf8.GetBytes(source.Value));
        Add("board-profile.json", embeddedProfile);
        Add("profile.json", Resource("Board.NativeProfile.v1.json", 1_048_576));
        Add("reference.json", Resource("Board.NativeReference.v1.json", 1_048_576));
        string Port(string key) => verified.Plan.Storage[root.Single(s => PortKey(s) == key).Id].Name;
        string wrapper = "`default_nettype none\nmodule chdl_r1_board(input wire clk, output wire uart_tx, output wire pwm);\n" +
            verified.Plan.ModuleName + " dut (." + Port("clk") + "(clk), ." + Port("uart_tx") + "(uart_tx), ." + Port("pwm") + "(pwm));\nendmodule\n";
        Add("board/top.v", Utf8.GetBytes(wrapper));
        Add("board/pins.lpf", Utf8.GetBytes("LOCATE COMP \"clk\" SITE \"P3\";\nLOCATE COMP \"uart_tx\" SITE \"J17\";\nLOCATE COMP \"pwm\" SITE \"L2\";\nIOBUF PORT \"clk\" IO_TYPE=LVCMOS33;\nIOBUF PORT \"uart_tx\" IO_TYPE=LVCMOS33;\nIOBUF PORT \"pwm\" IO_TYPE=LVCMOS33;\nFREQUENCY PORT \"clk\" 25 MHZ;\n"));
        Add("board/clock.sdc", Utf8.GetBytes("create_clock -name root -period 40.000 [get_ports clk]\nset_clock_uncertainty -setup 0.600 [get_clocks root]\nset_clock_uncertainty -hold 0.600 [get_clocks root]\n"));
        cancellationToken.ThrowIfCancellationRequested();
        using var profile = JsonDocument.Parse(boardProfileJson);
        string plan = JsonSerializer.Serialize(new
        {
            schema = "chdl.r1.board.plan.v1", family = Family, profile = Profile, status = "Planned",
            qualified = false, edaInvocations = 0, deviceActions = 0,
            boardProfileSha256 = BoardProfileSha256,
            source = new { snapshot.CurrentContentHash, snapshot.CurrentConfigurationHash, snapshot.SourceProducerFingerprint,
                snapshot.Generation, nativeProfile = model.Profile.Id, nativeSchema = model.Profile.Schema,
                root = model.Root, registers = model.RegisterMetadata.Contracts.Single().Sha256,
                sourceSelectionSha256 = Hash(Resource("Board.SourceInputs.v1.json", 65_536)),
                originals = snapshot.OriginalBuffers.Keys.Order(StringComparer.Ordinal).ToArray() },
            export = new { request = request.Data, topModule = verified.Plan.ModuleName, physicalTop = "chdl_r1_board",
                define = "SYNTHESIS", mapIdentity = emission.Map.Identity, manifestIdentity = emission.Manifest.Identity },
            target = profile.RootElement.GetProperty("target"), constraints = profile.RootElement.GetProperty("constraints"),
            resourceBudget = profile.RootElement.GetProperty("resourceBudget"), executionLimits = profile.RootElement.GetProperty("executionLimits"),
            requiredBeforeBuildSuccess = new[] { "CurrentInstalledSource", "IndependentNativeBothHdlAndBinaryGoals", "ExactTools",
                "LogicMemoryMapping", "CausalComponents", "CompleteRouteSetupHoldAndCoverage", "LocalBitstream" },
            files = files.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { path = p.Key, bytes = p.Value.Length, sha256 = Hash(p.Value) }).ToArray(),
            buildExecution = "RequiresLiveSourceAndFunctionalQualification", physicalClockCalibration = "NotEvaluated", carrier = "Unverified"
        });
        if (Utf8.GetByteCount(plan) > 65_536) throw Error("PlanBytes", "R1 plan record exceeds64KiB.");
        return new(plan, files, model, emission);
    }

    /// <summary>Data alone cannot supply current source or actual owned functional authority.</summary>
    public static void Build(string planJson, string expectedPlanSha256, string toolRegistrationJson, string output)
        => throw Error("BuildNotQualified", "Use the source-aware build overload with freshly bound goals, actual current providers and verified installed tools.");

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static byte[] Resource(string name, int cap)
    {
        using var stream = typeof(BoardWorkflow).Assembly.GetManifestResourceStream(name) ?? throw Error("ProductResource", "Missing installed R1 resource.");
        if (stream.Length > cap) throw Error("ProductResource", "Installed R1 resource exceeds its bound.");
        var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes); return bytes;
    }
    private static BoardException Error(string code, string message) => new(code, message);
}
