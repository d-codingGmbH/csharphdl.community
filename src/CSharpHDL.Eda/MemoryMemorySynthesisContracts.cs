using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Verilog;

namespace CSharpHDL.Eda;

/// <summary>Current neutral model, exact source bytes, and its real expanded export. Data grants no execution authority.</summary>
public sealed record MemorySynthesisInput(HardwareModel CurrentModel,
    IReadOnlyDictionary<string, IrSourceFile> CurrentSources,
    IReadOnlyDictionary<string, ReadOnlyMemory<byte>> SourceBytes,
    VerilogEmission ExpandedExport, string SynthesisProfileJson);

public sealed record MemorySynthesisRequest(string OwnerId, string CandidateId, string MemoryId,
    string Implementation = "BlockRamRequired");

/// <summary>Source-derived canonical port relation of the single admitted physical memory.</summary>
public sealed record MemorySynthesisKernel(MemoryDefinition Memory, MemoryReadPort ReadPort, MemoryWritePort WritePort,
    MemoryImage Image, IrType WordType, string ClockId, string ResetId, string EnableId, string WriteId,
    string AddressId, string WriteDataId, string ReadQId);

/// <summary>Pure verification inputs. Parsed bytes, including a context, never confer owned-producer authority.</summary>
public sealed record MemorySynthesisVerificationInput(MemorySynthesisPlan Plan,
    ReadOnlyMemory<byte> ContextJson, ReadOnlyMemory<byte> MappedJson, ReadOnlyMemory<byte> StatisticsJson,
    ReadOnlyMemory<byte> MappedVerilog, ReadOnlyMemory<byte> Stdout, ReadOnlyMemory<byte> Stderr);

/// <summary>A fresh owned attempt. Raw artifacts remain available on every process or verification failure.</summary>
public sealed class MemorySynthesisRunResult
{
    internal MemorySynthesisRunResult(string code, bool ownedProducer, MemorySynthesisVerificationInput input,
        string reportJson, string workRoot, int? exitCode)
    { Code = code; OwnedProducer = ownedProducer; VerificationInput = input; ReportJson = reportJson; WorkRoot = workRoot; ExitCode = exitCode; }
    public string Code { get; }
    public bool OwnedProducer { get; }
    public bool Success => Code == "MappedStructureVerified" && OwnedProducer && MemorySynthesisJobs.ValidateOwnedResult(this);
    public MemorySynthesisVerificationInput VerificationInput { get; }
    public string ReportJson { get; }
    public string WorkRoot { get; }
    public int? ExitCode { get; }
}

public static class MemorySynthesis
{
    public static MemorySynthesisPlan Prepare(MemorySynthesisInput input, MemorySynthesisRequest request,
        CancellationToken cancellationToken = default) => MemorySynthesisPlan.Generate(input, request, cancellationToken);
}
