using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

/// <summary>Passive literal C# project metadata, not an MSBuild evaluator or target launcher.</summary>
public sealed record ServiceProjectMetadata(string ProjectPath, string ProjectFileHash,
    string TargetFramework, string LanguageVersion, string Profile)
{
    public static ServiceProjectMetadata Read(string workspaceRoot, string logicalProjectPath)
    {
        TraceWire.CheckPath(logicalProjectPath);
        ServiceWire.Require(logicalProjectPath.EndsWith(".csproj", StringComparison.Ordinal), "ProjectKind", "A C# project is required.");
        string path = Path.GetFullPath(Path.Combine(workspaceRoot, logicalProjectPath));
        ServiceWire.Require(Path.IsPathFullyQualified(workspaceRoot) && path.StartsWith(Path.GetFullPath(workspaceRoot) + Path.DirectorySeparatorChar, StringComparison.Ordinal),
            "ForeignWorkspace", "Project must belong to the configured workspace.", TraceOperationResult.ForeignContext);
        TraceFileBoundary.RejectLinks(path);
        ServiceWire.Require(File.Exists(path), "ProjectUnavailable", "Configured project is missing.", TraceOperationResult.Unavailable);
        var info = new FileInfo(path);
        ServiceWire.Require(info.Length <= 262144, "ProjectLimit", "Project metadata exceeds 256 KiB.", TraceOperationResult.ResourceLimit);
        byte[] bytes = File.ReadAllBytes(path);
        using var stream = new MemoryStream(bytes);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 262144 });
        XDocument document;
        try { document = XDocument.Load(reader); }
        catch (XmlException) { throw new ServiceContractException("ProjectMetadata", "Well-formed project XML without external entities is required."); }
        ServiceWire.Require(document.Root?.Name.LocalName == "Project", "ProjectMetadata", "Project root required.");
        string Literal(string field, bool required = false)
        {
            var values = document.Root!.Elements().Where(e => e.Name.LocalName == "PropertyGroup" && e.Attribute("Condition") == null)
                .Elements().Where(e => e.Name.LocalName == field && e.Attribute("Condition") == null).Select(e => e.Value.Trim()).Distinct(StringComparer.Ordinal).ToArray();
            ServiceWire.Require(values.Length <= 1 && (!required || values.Length == 1), "ProjectMetadata", "An unambiguous literal " + field + " is required.");
            string value = values.FirstOrDefault() ?? "unspecified";
            ServiceWire.Require(value.Length <= 192 && !value.Contains('$') && !value.Any(char.IsControl), "ProjectMetadata", "Literal metadata only; MSBuild evaluation is unavailable in passive discovery.");
            return value;
        }
        return new(logicalProjectPath, Convert.ToHexStringLower(SHA256.HashData(bytes)), Literal("TargetFramework", true), Literal("LangVersion"), Literal("CSharpHdlProfile"));
    }
}
