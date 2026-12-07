using System.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using CSharpHDL.Vhdl.Models;

namespace CSharpHDL.Vhdl.Source;

/// <summary>Explicit trusted compiled catalogue plus bounded current-source I/O. No dynamic assembly or hardware activation.</summary>
public sealed class VhdlSourceFactory
{
    private readonly string root;
    private readonly ConditionalWeakTable<VerifiedVhdlModel, object> admitted = new();
    private readonly IReadOnlyDictionary<string, ModelDescriptor> byId;
    private readonly IReadOnlyDictionary<string, ModelDescriptor> byName;
    public VhdlSourceFactory(string sourceRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceRoot);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot));
        var data = VhdlModelData.All.ToArray();
        if (data.Length is < 1 or > 64 || VhdlModelData.BuiltSdk != "10.0.403")
            throw Error("CompiledCatalogue", "The trusted compiled model catalogue/profile is unavailable.", VhdlStatus.RejectedModel);
        byName = data.ToDictionary(d => d.Name, StringComparer.Ordinal);
        byId = data.ToDictionary(d => IrIdentity.Element("model", "top", "global::" + d.Name), StringComparer.Ordinal);
    }
    public IReadOnlyList<string> ModelNames => Array.AsReadOnly(byName.Keys.Order(StringComparer.Ordinal).ToArray());

    /// <summary>Metadata-only request construction; successful creation does not attest current source admission.</summary>
    public VhdlDocument CreateRequest(string modelName, string operation = "export", string? artifactId = null,
        JsonElement? comparison = null, string? toolProfileHash = null, JsonElement? selectedLimits = null)
    {
        if (!byName.TryGetValue(modelName, out var descriptor)) throw Error("UnknownModel", "Model is not in the trusted compiled catalogue.", VhdlStatus.RejectedModel);
        var model = Decode(descriptor, 1048576, default);
        return VhdlWire.Create(new
        {
            schema = "chdl.vhdl.request.v1", operation, resourceId = "repository", model = ModelIdentity(model, descriptor.ContentHash),
            exporterImplementationHash = VhdlWire.ImplementationHash,
            configuration = new { profile = VhdlWire.Profile, dialect = "IEEE1076-2008", clockStrategy = "exact-event-last-value-v1", layout = "ReadableFlattened", sourceComments = true, domainProfile = "m09-native-01xz-v1", observationProfile = "m09-vhdl-observation-v1", libraryPolicy = "selected-fresh-work-v1", initialization = "SourceOrUnknown", limits = selectedLimits ?? VhdlWire.Limits },
            parameters = new { }, artifactId, toolProfileHash, comparison
        }, seal: false);
    }

    public VerifiedVhdlModel Load(VhdlDocument request, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        if (request.Schema != "chdl.vhdl.request.v1") throw new VhdlContractException("RequestSchema", "Validated export request required.");
        var expected = request.Data.GetProperty("model");
        if (!byId.TryGetValue(expected.GetProperty("modelId").GetString()!, out var descriptor))
            throw Error("UnknownModel", "Requested model is not a trusted compiled descriptor.", VhdlStatus.RejectedModel);
        var model = Decode(descriptor, request.Data.GetProperty("configuration").GetProperty("limits").GetProperty("maxModelBytes").GetInt32(), cancellationToken);
        if (expected.GetProperty("buildInputFingerprint").GetString() != VhdlModelData.InputFingerprint || expected.GetProperty("contentHash").GetString() != descriptor.ContentHash)
            throw Error("CompiledIdentity", "Request differs from the actual compiled descriptor/build inputs.", VhdlStatus.ForeignContext, model);
        var verified = new VhdlAdmission().Admit(model, ReadCurrent(model, cancellationToken), request, cancellationToken);
        admitted.Add(verified, new object());
        return verified;
    }

    /// <summary>Re-read actual sources at later publication/tool boundaries; never silently relabel a stale plan current.</summary>
    public void Revalidate(VerifiedVhdlModel model, CancellationToken cancellationToken = default)
    {
        if (!admitted.TryGetValue(model, out _)) throw Error("SourceAuthority", "This source factory did not admit this compiled model.", VhdlStatus.ForeignContext, model.Model);
        try
        {
            var findings = IrVerifier.Verify(model.Model, ReadCurrent(model.Model, cancellationToken), cancellationToken);
            if (findings.Count != 0) throw Error("StaleSource", "Current files no longer match the admitted source snapshot.", VhdlStatus.StaleSource, model.Model);
        }
        catch (OperationCanceledException) { throw Error("Canceled", "Explicit source revalidation canceled.", VhdlStatus.Canceled, model.Model); }
    }

    private static HardwareModel Decode(ModelDescriptor descriptor, int maxBytes, CancellationToken token)
    {
        Check(token);
        if (descriptor.FrontendVersion != "m02-frontend-v1" || descriptor.CanonicalIr.Length > maxBytes || Encoding.UTF8.GetByteCount(descriptor.CanonicalIr) > maxBytes)
            throw Error("DescriptorEnvelope", "Compiled descriptor frontend/payload exceeds the selected profile.", VhdlStatus.ResourceLimit);
        if (!VhdlWire.IsHash(descriptor.ContentHash) || IrIdentity.Hash(descriptor.CanonicalIr) != descriptor.ContentHash)
            throw Error("DescriptorHash", "Compiled descriptor content identity differs.", VhdlStatus.IntegrityMismatch);
        HardwareModel model;
        try { model = CanonicalIr.Deserialize(descriptor.CanonicalIr, token); }
        catch (OperationCanceledException) { throw Error("Canceled", "Explicit descriptor admission canceled.", VhdlStatus.Canceled); }
        catch (InvalidIrException) { throw Error("DescriptorIR", "Compiled descriptor failed the accepted native verifier.", VhdlStatus.RejectedModel); }
        Check(token);
        if (model.Instances.Single(i => i.Instance == model.Root).Key != "global::" + descriptor.Name || model.Id != IrIdentity.Element("model", "top", "global::" + descriptor.Name))
            throw Error("DescriptorRoot", "Compiled descriptor name/root/native identity differs.", VhdlStatus.RejectedModel, model);
        return model;
    }

    private object ModelIdentity(HardwareModel model, string contentHash) => new
    {
        nativeSchema = model.Profile.Schema, irProfile = model.Profile.Id, semantics = model.Profile.Semantics, nativeDigest = model.Profile.ContractHash,
        modelId = model.Id, contentHash, sourceCatalogHash = CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { path = s.Path, hash = s.Hash, utf16Length = s.Utf16Length }).ToArray()))),
        buildInputFingerprint = VhdlModelData.InputFingerprint
    };

    private IReadOnlyDictionary<string, IrSourceFile> ReadCurrent(HardwareModel model, CancellationToken token)
    {
        var result = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
        long total = 0;
        try
        {
            if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw Error("SourceRoot", "The explicit source root is missing or redirected.", VhdlStatus.StaleSource, model);
            foreach (var source in model.Sources)
            {
                Check(token); VhdlWire.CheckPath(source.Path);
                string cursor = root;
                foreach (string part in source.Path.Split('/'))
                {
                    cursor = Path.Combine(cursor, part);
                    if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                        throw Error("SourceRedirected", "A declared source path is redirected.", VhdlStatus.StaleSource, model);
                }
                using var stream = new FileStream(cursor, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > 1048576 - total) throw Error("SourceBytes", "Current source snapshot exceeds its finite byte budget.", VhdlStatus.ResourceLimit, model);
                using var bytes = new MemoryStream(); var buffer = new byte[8192];
                while (true)
                {
                    Check(token); int count = stream.Read(buffer);
                    if (count == 0) break;
                    if (count > 1048576 - total) throw Error("SourceBytes", "Current source changed beyond its finite byte budget.", VhdlStatus.ResourceLimit, model);
                    total += count; bytes.Write(buffer, 0, count);
                }
                bytes.Position = 0;
                using var reader = new StreamReader(bytes, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
                string text = reader.ReadToEnd();
                result.Add(source.Path, IrSourceFile.FromText(source.Path, text));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
        { throw Error("SourceUnavailable", "A declared current source is missing, unreadable or malformed.", VhdlStatus.StaleSource, model); }
        return result;
    }
    private static VhdlAdmissionException Error(string code, string message, VhdlStatus status, HardwareModel? model = null)
    {
        var root = model?.Instances.FirstOrDefault(i => i.Instance == model.Root);
        return new(code, message, status, root?.Id, root?.Instance, root?.Source);
    }
    private static void Check(CancellationToken token)
    {
        if (token.IsCancellationRequested) throw Error("Canceled", "Explicit source admission canceled.", VhdlStatus.Canceled);
    }
}
