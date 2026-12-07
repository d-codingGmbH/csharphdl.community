using System.Reflection;
using System.Text.Json;

namespace CSharpHDL.Runner;

/// <summary>Own compiled data only; no user assembly/type activation or ambient checkout lookup.</summary>
public static class RunnerIdentity
{
    public const string NativeDigest = "2d94e9b3077d9f4c3df6041b6c59a8487c05212de68e4c11b6eec7da53fe5ee2";
    public const string RunnerProfile = "m06-native-runner-v1";
    public const string TestPlatformProfile = "m06-xunit-vstest-v1";
    public const string Sdk = "10.0.403";
    public static string BuiltSdk { get; } = typeof(RunnerIdentity).Assembly.GetCustomAttributesData()
        .Single(a => a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments.Count == 2 &&
            a.ConstructorArguments[0].Value as string == "CSharpHDL.Build.SdkVersion.v1").ConstructorArguments[1].Value!.ToString()!;
    public static string InputFingerprint { get; } = typeof(RunnerIdentity).Assembly.GetCustomAttributesData()
        .Single(a => a.AttributeType == typeof(AssemblyMetadataAttribute) &&
            a.ConstructorArguments.Count == 2 && a.ConstructorArguments[0].Value as string == "CSharpHDL.Runner.InputFingerprint.v1")
        .ConstructorArguments[1].Value!.ToString()!.ToLowerInvariant();

    internal static JsonElement Resource(string name)
    {
        using var stream = typeof(RunnerIdentity).Assembly.GetManifestResourceStream(name)
            ?? throw RunnerJson.Error("MetadataMissing", "Declared compiled runner metadata is missing.");
        if (stream.Length > 1_048_576) throw RunnerJson.Error("PayloadLimit", "Compiled metadata exceeds its finite budget.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return RunnerJson.Parse(buffer.ToArray());
    }
}
