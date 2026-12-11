using System.Security.Cryptography;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Vhdl.Tools;

/// <summary>Trusted local qualification selection; never selected by a VHDL wire request.</summary>
public enum VhdlHostProfile { Legacy=0, M23Clang2100411Sdk272=1, Clang2100411Sdk272=2, ComparisonMacos2721=3 }

/// <summary>Passive compiled metadata; no installation, discovery, source access or process launch.</summary>
public static class VhdlToolProfile
{
    internal const string ComparisonCcHash="ed6f5284033aa2aae6a58427c25ba3ab119947b40365627b24e5d51a4b70a1cd";
    internal const string ComparisonXcrunHash="687fe96553cdb08386f4ab9771066d71807d53a4460dc87749a590d69253161e";
    internal const string Sdk272ClangHash="fc5e3cbba6ad54059295cad716aacb05ace8235f5f7a6031f1d8c15d24bd6d66";
    internal const string Sdk272SettingsHash="82165b15ee21419d4cffaba8895797391b908ac9499ba70f561f3e1bd16758d6";
    public static VhdlDocument Document {get;}=Load();
    public static string Identity=>Document.Identity;
    public static string HostProfileIdentity(VhdlHostProfile profile)
    {
        // Canonical identity tokens predate the public enum member names.
        string identityToken = profile switch
        {
            VhdlHostProfile.Legacy => "LegacyM09",
            VhdlHostProfile.M23Clang2100411Sdk272 => "M23Clang2100411Sdk272",
            VhdlHostProfile.Clang2100411Sdk272 => "M29R1Clang2100411Sdk272",
            VhdlHostProfile.ComparisonMacos2721 => "ComparisonMacos2721",
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };
        if(profile==VhdlHostProfile.ComparisonMacos2721)
            return CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
            {
                schema="chdl.vhdl.comparison-host-profile.v1",id=identityToken,toolProfileHash=Identity,
                compilerPrefix="Apple clang version 21.0.0 (clang-2100.4.1.1)\n",sdkVersion="27.2",
                installedDirectory="/Library/Developer/CommandLineTools/usr/bin",
                files=new[]
                {
                    new{path="/usr/bin/cc",bytes=200560,sha256=ComparisonCcHash},
                    new{path="/usr/bin/xcrun",bytes=199024,sha256=ComparisonXcrunHash},
                    new{path="/Library/Developer/CommandLineTools/usr/bin/clang",bytes=124520368,sha256=Sdk272ClangHash},
                    new{path="/Library/Developer/CommandLineTools/SDKs/MacOSX27.2.sdk/SDKSettings.json",bytes=8018,sha256=Sdk272SettingsHash}
                }
            }));
        if(profile==VhdlHostProfile.Clang2100411Sdk272)
            return CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
            {
                schema="chdl.vhdl.r1-host-profile.v1",id=identityToken,toolProfileHash=Identity,
                exactHostComponents=HostProfileIdentity(VhdlHostProfile.M23Clang2100411Sdk272),
                sourceProfile="m17-v1",mapSchema="chdl.vhdl.map.v4",manifestSchema="chdl.vhdl.manifest.v4",
                trustedSourceAndGuardianRequired=true,wireOwnedArtifacts=false,m23AdmissionUnchanged=true,
                originalR1FunctionalAndStageBudgetsUnchanged=true
            }));
        return CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
        {
            schema="chdl.vhdl.qualification-host-profile.v1",id=identityToken,toolProfileHash=Identity,
            hostCompilerHash=Document.Data.GetProperty("hostCompilerHash").GetString(),
            compilerPrefix=profile==VhdlHostProfile.Legacy?"Apple clang version 21.0.0 (clang-2100.3.34.2)\n":"Apple clang version 21.0.0 (clang-2100.4.1.1)\n",
            sdkVersion=profile==VhdlHostProfile.Legacy?"27.0":"27.2",
            installedDirectory=profile==VhdlHostProfile.Legacy?(string?)null:"/Library/Developer/CommandLineTools/usr/bin",
            hostComponentCapBytes=profile==VhdlHostProfile.Legacy?83886080:134217728,
            qualificationOnly=profile!=VhdlHostProfile.Legacy,
            files=profile==VhdlHostProfile.Legacy?Array.Empty<object>():new object[]
            {
                new{path="/Library/Developer/CommandLineTools/usr/bin/clang",bytes=124520368,sha256="fc5e3cbba6ad54059295cad716aacb05ace8235f5f7a6031f1d8c15d24bd6d66"},
                new{path="/Library/Developer/CommandLineTools/SDKs/MacOSX27.2.sdk/SDKSettings.json",bytes=8018,sha256="82165b15ee21419d4cffaba8895797391b908ac9499ba70f561f3e1bd16758d6"},
                new{path="/usr/bin/xcrun",bytes=199024,sha256="bbe7671518a3905f9d3fce54312fbc77c2876b0d62aca74a0688fa869d31a8a9"}
            }
        }));
    }
    internal const string Prefix="ghdl-6.0.0/ghdl-llvm-6.0.0-macos15-aarch64";
    internal static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static VhdlDocument Load()
    {
        using var stream=typeof(VhdlToolProfile).Assembly.GetManifestResourceStream("ToolProfile.json")??throw new InvalidOperationException("Compiled tool profile unavailable.");
        if(stream.Length>65536)throw new InvalidOperationException("Compiled profile cap.");using var bytes=new MemoryStream();stream.CopyTo(bytes);return VhdlWire.Parse(bytes.ToArray());
    }
}
public sealed class VhdlToolOptions
{
    public required string ToolsRoot{get;init;}
    public required string WorkRoot{get;init;}
    public VhdlHostProfile HostProfile{get;init;}=VhdlHostProfile.Legacy;
}
internal sealed class ToolFailure(string code,string message,VhdlStatus status):Exception(message)
{internal string Code{get;}=code;internal VhdlStatus Status{get;}=status;}
internal sealed class PinnedTools
{
    private readonly string root;
    internal PinnedTools(VhdlToolOptions options)
    {
        if(!Enum.IsDefined(options.HostProfile))throw new ArgumentOutOfRangeException(nameof(options.HostProfile));
        if(!Path.IsPathFullyQualified(options.ToolsRoot)||!Path.IsPathFullyQualified(options.WorkRoot))throw new ArgumentException("Trusted absolute tool and work roots required.");root=Path.GetFullPath(options.ToolsRoot);
        HostProfile=options.HostProfile;HostProfileIdentity=VhdlToolProfile.HostProfileIdentity(HostProfile);
    }
    internal VhdlHostProfile HostProfile{get;}
    internal string HostProfileIdentity{get;}
    internal string Prefix=>Path.Combine(root,VhdlToolProfile.Prefix);
    internal string Compiler=>Path.Combine(Prefix,"bin/ghdl");
    // Pure observation admission also supports explicit qualification controls;
    // supplying observations neither runs a tool nor grants artifact authority.
    internal void ValidateHostObservations(ToolProcessResult cc,ToolProcessResult sdk)
    {
        bool legacy=HostProfile==VhdlHostProfile.Legacy;
        string compilerPrefix=legacy?"Apple clang version 21.0.0 (clang-2100.3.34.2)\n":"Apple clang version 21.0.0 (clang-2100.4.1.1)\n";
        if(cc.ExitCode!=0||cc.Error.Length!=0||!cc.Output.StartsWith(compilerPrefix,StringComparison.Ordinal)||
            (!legacy&&!cc.Output.Split('\n').Contains("InstalledDir: /Library/Developer/CommandLineTools/usr/bin",StringComparer.Ordinal))||
            sdk.ExitCode!=0||sdk.Error.Length!=0||sdk.Output.Trim()!=(legacy?"27.0":"27.2"))throw new ToolFailure("ToolHost","Qualified host compiler/SDK differs.",VhdlStatus.ToolMismatch);
    }
    internal void Verify(CancellationToken token)
    {
        if(!OperatingSystem.IsMacOS()||System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture!=System.Runtime.InteropServices.Architecture.Arm64)
            throw new ToolFailure("ToolHost","This selected profile is qualified only on macOS arm64.",VhdlStatus.ToolMismatch);
        foreach(var row in VhdlToolProfile.Document.Data.GetProperty("files").EnumerateArray())
            VerifyFile(Path.Combine(root,row.GetProperty("path").GetString()!),row.GetProperty("sha256").GetString()!,row.GetProperty("byteLength").GetInt32(),token);
        if(HostProfile==VhdlHostProfile.ComparisonMacos2721)
        {
            VerifyFile("/usr/bin/cc",VhdlToolProfile.ComparisonCcHash,200560,token);
            VerifyFile("/usr/bin/xcrun",VhdlToolProfile.ComparisonXcrunHash,199024,token);
            VerifyFile("/Library/Developer/CommandLineTools/usr/bin/clang",VhdlToolProfile.Sdk272ClangHash,124520368,token,134217728);
            VerifyFile("/Library/Developer/CommandLineTools/SDKs/MacOSX27.2.sdk/SDKSettings.json",VhdlToolProfile.Sdk272SettingsHash,8018,token);
            return;
        }
        VerifyFile("/usr/bin/cc",VhdlToolProfile.Document.Data.GetProperty("hostCompilerHash").GetString()!,null,token);
        if(HostProfile is VhdlHostProfile.M23Clang2100411Sdk272 or VhdlHostProfile.Clang2100411Sdk272)
        {
            // The additive host compiler exceeds the unchanged GHDL component
            // cap. Only this exact host file receives the separate 128-MiB cap.
            VerifyFile("/Library/Developer/CommandLineTools/usr/bin/clang","fc5e3cbba6ad54059295cad716aacb05ace8235f5f7a6031f1d8c15d24bd6d66",124520368,token,134217728);
            VerifyFile("/Library/Developer/CommandLineTools/SDKs/MacOSX27.2.sdk/SDKSettings.json","82165b15ee21419d4cffaba8895797391b908ac9499ba70f561f3e1bd16758d6",8018,token);
            VerifyFile("/usr/bin/xcrun","bbe7671518a3905f9d3fce54312fbc77c2876b0d62aca74a0688fa869d31a8a9",199024,token);
        }
    }
    private static void VerifyFile(string file,string expected,int? length,CancellationToken token,int maximumBytes=83886080)
    {
        try
        {
            OwnedToolWorkspace.RejectLinks(file);using var stream=File.OpenRead(file);
            if(stream.Length>maximumBytes)throw new ToolFailure("ToolComponentSize","Selected tool component exceeds its cap.",VhdlStatus.ResourceLimit);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] buffer=new byte[65536];int read;long size=0;
            while((read=stream.Read(buffer))!=0){token.ThrowIfCancellationRequested();if((size+=read)>maximumBytes)throw new ToolFailure("ToolComponentSize","Selected tool component grew beyond its cap.",VhdlStatus.ResourceLimit);hash.AppendData(buffer,0,read);}
            if(length.HasValue&&size!=length||Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()!=expected)throw new ToolFailure("ToolComponentHash","Selected executable/backend/runtime/standard-library or host compiler differs.",VhdlStatus.ToolMismatch);
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException){throw new ToolFailure("ToolComponentMissing","A selected existing tool/library component is unavailable.",VhdlStatus.MissingTool);}
    }
}
