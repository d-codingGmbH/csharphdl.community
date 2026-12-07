using System.Collections.ObjectModel;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog.Physical;

/// <summary>Separate opt-in binary physical profile; never an extension of the M08 exact-history profile.</summary>
public static class PhysicalVerilogProfile
{
    public const string Id="chdl-ecp5-two-state-rtl-v1";
    public const string TopModuleName="chdl_reference";
    public const int MaxIrBytes=4*1024*1024;
    public const int MaxElements=10000;
    public const int MaxDepth=128;
    public const int MaxWidth=32;
    public const int MaxVerilogBytes=8*1024*1024;
    public const string Scope="Binary clock input only; known binary register initialization and closed binary data operations; one flat module/root clock; ordinary posedge and source-bound nonblocking old-Q commit. No hardware, mapping, initialization or timing qualification is granted by export.";
}

public sealed record PhysicalVerilogDiagnostic(string Code,string Message,string? ElementId,string? Instance,IrSource? Source);
public sealed record PhysicalVerilogSourceIdentity(string Path,string CatalogSha256,string RawSha256,int Utf16Length);
public sealed record PhysicalVerilogRegion(string ModelId,string ElementId,string Instance,string? ProcessId,string Kind,
    IrSource Source,string RawSourceHash,string? Identifier,int StartLine,int StartColumn,int EndLine,int EndColumn);

public sealed class PhysicalVerilogProvenance
{
    internal PhysicalVerilogProvenance(string modelId,string contentHash,string identity,
        IEnumerable<PhysicalVerilogSourceIdentity> sources,IDictionary<string,string> identifiers,
        IEnumerable<PhysicalVerilogRegion> regions,IEnumerable<string> unemitted)
    {
        ModelId=modelId;ModelContentHash=contentHash;ExportIdentity=identity;
        SourceIdentities=Array.AsReadOnly(sources.ToArray());
        StorageIdentifiers=new ReadOnlyDictionary<string,string>(new Dictionary<string,string>(identifiers,StringComparer.Ordinal));
        Regions=Array.AsReadOnly(regions.ToArray());UnemittedElementIds=Array.AsReadOnly(unemitted.ToArray());
    }
    public string ProfileId=>PhysicalVerilogProfile.Id;
    public string ModelId{get;}
    public string ModelContentHash{get;}
    public string ExportIdentity{get;}
    public IReadOnlyList<PhysicalVerilogSourceIdentity> SourceIdentities{get;}
    /// <summary>Every actual admitted storage ID maps to its stable RTL identifier, including Count and Frame registers.</summary>
    public IReadOnlyDictionary<string,string> StorageIdentifiers{get;}
    public IReadOnlyList<PhysicalVerilogRegion> Regions{get;}
    /// <summary>Admitted metadata/unused expressions without a generated span; never fabricated source mapping.</summary>
    public IReadOnlyList<string> UnemittedElementIds{get;}
}

public sealed class PhysicalVerilogResult
{
    internal PhysicalVerilogResult(string status,string? text,string? modelHash,string? rtlHash,
        PhysicalVerilogProvenance? provenance,IEnumerable<PhysicalVerilogDiagnostic> diagnostics)
    {Status=status;Verilog=text;ModelContentHash=modelHash;VerilogSha256=rtlHash;Provenance=provenance;Diagnostics=Array.AsReadOnly(diagnostics.ToArray());}
    public string ProfileId=>PhysicalVerilogProfile.Id;
    public string TopModuleName=>PhysicalVerilogProfile.TopModuleName;
    public bool Success=>Status=="ExportedBinaryPhysicalRtl";
    public string Status{get;}
    public string? Verilog{get;}
    public string? ModelContentHash{get;}
    public string? VerilogSha256{get;}
    public PhysicalVerilogProvenance? Provenance{get;}
    public IReadOnlyList<PhysicalVerilogDiagnostic> Diagnostics{get;}
}

internal sealed class PhysicalExportException(string code,string message,IrElement? at=null,string status="Rejected") : Exception(message)
{
    internal string Code{get;}=code;
    internal IrElement? At{get;}=at;
    internal string Status{get;}=status;
}
