using System.Reflection;

namespace CSharpHDL.Verilog.Models;

/// <summary>Actual compiler-emitted immutable descriptions. No original hardware module is instantiated.</summary>
public static class VerilogModelData
{
    public static IReadOnlyList<ModelDescriptor> All => global::CSharpHDL.Generated.ModelCatalog.All;
    public static string InputFingerprint { get; } = Metadata("CSharpHDL.Verilog.Models.InputFingerprint.v1").ToLowerInvariant();
    public static string BuiltSdk { get; } = Metadata("CSharpHDL.Build.SdkVersion.v1");
    private static string Metadata(string name) => typeof(VerilogModelData).Assembly.GetCustomAttributesData()
        .Single(a => a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments[0].Value as string == name)
        .ConstructorArguments[1].Value!.ToString()!;
}
