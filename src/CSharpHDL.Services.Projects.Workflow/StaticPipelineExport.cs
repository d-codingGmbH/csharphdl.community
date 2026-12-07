using System.Text.Json;
using CSharpHDL.Clocks;
using CSharpHDL.Compiler;
using CSharpHDL.Model;
using CSharpHDL.Verilog;
using CSharpHDL.Vhdl;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CSharpHDL.Services.Projects.Workflow;

public sealed class StaticPipelineOutputs
{
    internal StaticPipelineOutputs(StaticPipelineProof proof, HardwareModel model,
        IReadOnlyDictionary<string, IrSourceFile> currentSources, VerifiedVerilogModel verilogPlan,
        VerilogDocument verilogRequest, VerilogEmission verilog, VerifiedVhdlModel vhdlPlan,
        VhdlDocument vhdlRequest, VhdlEmission vhdl)
    {
        Proof = proof;
        Model = model;
        CurrentSources = currentSources;
        VerilogPlan = verilogPlan;
        VerilogRequest = verilogRequest;
        Verilog = verilog;
        VhdlPlan = vhdlPlan;
        VhdlRequest = vhdlRequest;
        Vhdl = vhdl;
    }

    public StaticPipelineProof Proof { get; }
    public HardwareModel Model { get; }
    public IReadOnlyDictionary<string, IrSourceFile> CurrentSources { get; }
    public VerifiedVerilogModel VerilogPlan { get; }
    public VerilogDocument VerilogRequest { get; }
    public VerilogEmission Verilog { get; }
    public VerifiedVhdlModel VhdlPlan { get; }
    public VhdlDocument VhdlRequest { get; }
    public VhdlEmission Vhdl { get; }
}

/// <summary>Source-authenticated admission entry point for the explicit static pipeline profile.</summary>
public static class StaticPipelineExport
{
    /// <summary>Binds current lexical inputs separately from source-generated default-value metadata.</summary>
    public static string SourceOptionsHash(CSharpCompilation originals)
    {
        ArgumentNullException.ThrowIfNull(originals);
        var trees = originals.SyntaxTrees.Take(9).ToArray();
        if (trees.Length is < 1 or > 8)
            throw new StaticPipelineException("ResourceLimit", "The current pipeline selection allows up to eight original source trees.");
        var rows = trees.OrderBy(tree => tree.FilePath, StringComparer.Ordinal).Select(tree =>
        {
            if (tree.FilePath.Length is < 1 or > 4096 || tree.Options is not CSharpParseOptions options ||
                options.LanguageVersion != LanguageVersion.CSharp14 || options.Kind != SourceCodeKind.Regular ||
                options.Features.Any())
                throw new StaticPipelineException("PipelineUnsupportedSchedule", "The selected source options require ordinary C#14 without feature overrides.");
            var defines = options.PreprocessorSymbolNames.Take(65).OrderBy(symbol => symbol, StringComparer.Ordinal).ToArray();
            if (defines.Length > 64 || defines.Any(symbol => symbol.Length > 128))
                throw new StaticPipelineException("ResourceLimit", "Source define inventory exceeds the fixed selection budget.");
            return new { path = tree.FilePath, language = options.LanguageVersion.ToString(), defines };
        }).ToArray();
        return IrIdentity.Hash(JsonSerializer.Serialize(rows));
    }

    public static StaticPipelineOutputs Emit(CSharpCompilation originals, ModelDescriptor descriptor, StaticPipelineReview review,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        token.ThrowIfCancellationRequested();
        var optionsHash = SourceOptionsHash(originals);
        var current = ClockedCurrentSources.Revalidate(originals, descriptor, token: token);
        if (optionsHash != review.SourceOptionsHash)
        {
            var owner = current.Model.Instances.Single(i => i.Instance == current.Model.Root);
            throw new StaticPipelineException("PipelineStaleContract", "Current lexical source selection or defines differ.",
                owner.Id, owner.Id, owner.Source);
        }
        var proof = StaticPipelineInspector.Admit(descriptor, current.Sources, review, token);
        // Existing M30 renderers consume the same verified model/source bytes.
        // Neither backend sees a request if the new selected schedule gate rejects.
        var model = current.Model;
        var verilogRequest = VerilogClockedWire.Request(model);
        var vhdlRequest = VhdlClockedWire.Request(model);
        var verilogPlan = new VerilogAdmission().AdmitM30(model, current.Sources, verilogRequest, token);
        var vhdlPlan = new VhdlAdmission().AdmitM30(model, current.Sources, vhdlRequest, token);
        var verilog = new VerilogEmitter().EmitM30(verilogPlan, verilogRequest, token);
        var vhdl = new VhdlEmitter().EmitM30(vhdlPlan, vhdlRequest, token);
        foreach (var record in new[] { verilog.Map.Data, verilog.Manifest.Data, vhdl.Map.Data, vhdl.Manifest.Data })
        {
            var emitted = record.GetProperty("identity").GetProperty("model");
            if (emitted.GetProperty("modelId").GetString() != proof.ModelId ||
                emitted.GetProperty("contentHash").GetString() != proof.ContentHash ||
                emitted.GetProperty("nativeConfigurationHash").GetString() != proof.ConfigurationHash)
                throw new InvalidOperationException("The emitted artifact set does not match the admitted static pipeline identity.");
        }
        token.ThrowIfCancellationRequested();
        return new(proof, model, current.Sources, verilogPlan, verilogRequest, verilog, vhdlPlan, vhdlRequest, vhdl);
    }
}
