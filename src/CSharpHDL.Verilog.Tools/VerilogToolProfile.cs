using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Verilog.Tools;

/// <summary>Passive compiled metadata. Reading it never examines the tool/source/store filesystem.</summary>
public static class VerilogToolProfile
{
    internal static readonly byte[] Helper=Read("DialectHelper.py",32768);
    public static JsonElement Dialect {get;}=CanonicalJson.Parse(Read("DialectProfile.json",32768));
    public static JsonElement Simulator {get;}=CanonicalJson.Parse(Read("SimulatorProfile.json",32768));
    internal static JsonElement Reference {get;}=CanonicalJson.Parse(Read("ReferencePins.json",262144)).GetProperty("icarus").Clone();
    internal static JsonElement Python {get;}=CanonicalJson.Parse(Read("DialectPins.json",32768));
    public static string Identity {get;}=CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new{dialect=Dialect,simulator=Simulator,icarus=Reference,python=Python,helperSha256=Hash(Helper)})));
    internal static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    internal static byte[] Read(string name,int maximum)
    {
        using var stream=typeof(VerilogToolProfile).Assembly.GetManifestResourceStream(name)??throw new InvalidOperationException("Compiled tool metadata unavailable.");
        if(stream.Length>maximum)throw new InvalidOperationException("Compiled tool metadata exceeds budget.");using var data=new MemoryStream();stream.CopyTo(data);return data.ToArray();
    }
    internal static string Text(JsonElement value)=>CanonicalJson.Canonical(value);
}

public sealed class VerilogToolOptions
{
    public required string ToolsRoot {get;init;}
    public required string WorkRoot {get;init;}
}

internal sealed class ToolFailure(string code,string message,VerilogStatus status):Exception(message)
{internal string Code{get;}=code;internal VerilogStatus Status{get;}=status;}

internal sealed class PinnedTools
{
    private readonly string root;
    internal PinnedTools(VerilogToolOptions options)
    {
        if(!Path.IsPathFullyQualified(options.ToolsRoot)||!Path.IsPathFullyQualified(options.WorkRoot))throw new ArgumentException("Trusted absolute existing tools and owned work root required.");root=Path.GetFullPath(options.ToolsRoot);
    }
    internal string Python=>Path.Combine(root,"python/bin/python");
    internal string Prefix=>Path.Combine(root,VerilogToolProfile.Reference.GetProperty("prefix").GetString()!);
    internal string Compiler=>Path.Combine(Prefix,"bin/iverilog");
    internal string Runtime=>Path.Combine(Prefix,"bin/vvp");
    internal void Verify(CancellationToken token)
    {
        foreach(var row in VerilogToolProfile.Reference.GetProperty("files").EnumerateArray().Concat(VerilogToolProfile.Python.GetProperty("files").EnumerateArray()))
        {
            token.ThrowIfCancellationRequested();string relative=row.GetProperty("path").GetString()!;VerilogWire.CheckPath(relative);string file=Path.Combine(root,relative);
            try
            {
                using var stream=File.OpenRead(file);if(stream.Length>33554432)throw new ToolFailure("ToolComponentSize","Qualified component exceeds the finite per-file verification cap.",VerilogStatus.ResourceLimit);
                using var hash=System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);var buffer=new byte[16384];int read;long size=0;
                while((read=stream.Read(buffer))!=0){token.ThrowIfCancellationRequested();if((size+=read)>33554432)throw new ToolFailure("ToolComponentSize","Qualified component grew beyond its finite verification cap.",VerilogStatus.ResourceLimit);hash.AppendData(buffer,0,read);}
                string sha=Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();if(sha!=row.GetProperty("sha256").GetString())throw new ToolFailure("ToolComponentHash","A qualified tool/helper component differs.",VerilogStatus.ToolMismatch);
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException){throw new ToolFailure("ToolComponentMissing","A qualified existing tool/helper component is unavailable.",VerilogStatus.MissingTool);}
        }
    }
}
