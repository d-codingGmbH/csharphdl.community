using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Verilog;

namespace CSharpHDL.Eda;

/// <summary>Pure source-bound physical lowering. A plan is immutable data, never proof that synthesis ran.</summary>
public sealed class MemorySynthesisPlan
{
    public const string FrozenProfileHash = "08e00401e9d915cbb0012a5ba29e819eba50267162d3d41a271fe933a361d90c";
    public const string GuardianHash = "3ff7a47d0d8288b4ae2794fdee35c3c9d1cf518cd6673e7a410dcf6620a135d6";
    public const string Top = "chdl_m16_memory";
    public const string PositiveScript = "read_verilog inputs/memory.v\nhierarchy -check -top chdl_m16_memory\nsynth_ecp5 -top chdl_m16_memory -nolutram\ncheck -assert\nwrite_json build/mapped.json\nwrite_verilog -norename -noattr build/mapped.v\ntee -o build/statistics.json stat -json\n";
    private const string FaultMetadataNormalization = "setattr -unset src\nrename -hide\nrename -enumerate\n";
    private readonly MemorySynthesisInput snapshot;
    private MemorySynthesisPlan(MemorySynthesisInput input, MemorySynthesisRequest request,
        MemorySynthesisKernel kernel, string sourceBytesHash, string physical, string goal, bool fault)
    {
        snapshot = input; Request = request; Kernel = kernel; SourceBytesHash = sourceBytesHash;
        Model = input.CurrentModel; ProfileHash = FrozenProfileHash; NativeCanonicalIr = CanonicalIr.Serialize(Model);
        NativeContentHash = IrIdentity.Hash(NativeCanonicalIr); ConfigurationHash = Model.ConfigurationHash;
        SourceCatalogHash = input.ExpandedExport.Map.Data.GetProperty("identity").GetProperty("model").GetProperty("sourceCatalogHash").GetString()!;
        ExpandedRtlHash = CanonicalJson.Hash(JsonData(input.ExpandedExport.Files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new { path = f.Path, sha256 = f.Hash, bytes = f.ByteLength })));
        ExpandedMapHash = input.ExpandedExport.Map.Identity; ExpandedManifestHash = input.ExpandedExport.Manifest.Identity;
        PhysicalVerilog = physical; PhysicalRtlHash = Hash(Encoding.UTF8.GetBytes(physical)); IsLogicMemoryFault = fault;
        Script = fault ? PositiveScript.Replace("-nolutram", "-nobram -nolutram", StringComparison.Ordinal)
            .Replace("check -assert\n", "check -assert\n" + FaultMetadataNormalization, StringComparison.Ordinal) : PositiveScript;
        ScriptHash = Hash(Encoding.UTF8.GetBytes(Script)); GoalJson = goal; GoalHash = CanonicalJson.Hash(CanonicalJson.Parse(goal));
        Data = JsonData(new { schema = "chdl.m16.memory-synthesis.plan.v1", request, profileHash = ProfileHash,
            nativeContentHash = NativeContentHash, configurationHash = ConfigurationHash, sourceCatalogHash = SourceCatalogHash,
            sourceBytesHash = SourceBytesHash, expandedRtlHash = ExpandedRtlHash, expandedMapHash = ExpandedMapHash,
            expandedManifestHash = ExpandedManifestHash, physicalRtlHash = PhysicalRtlHash, scriptHash = ScriptHash,
            goalHash = GoalHash, faultControl = fault ? "ExplicitLogicMemoryFallback" : "None",
            kernel = new { memoryId = kernel.Memory.Id, instance = kernel.Memory.Instance, wordTypeId = kernel.Memory.WordTypeId,
                depthBindingId = kernel.Memory.DepthBindingId, imageId = kernel.Image.Id, readPortId = kernel.ReadPort.Id,
                writePortId = kernel.WritePort.Id, clockId = kernel.ClockId, resetId = kernel.ResetId, enableId = kernel.EnableId,
                writeId = kernel.WriteId, addressId = kernel.AddressId, writeDataId = kernel.WriteDataId, readQId = kernel.ReadQId,
                mode = kernel.ReadPort.CollisionMode.ToString(), depth = 1024, wordBits = 18 } });
        if (fault)
        {
            // This explicit qualification control changes debug metadata and private names only.
            // Port names, top, cell kinds, connections, parameters and the immutable goal are retained.
            var fields = Data.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
            fields.Add("metadataNormalization", JsonData(new { stage = "AfterSynthesisAndCheckBeforeMappedSerialization",
                commands = new[] { "setattr -unset src", "rename -hide", "rename -enumerate" },
                purpose = "RemoveDebugSourceAttributesAndShortenPrivateObjectNames", changesConnectivity = false,
                changesInitialization = false, changesMode = false, changesGoal = false }));
            Data = JsonData(fields);
        }
        Identity = CanonicalJson.Hash(Data);
    }
    public MemorySynthesisRequest Request { get; }
    public MemorySynthesisKernel Kernel { get; }
    public HardwareModel Model { get; }
    public JsonElement Data { get; }
    public string Json => CanonicalJson.Canonical(Data);
    public string Identity { get; }
    public string ProfileHash { get; }
    public string NativeCanonicalIr { get; }
    public string NativeContentHash { get; }
    public string ConfigurationHash { get; }
    public string SourceCatalogHash { get; }
    public string SourceBytesHash { get; }
    public string ExpandedRtlHash { get; }
    public string ExpandedMapHash { get; }
    public string ExpandedManifestHash { get; }
    public string PhysicalVerilog { get; }
    public string PhysicalRtlHash { get; }
    public string GoalJson { get; }
    public string GoalHash { get; }
    public string Script { get; }
    public string ScriptHash { get; }
    public bool IsLogicMemoryFault { get; }

    internal void Revalidate(CancellationToken token)
    {
        var actual = Generate(snapshot, Request, token);
        if (IsLogicMemoryFault) actual = CreateLogicMemoryFault(actual, token);
        if (actual.Identity != Identity || actual.GoalHash != GoalHash) throw Error("PlanChanged");
    }

    internal IReadOnlyDictionary<string, ReadOnlyMemory<byte>> MaterializeInputs(CancellationToken token = default)
    {
        // Size all generated buffers before allocating them; raw sources already belong to the immutable plan snapshot.
        var texts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["planning/native.xml"] = NativeCanonicalIr, ["planning/export-map.json"] = snapshot.ExpandedExport.Map.Json,
            ["planning/export-manifest.json"] = snapshot.ExpandedExport.Manifest.Json, ["planning/profile.json"] = snapshot.SynthesisProfileJson,
            ["planning/source-catalog.json"] = CanonicalJson.Canonical(JsonData(Model.Sources.OrderBy(f => f.Path, StringComparer.Ordinal)
                .Select((f, i) => new { path = f.Path, hash = f.Hash, utf16Length = f.Utf16Length,
                    material = "inputs/sources/" + i.ToString("D2", CultureInfo.InvariantCulture) + ".cs",
                    rawHash = Hash(snapshot.SourceBytes[f.Path].Span), bytes = snapshot.SourceBytes[f.Path].Length })))
        };
        long total = 0;
        foreach (var text in texts.Values) { token.ThrowIfCancellationRequested(); total = checked(total + Encoding.UTF8.GetByteCount(text)); }
        foreach (var raw in snapshot.SourceBytes.Values) total = checked(total + raw.Length);
        foreach (var file in snapshot.ExpandedExport.Files) total = checked(total + file.ByteLength);
        if (total > 33554432) throw Error("MaterialBytes");
        var result = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        foreach (var pair in texts) { token.ThrowIfCancellationRequested(); result.Add(pair.Key, Encoding.UTF8.GetBytes(pair.Value)); }
        int index = 0;
        foreach (var pair in snapshot.SourceBytes.OrderBy(p => p.Key, StringComparer.Ordinal))
        { token.ThrowIfCancellationRequested(); result.Add("inputs/sources/" + (index++).ToString("D2", CultureInfo.InvariantCulture) + ".cs", pair.Value); }
        foreach (var file in snapshot.ExpandedExport.Files)
        { token.ThrowIfCancellationRequested(); result.Add("inputs/expanded/" + file.Path, file.GetBytes()); }
        return new ReadOnlyDictionary<string, ReadOnlyMemory<byte>>(result);
    }

    public static MemorySynthesisPlan Generate(MemorySynthesisInput input, MemorySynthesisRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested(); CheckLabel(request.OwnerId); CheckLabel(request.CandidateId);
        if (request.Implementation != "BlockRamRequired") throw Error("ImplementationIntent");
        CheckProfile(input.SynthesisProfileJson);
        if (!IrProfile.IsM16(input.CurrentModel.Profile)) throw Error("NativeProfile");
        var model = input.CurrentModel;
        if (model.Sources.Count is < 1 or > 16 || input.CurrentSources.Count != model.Sources.Count || input.SourceBytes.Count != model.Sources.Count)
            throw Error("SourceCatalog");
        var bytes = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        var current = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal); long sourceTotal = 0;
        foreach (var file in model.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!input.CurrentSources.TryGetValue(file.Path, out var actual) || actual.Path != file.Path || actual.Hash != file.Hash || actual.Utf16Length != file.Utf16Length ||
                !input.SourceBytes.TryGetValue(file.Path, out var raw) || raw.Length is < 1 or > 1048576 || (sourceTotal += raw.Length) > 16777216)
                throw Error("StaleSource");
            string text;
            try { text = new UTF8Encoding(false, true).GetString(raw.Span); }
            catch (DecoderFallbackException) { throw Error("SourceEncoding"); }
            if (text.Length > 0 && text[0] == '\ufeff') text = text[1..];
            if (text.Length != file.Utf16Length || IrIdentity.Hash(text) != file.Hash) throw Error("StaleSource");
            bytes.Add(file.Path, raw.ToArray()); current.Add(file.Path, file);
        }
        // Actual neutral admission and emission independently rederive all scalar and memory origin facts.
        var requestRtl = VerilogMemoryWire.Request(model);
        var verified = new VerilogAdmission().AdmitM16(model, current, requestRtl, cancellationToken);
        var expected = new VerilogEmitter().EmitM16(verified, requestRtl, cancellationToken);
        if (input.ExpandedExport.Map.Identity != expected.Map.Identity || input.ExpandedExport.Manifest.Identity != expected.Manifest.Identity ||
            input.ExpandedExport.Files.Count != expected.Files.Count || !input.ExpandedExport.Files.OrderBy(f => f.Path, StringComparer.Ordinal)
                .Zip(expected.Files.OrderBy(f => f.Path, StringComparer.Ordinal)).All(p => p.First.Path == p.Second.Path && p.First.Hash == p.Second.Hash && p.First.ByteLength == p.Second.ByteLength))
            throw Error("ExpandedExportMismatch");
        var kernel = Derive(model, request.MemoryId, cancellationToken);
        string sourceHash = CanonicalJson.Hash(JsonData(bytes.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { path = p.Key, sha256 = Hash(p.Value.Span), bytes = p.Value.Length })));
        var snapshot = new MemorySynthesisInput(model, new ReadOnlyDictionary<string, IrSourceFile>(current), new ReadOnlyDictionary<string, ReadOnlyMemory<byte>>(bytes), expected, input.SynthesisProfileJson);
        string physical = Lower(kernel, false, cancellationToken);
        string goal = CanonicalJson.Canonical(JsonData(new { schema = "chdl.m16.memory-synthesis.goal.v1", implementation = "BlockRamRequired",
            profileHash = FrozenProfileHash, modelId = model.Id, nativeContentHash = IrIdentity.Hash(CanonicalIr.Serialize(model, cancellationToken)),
            configurationHash = model.ConfigurationHash, sourceBytesHash = sourceHash, expandedMapHash = expected.Map.Identity,
            expandedManifestHash = expected.Manifest.Identity, memoryId = kernel.Memory.Id, instance = kernel.Memory.Instance,
            wordTypeId = kernel.Memory.WordTypeId, depthBindingId = kernel.Memory.DepthBindingId, imageId = kernel.Image.Id,
            mode = kernel.ReadPort.CollisionMode.ToString(), positivePhysicalRtlHash = Hash(Encoding.UTF8.GetBytes(physical)),
            exactly = new { DP16KD = 1 }, maximum = new { LUT4 = 128, TRELLIS_FF = 64, CCU2C = 16, PFUMX = 128, L6MUX21 = 64, VLO = 1, VHI = 1 }, maximumReachableCells = 512,
            mappedFunctional = "NotEvaluated", timing = "NotEvaluated", device = "NotEvaluated" }));
        cancellationToken.ThrowIfCancellationRequested(); return new(snapshot, request, kernel, sourceHash, physical, goal, false);
    }

    /// <summary>Qualification-only valid logic-memory mutant; the original immutable block-memory goal is retained.</summary>
    public static MemorySynthesisPlan CreateLogicMemoryFault(MemorySynthesisPlan positive, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(positive); cancellationToken.ThrowIfCancellationRequested();
        if (positive.IsLogicMemoryFault) throw Error("FaultOfFault");
        return new(positive.snapshot, positive.Request, positive.Kernel, positive.SourceBytesHash,
            Lower(positive.Kernel, true, cancellationToken), positive.GoalJson, true);
    }

    public static MemorySynthesisPlan ParseForInputs(string json, MemorySynthesisInput input,
        MemorySynthesisRequest request, CancellationToken cancellationToken = default)
    {
        var actual = Generate(input, request, cancellationToken);
        var data = CanonicalJson.Parse(json, 262144);
        if (CanonicalJson.Canonical(data) != actual.Json) throw Error("PlanMismatch");
        return actual;
    }

    /// <summary>Checks closed data bindings only. Even a matching serialized context grants no producer authority.</summary>
    public void ValidateVerificationContext(JsonElement context, IReadOnlyDictionary<string, string> rawHashes)
    {
        string[] fields = ["schema","planHash","goalHash","profileHash","registrationHash","guardianHash","ownerId","candidateId","attemptId","processCode","exitCode","terminationConfirmed","artifacts"];
        if (context.ValueKind != JsonValueKind.Object || context.EnumerateObject().Count() != fields.Length || context.EnumerateObject().Any(p => !fields.Contains(p.Name, StringComparer.Ordinal)) ||
            context.GetProperty("schema").GetString() != "chdl.m16.memory-synthesis.context.v1" || context.GetProperty("planHash").GetString() != Identity ||
            context.GetProperty("goalHash").GetString() != GoalHash || context.GetProperty("profileHash").GetString() != ProfileHash ||
            context.GetProperty("guardianHash").GetString() != GuardianHash || context.GetProperty("ownerId").GetString() != Request.OwnerId ||
            context.GetProperty("candidateId").GetString() != Request.CandidateId || !IsHash(context.GetProperty("registrationHash").GetString()) ||
            !Guid.TryParseExact(context.GetProperty("attemptId").GetString(), "D", out _) || context.GetProperty("processCode").GetString() != "ProcessCompleted" ||
            context.GetProperty("exitCode").ValueKind != JsonValueKind.Number || context.GetProperty("exitCode").GetInt32() != 0 || !context.GetProperty("terminationConfirmed").GetBoolean()) throw Error("VerificationContext");
        var artifacts = context.GetProperty("artifacts");
        string[] names = ["mappedJson","statisticsJson","mappedVerilog","stdout","stderr"];
        if (artifacts.ValueKind != JsonValueKind.Object || artifacts.EnumerateObject().Count() != names.Length || rawHashes.Count != names.Length) throw Error("ArtifactClosure");
        foreach (string name in names)
        {
            if (!artifacts.TryGetProperty(name, out var row) || row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 2 ||
                !row.TryGetProperty("sha256", out var hash) || !row.TryGetProperty("bytes", out var size) || !rawHashes.TryGetValue(name, out string? expected) ||
                hash.GetString() != expected || !IsHash(expected) || size.GetInt64() < 0 || size.GetInt64() > 67108864) throw Error("ArtifactClosure");
        }
    }

    internal static void CheckProfile(string json)
    {
        if (json is null || Encoding.UTF8.GetByteCount(json) > 262144 || Hash(Encoding.UTF8.GetBytes(json)) != FrozenProfileHash) throw Error("SynthesisProfile");
    }
    internal static JsonElement JsonData(object value) => CanonicalJson.Parse(JsonSerializer.Serialize(value), 16777216);
    internal static string Hash(ReadOnlySpan<byte> value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    internal static bool IsHash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static EdaJobException Error(string code) => EdaJobFiles.Error("M16" + code);
    private static void CheckLabel(string label) { if (string.IsNullOrEmpty(label) || label.Length > 128 || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) throw Error("RequestIdentity"); }

    private static MemorySynthesisKernel Derive(HardwareModel model, string memoryId, CancellationToken token)
    {
        var metadata = model.MemoryMetadata;
        if (metadata.Memories.Count != 1 || metadata.FifoContracts.Count != 0 || model.Processes.Any(p => p.Kind != IrProcessKind.Combinational)) throw Error("PhysicalSubset");
        var m = metadata.Memories.Single();
        if (m.Id != memoryId || m.Kind != MemoryKind.Ram || m.Depth != 1024 || metadata.ReadPorts.Count != 1 || metadata.WritePorts.Count != 1 || metadata.Images.Count != 1) throw Error("PhysicalGeometry");
        var r = metadata.ReadPorts.Single(); var w = metadata.WritePorts.Single(); var image = metadata.Images.Single();
        var type = model.Metadata.Types.Single(t => t.Id == m.WordTypeId).Type;
        if (type.Width != 18 || type.Signed || type.Domain != IrDomain.Bits4 || image.Policy != MemoryImagePolicy.ExplicitWords || image.ImageWords.Count != 1024 ||
            image.ImageWords.Any(word => word.Length != 18 || word.Any(c => c is not ('0' or '1'))) || r.CollisionMode is null) throw Error("PhysicalImage");
        var storage = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var alias = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
        string Canon(string id) { int n = 0; while (alias.TryGetValue(id, out var from)) { if (++n > 256) throw Error("AliasCycle"); id = from; } return id; }
        string Input(string id, IrType expected)
        { id = Canon(id); if (!storage.TryGetValue(id, out var s) || s.Instance != model.Root || s.Kind != IrStorageKind.Input || !s.Type.Equals(expected)) throw Error("PhysicalPort"); return id; }
        string clock = Input(r.ClockId, IrType.Logic), reset = Input(r.ResetId, IrType.Logic), enable = Input(r.EnableId, IrType.Logic);
        string address = Input(r.AddressId, new IrType(10)), data = Input(w.DataId, new IrType(18));
        if (Canon(w.ClockId) != clock || Canon(w.ResetId) != reset || Canon(w.AddressId) != address) throw Error("SharedPortRelation");
        var expressions = model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var drives = new Dictionary<string, string>(StringComparer.Ordinal); var locals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in model.Processes)
        foreach (var statement in p.Body)
        {
            token.ThrowIfCancellationRequested();
            if (statement.Kind == IrStatementKind.AssignLocal) { if (!locals.TryAdd(statement.Target, statement.Value)) throw Error("PhysicalCombinationalSubset"); }
            else if (statement.Kind == IrStatementKind.Drive) { if (!drives.TryAdd(Canon(statement.Target), statement.Value)) throw Error("PhysicalCombinationalSubset"); }
            else throw Error("PhysicalCombinationalSubset");
        }
        var used = new HashSet<string>(StringComparer.Ordinal); var resolving = new HashSet<string>(StringComparer.Ordinal);
        string Expr(string id, int depth = 0)
        {
            token.ThrowIfCancellationRequested(); if (depth > 64 || !resolving.Add(id)) throw Error("PhysicalExpression");
            try
            {
                if (!expressions.TryGetValue(id, out var e)) throw Error("PhysicalExpression"); used.Add(id);
                if (e.Op == IrOp.Local && locals.TryGetValue(e.Target, out var value)) return Expr(value, depth + 1);
                if (e.Op is IrOp.Read or IrOp.Q) return Canon(e.Target);
                if (e.Op == IrOp.And && e.Type.Equals(IrType.Logic))
                { var a = Expr(e.Arguments[0], depth + 1); var b = Expr(e.Arguments[1], depth + 1); return "and:" + string.Join(":", new[] { a, b }.OrderBy(x => x, StringComparer.Ordinal)); }
                throw Error("PhysicalExpression");
            }
            finally { resolving.Remove(id); }
        }
        string writeEnable = Canon(w.EnableId);
        if (!drives.TryGetValue(writeEnable, out string? writeExpression)) throw Error("CommonEnableRelation");
        var eWrite = expressions[writeExpression];
        while (eWrite.Op == IrOp.Local && locals.TryGetValue(eWrite.Target, out var local)) eWrite = expressions[local];
        if (eWrite.Op != IrOp.And || eWrite.Arguments.Count != 2) throw Error("CommonEnableRelation");
        string left = Expr(eWrite.Arguments[0]), right = Expr(eWrite.Arguments[1]);
        string write = left == enable ? right : right == enable ? left : throw Error("CommonEnableRelation");
        write = Input(write, IrType.Logic);
        _ = Expr(writeExpression);
        if (new[] { clock, reset, enable, write, address, data }.Distinct(StringComparer.Ordinal).Count() != 6) throw Error("PhysicalPortAlias");
        foreach (var drive in drives)
        {
            string value = Expr(drive.Value);
            if (drive.Key == writeEnable) continue;
            if (storage[drive.Key].Kind != IrStorageKind.Output || value != r.ResultRegisterId) throw Error("ExtraPhysicalLogic");
        }
        if (model.Expressions.Any(e => !used.Contains(e.Id)) || model.Storage.Count(s => s.Kind == IrStorageKind.Register) != 1 ||
            model.Storage.Any(s => s.Kind == IrStorageKind.Register && s.Id != r.ResultRegisterId) ||
            model.Storage.Any(s => s.Kind == IrStorageKind.Input && s.Instance == model.Root && !new[] { clock, reset, enable, write, address, data }.Contains(s.Id, StringComparer.Ordinal))) throw Error("ExtraPhysicalState");
        return new(m, r, w, image, type, clock, reset, enable, write, address, data, r.ResultRegisterId);
    }

    private static string Lower(MemorySynthesisKernel kernel, bool fault, CancellationToken token)
    {
        var b = new StringBuilder(65536);
        b.Append("// Source-bound M16 physical lowering; primitive behavior, timing and device operation are not evaluated.\nmodule chdl_m16_memory(input wire clk, reset, enable, write, input wire [9:0] address, input wire [17:0] write_data, output reg [17:0] read_data);\n");
        b.Append(fault ? "(* ram_style = \"logic\" *) " : "(* ram_style = \"block\" *) "); b.Append("reg [17:0] memory [0:1023];\ninitial begin\n  read_data = 18'bxxxxxxxxxxxxxxxxxx;\n");
        for (int i = 0; i < 1024; i++)
        { token.ThrowIfCancellationRequested(); b.Append("  memory[").Append(i.ToString(CultureInfo.InvariantCulture)).Append("] = 18'b").Append(kernel.Image.ImageWords[i]).Append(";\n"); }
        b.Append("end\nalways @(posedge clk) begin\n  if (reset) read_data <= 18'b0;\n  else if (enable) begin\n    if (write) memory[address] <= write_data;\n");
        b.Append(kernel.ReadPort.CollisionMode switch
        {
            MemoryCollisionPolicy.ReadFirst => "    read_data <= memory[address];\n",
            MemoryCollisionPolicy.WriteFirst => "    read_data <= write ? write_data : memory[address];\n",
            MemoryCollisionPolicy.NoChange => "    if (!write) read_data <= memory[address];\n",
            _ => throw Error("CollisionMode")
        });
        b.Append("  end\nend\nendmodule\n"); return b.ToString();
    }
}
