using System.Reflection;

namespace CSharpHDL.Vhdl.Models;

/// <summary>Actual compiler-emitted immutable descriptions. No original hardware module is instantiated.</summary>
public static class VhdlModelData
{
    public static IReadOnlyList<ModelDescriptor> All => global::CSharpHDL.Generated.ModelCatalog.All;
    public static string InputFingerprint { get; } = Metadata("CSharpHDL.Vhdl.Models.InputFingerprint.v1").ToLowerInvariant();
    public static string BuiltSdk { get; } = Metadata("CSharpHDL.Build.SdkVersion.v1");
    private static string Metadata(string name) => typeof(VhdlModelData).Assembly.GetCustomAttributesData()
        .Single(a => a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments[0].Value as string == name)
        .ConstructorArguments[1].Value!.ToString()!;
}
