using System.Reflection;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Runner.Models;

namespace CSharpHDL.Runner.Cases;

/// <summary>Trusted source resource adapter; serialized requests select only the fixed repository resource.</summary>
public interface IRunnerSourceCatalog
{
    IReadOnlyDictionary<string, IrSourceFile> ReadCurrent(JsonElement declaredSources, CancellationToken cancellationToken);
}

public sealed class FileRunnerSourceCatalog : IRunnerSourceCatalog
{
    private readonly string root;
    public FileRunnerSourceCatalog(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("A trusted absolute resource root is required.", nameof(root));
        this.root = Path.GetFullPath(root);
    }
    public IReadOnlyDictionary<string, IrSourceFile> ReadCurrent(JsonElement declaredSources, CancellationToken cancellationToken)
    {
        if (declaredSources.GetArrayLength() > 4) throw new RunnerContractException("ResourceLimit", "Selected source count exceeds the fixed case profile.");
        var result = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
        foreach (var source in declaredSources.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            string logical = IrIdentity.RelativePath(source.GetProperty("path").GetString()!);
            string physical = Path.GetFullPath(Path.Combine(root, logical));
            if (Path.GetRelativePath(root, physical).StartsWith("..", StringComparison.Ordinal)) throw new RunnerContractException("InvalidSource", "Source is outside its trusted resource.");
            try
            {
                using var stream = new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var data = new MemoryStream(); var buffer = new byte[8192];
                int length;
                while ((length = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (length > 1_048_576 - data.Length) throw new RunnerContractException("ResourceLimit", "Source file exceeds the bounded UTF-8 profile.");
                    data.Write(buffer, 0, length);
                }
                byte[] bytes = data.ToArray(); int bom = bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 }) ? 3 : 0;
                string text = new UTF8Encoding(false, true).GetString(bytes, bom, bytes.Length - bom);
                result.Add(logical, IrSourceFile.FromText(logical, text));
            }
            catch (IOException) { throw new RunnerContractException("MissingPrerequisite", "A declared current source file is unavailable."); }
            catch (UnauthorizedAccessException) { throw new RunnerContractException("MissingPrerequisite", "A declared current source file is inaccessible."); }
            catch (DecoderFallbackException) { throw new RunnerContractException("InvalidSource", "A declared source is not valid UTF-8."); }
        }
        return result;
    }
}

/// <summary>Registration is metadata only. Actual generated data/current files are read only by explicit Prepare.</summary>
public static class BuiltInRunnerCases
{
    private static string AdapterFingerprint { get; } = typeof(BuiltInRunnerCases).Assembly.GetCustomAttributesData()
        .Single(a => a.AttributeType == typeof(AssemblyMetadataAttribute) && a.ConstructorArguments.Count == 2 &&
            a.ConstructorArguments[0].Value as string == "CSharpHDL.Runner.InputFingerprint.v1").ConstructorArguments[1].Value!.ToString()!.ToLowerInvariant();
    public static string ImplementationIdentity { get; } = RunnerJson.Hash(RunnerJson.Parse(JsonSerializer.Serialize(new[] { AdapterFingerprint, RunnerModelData.InputFingerprint })));

    public static RunnerRegistry Register(RunnerRegistry registry, IRunnerSourceCatalog sources)
    {
        ArgumentNullException.ThrowIfNull(registry); ArgumentNullException.ThrowIfNull(sources);
        foreach (var metadata in registry.Cases) registry = registry.WithFactory(metadata.Id, new Factory(metadata, registry, sources), ImplementationIdentity);
        return registry;
    }
    private sealed class Factory(RunnerCaseMetadata metadata, RunnerRegistry metadataRegistry, IRunnerSourceCatalog sources) : IRunnerCaseFactory
    {
        public RunnerCaseData Prepare(RunnerRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string sdk = typeof(BuiltInRunnerCases).Assembly.GetCustomAttributesData().Single(a => a.AttributeType == typeof(AssemblyMetadataAttribute) &&
                a.ConstructorArguments.Count == 2 && a.ConstructorArguments[0].Value as string == "CSharpHDL.Build.SdkVersion.v1").ConstructorArguments[1].Value!.ToString()!;
            if (sdk != RunnerIdentity.Sdk || RunnerModelData.BuiltSdk != RunnerIdentity.Sdk) throw new RunnerContractException("MissingPrerequisite", "The trusted generated-model adapter was built with a different SDK profile.");
            string expected = metadata.Context.GetProperty("contentHash").GetString()!;
            var descriptor = RunnerModelData.All.SingleOrDefault(d => d.ContentHash == expected)
                ?? throw new RunnerContractException("MissingPrerequisite", "The exact generated model descriptor is unavailable.");
            if (descriptor.CanonicalIr.Length > request.Limits.NativeBudget("maxCanonicalChars")) throw new RunnerContractException("ResourceLimit", "Generated model exceeds its declared admission budget.");
            // Request authority includes the final factory-bound context; the original metadata registry is used only for the immutable definition.
            var baseRequest = RunnerWire.CreateRequest(metadataRegistry, metadata.Id, request.Data.GetProperty("idempotencyKey").GetString()!, request.Seed, request.Parameters, request.Limits);
            var specification = metadataRegistry.GetCaseSpecification(baseRequest);
            return new(descriptor, sources.ReadCurrent(metadata.Sources, cancellationToken), specification);
        }
    }
}
