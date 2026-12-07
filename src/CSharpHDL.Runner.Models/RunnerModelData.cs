using System.Reflection;

namespace CSharpHDL.Runner.Models;

/// <summary>Actual compiler-emitted immutable data. No original module is instantiated.</summary>
public static class RunnerModelData
{
    public static IReadOnlyList<ModelDescriptor> All => CSharpHDL.Generated.ModelCatalog.All;
    public static string InputFingerprint { get; } = Metadata("CSharpHDL.Runner.InputFingerprint.v1").ToLowerInvariant();
    public static string BuiltSdk { get; } = Metadata("CSharpHDL.Build.SdkVersion.v1");
    private static string Metadata(string key) => typeof(RunnerModelData).Assembly.GetCustomAttributesData()
        .Single(a => a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments.Count == 2 && a.ConstructorArguments[0].Value as string == key)
        .ConstructorArguments[1].Value!.ToString()!;
}
