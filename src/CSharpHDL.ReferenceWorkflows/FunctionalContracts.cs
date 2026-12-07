using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Eda;
using CSharpHDL.Verilog.Tools;
using CSharpHDL.Vhdl.Tools;

namespace CSharpHDL.ReferenceWorkflows;

public sealed class FunctionalException(string code,string message):Exception(message)
{public string Code{get;}=code;}

/// <summary>Explicit trusted R1 host selection. It never selects the frozen M23 qualification profile.</summary>
public enum FunctionalHostProfile { LegacyNative=0, Clang2100411Sdk272=1 }

/// <summary>Only the two fixed, independently source-authenticated Board goals.
/// No caller can supply an expected waveform or testbench.</summary>
public sealed class FunctionalGoals
{
    internal FunctionalGoals(string identity,IReadOnlyList<FunctionalCase> cases)
    {Identity=identity;Cases=cases;}
    public string Identity{get;}
    public string ContractProjectionSha256=>Functional.ProjectionHash;
    public int Configurations=>2;
    public int RisingEdgesPerConfiguration=>8192;
    internal IReadOnlyList<FunctionalCase> Cases{get;}
}
internal sealed record FunctionalSource(string Path,string Hash,int Bytes);
internal sealed record FunctionalCase(int Cpb,string Scenario,IReadOnlyList<FunctionalSource> Sources,string Tx,string Pwm);

/// <summary>Explicit existing pinned HDL resources. Construction verifies files;
/// neither this descriptor nor serialized text supplies executable/bench authority.</summary>
public sealed class FunctionalToolRegistration
{
    private FunctionalToolRegistration(string root,BoardEdaRegistration? guardian=null,FunctionalHostProfile hostProfile=FunctionalHostProfile.LegacyNative)
    {
        if(!Enum.IsDefined(hostProfile))throw new ArgumentOutOfRangeException(nameof(hostProfile));
        Root=root;GuardianRegistration=guardian;HostProfile=hostProfile;
        Identity=hostProfile==FunctionalHostProfile.LegacyNative?
            Functional.Hash(JsonSerializer.Serialize(new{schema="chdl.r1.functional.tools.v1",
                verilog=VerilogToolProfile.Identity,vhdl=VhdlToolProfile.Identity,localRootHash=Functional.Hash(root),guardian=guardian?.Identity})):
            Functional.Hash(JsonSerializer.Serialize(new{schema="chdl.r1.functional.tools.v2",
                verilog=VerilogToolProfile.Identity,vhdl=VhdlToolProfile.Identity,vhdlHostProfile=VhdlHostProfileIdentity,
                localRootHash=Functional.Hash(root),guardian=guardian?.Identity}));
    }
    internal string Root{get;}
    internal BoardEdaRegistration? GuardianRegistration{get;private init;}
    public FunctionalHostProfile HostProfile{get;}
    internal VhdlHostProfile VhdlHostProfile=>HostProfile==FunctionalHostProfile.LegacyNative?
        CSharpHDL.Vhdl.Tools.VhdlHostProfile.Legacy:CSharpHDL.Vhdl.Tools.VhdlHostProfile.Clang2100411Sdk272;
    public string VhdlHostProfileIdentity=>VhdlToolProfile.HostProfileIdentity(VhdlHostProfile);
    public string Identity{get;}
    public string VerilogProfileIdentity=>VerilogToolProfile.Identity;
    public string VhdlProfileIdentity=>VhdlToolProfile.Identity;
    public static FunctionalToolRegistration Create(string toolsRoot,CancellationToken cancellationToken=default)
    {
        ArgumentException.ThrowIfNullOrEmpty(toolsRoot);
        if(!Path.IsPathFullyQualified(toolsRoot)||!Directory.Exists(toolsRoot))throw Functional.Error("ToolsRoot","An explicit existing absolute HDL resource root is required.");
        var result=new FunctionalToolRegistration(Path.GetFullPath(toolsRoot));result.Validate(cancellationToken);return result;
    }
    public static FunctionalToolRegistration Create(string toolsRoot,BoardEdaRegistration guardianRegistration,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(guardianRegistration);
        var validated=Create(toolsRoot,cancellationToken);
        return new FunctionalToolRegistration(validated.Root,guardianRegistration);
    }
    public static FunctionalToolRegistration Create(string toolsRoot,BoardEdaRegistration guardianRegistration,
        FunctionalHostProfile hostProfile,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(guardianRegistration);ArgumentException.ThrowIfNullOrEmpty(toolsRoot);
        if(!Path.IsPathFullyQualified(toolsRoot)||!Directory.Exists(toolsRoot))throw Functional.Error("ToolsRoot","An explicit existing absolute HDL resource root is required.");
        var selected=new FunctionalToolRegistration(Path.GetFullPath(toolsRoot),guardianRegistration,hostProfile);
        try{selected.Validate(cancellationToken);}
        catch(CSharpHDL.Verilog.Tools.ToolFailure error)when(hostProfile==FunctionalHostProfile.Clang2100411Sdk272)
        {throw Functional.Error(error.Code,"The explicitly registered R1 Verilog tool profile is unavailable or changed.");}
        catch(CSharpHDL.Vhdl.Tools.ToolFailure error)when(hostProfile==FunctionalHostProfile.Clang2100411Sdk272)
        {throw Functional.Error(error.Code,"The explicitly registered R1 VHDL tool profile is unavailable or changed.");}
        return selected;
    }
    internal void ValidateGuardian(CancellationToken token)
    { (GuardianRegistration??throw Functional.Error("FunctionalGuardianRequired","An actual guardian registration is required.")).Validate(token); }
    internal void Validate(CancellationToken token)
    {
        new CSharpHDL.Verilog.Tools.PinnedTools(new VerilogToolOptions{ToolsRoot=Root,WorkRoot=Root}).Verify(token);
        new CSharpHDL.Vhdl.Tools.PinnedTools(new VhdlToolOptions{ToolsRoot=Root,WorkRoot=Root,HostProfile=VhdlHostProfile}).Verify(token);
    }
}

/// <summary>Actual completed owned execution. There is no public constructor or
/// parser which can issue the EDA prerequisite from a retained report.</summary>
public sealed class FunctionalResult
{
    internal FunctionalResult(string report,string root,BoardEdaFunctionalPrerequisite prerequisite)
    {ReportJson=report;OutputRoot=root;Prerequisite=prerequisite;Identity=Functional.Hash(report);}
    public string ReportJson{get;}
    public string Identity{get;}
    public string OutputRoot{get;}
    public BoardEdaFunctionalPrerequisite Prerequisite{get;}
}

public static partial class Functional
{
    internal const string ProjectionHash="6f1cd62dccae5cca6487b73a9d8b464b884bf9194a66eef9626201610194cf4c";
    internal const string AssetHash="5c881288ff6f513a961c7e144bf598cad32930566a9fba48d8fb094eae0728b0";
    internal const string CorpusHash="5753f0122b9407ab1ef5f54fc9aa78d8fc34573b805c8ca38b8774d11ef5b4f7";
    internal static readonly UTF8Encoding Utf8=new(false,true);
    internal static readonly ConditionalWeakTable<FunctionalResult,object> OwnedResults=new();
    internal static readonly ConditionalWeakTable<object,object> OwnedProofs=new();
    internal static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(text))).ToLowerInvariant();
    internal static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    internal static FunctionalException Error(string code,string message)=>new(code,message);
    internal static void Require(bool condition,string code,string message)
    {if(!condition)throw Error(code,message);}
}
