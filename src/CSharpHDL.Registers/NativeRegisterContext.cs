using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.Registers;

/// <summary>Exact current-source data binding. Serialized context data grants no session or operation authority.</summary>
public sealed class NativeRegisterContext
{
    public const string Version = "m17-native-register-context-v1";
    private static bool IsHash(string? value) => value is not null && value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private NativeRegisterContext(LoadedModel model, NativeRegisterBank bank, IReadOnlyDictionary<string, IrSourceFile> sources,
        IReadOnlyDictionary<string, string> endpoints, string configurationHash, string sourceHash, string projection, string json, CancellationToken token)
    {
        Model = model; Bank = bank; Sources = sources; Endpoints = endpoints; ConfigurationHash = configurationHash;
        SourceCatalogHash = sourceHash; CanonicalProjectionJson = projection; CanonicalJson = json; Identity = IrIdentity.Hash(json);
        token.ThrowIfCancellationRequested();
    }
    public LoadedModel Model { get; }
    public NativeRegisterBank Bank { get; }
    public IReadOnlyDictionary<string, IrSourceFile> Sources { get; }
    public IReadOnlyDictionary<string, string> Endpoints { get; }
    public string ContentHash => Model.ContentHash;
    public string ConfigurationHash { get; }
    public string SourceCatalogHash { get; }
    public string CanonicalProjectionJson { get; }
    public string ContractSha256 => Model.Model.RegisterMetadata.Contracts.Single(c => c.Id == Bank.ContractId).Sha256;
    public string CanonicalJson { get; }
    public string Identity { get; }
    public string ClockId => Endpoints["Clock"];
    public string ResetId => Endpoints["Reset"];
    public string RequestValidId => Endpoints["RequestValid"];
    public string RequestReadyId => Endpoints["RequestReady"];
    public string RequestWriteId => Endpoints["RequestWrite"];
    public string AddressId => Endpoints["Address"];
    public string WriteDataId => Endpoints["WriteData"];
    public string WriteStrobesId => Endpoints["WriteStrobes"];
    public string ResponseValidId => Endpoints["ResponseValid"];
    public string ResponseReadyId => Endpoints["ResponseReady"];
    public string ReadDataId => Endpoints["ReadData"];
    public string ErrorId => Endpoints["Error"];

    public static NativeRegisterContext Create(LoadedModel current, string bankId, string expectedContentHash,
        string expectedConfigurationHash, IReadOnlyDictionary<string, IrSourceFile> expectedCurrentSources,
        string expectedCanonicalProjectionJson, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(current); ArgumentNullException.ThrowIfNull(expectedCurrentSources);
        token.ThrowIfCancellationRequested();
        RuntimeException Error(string code, string message) => new(new RuntimeDiagnostic(
            code == "ResourceLimit" ? RuntimeFailure.ResourceLimit : RuntimeFailure.InvalidModel, message, code: code,
            modelId: current.ModelId, instance: current.Model.Root));
        long work = 0; long cap = Math.Min(67_108_864, current.Limits.MaxWork);
        void Charge(long count)
        { token.ThrowIfCancellationRequested(); if (count < 0 || count > cap - work) throw Error("ResourceLimit", "Register context exceeds its finite input/copy budget."); work += count; }
        void Text(string? value)
        { if (value is not null) Charge(value.Length); }
        Text(bankId); Text(expectedContentHash); Text(expectedConfigurationHash); Text(expectedCanonicalProjectionJson);
        if (!IsHash(bankId) || !IsHash(expectedContentHash) || !IsHash(expectedConfigurationHash) || expectedCanonicalProjectionJson is null)
            throw Error("ForeignContext", "Register context requires complete exact identities and a declaration projection.");
        if (!IrProfile.IsM17(current.Model.Profile) || current.SourceMode != RuntimeSourceMode.CurrentCatalogVerified || current.Model.RegisterMetadata is null)
            throw Error("ForeignContext", "Native register transport requires an exact current-catalog M17 model.");
        if (current.ContentHash != expectedContentHash) throw Error("StaleSource", "Current content identity differs from the expected source-bound descriptor.");
        var sources = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
        foreach (var pair in expectedCurrentSources)
        {
            Charge(1);
            if (sources.Count >= Math.Min(NativeLimits.MaximumSourceFiles, current.Model.RegisterMetadata.Limits.MaxSourceFiles)) throw Error("ResourceLimit", "Current register source catalog exceeds its count cap.");
            if (pair.Value is null) throw Error("StaleSource", "A current source record is absent.");
            Text(pair.Key); Text(pair.Value.Path); Text(pair.Value.Hash);
            if (pair.Key != pair.Value.Path || !IsHash(pair.Value.Hash) || pair.Value.Utf16Length < 0 || !sources.TryAdd(pair.Key, pair.Value))
                throw Error("StaleSource", "Current source catalog has an invalid or duplicate record.");
        }
        if (sources.Count != current.Model.Sources.Count || current.Model.Sources.Any(s => !sources.TryGetValue(s.Path, out var actual) || s.Hash != actual.Hash || s.Utf16Length != actual.Utf16Length))
            throw Error("StaleSource", "Current originals and freshly generated source catalog differ from the loaded model.");
        var findings = IrVerifier.Verify(current.Model, sources, token, new IrVerificationLimits(current.Limits.MaxWidth, current.Limits.MaxModelElements, current.Limits.MaxDepth));
        if (findings.Count != 0) throw Error(findings.Any(f => f.Code == "ResourceLimit") ? "ResourceLimit" : "StaleSource", "Current register model verification failed.");
        Charge(3 * (long)expectedCanonicalProjectionJson.Length);
        var bank = current.Model.RegisterMetadata.Banks.SingleOrDefault(b => b.Id == bankId) ?? throw Error("ForeignContext", "Register bank is absent from this exact model.");
        var contract = current.Model.RegisterMetadata.Contracts.Single(c => c.Id == bank.ContractId);
        if (contract.CanonicalProjectionJson != expectedCanonicalProjectionJson) throw Error("StaleSource", "Expected original-source declaration projection differs from the verified bank.");
        var configuration = current.Model.RegisterMetadata.ConfigurationHash(current.Model.Metadata.Configuration, current.Model.MemoryMetadata, token);
        if (configuration != expectedConfigurationHash) throw Error("StaleSource", "Expected complete scalar/memory/register configuration differs.");
        var roles = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["Clock"] = bank.ClockId, ["Reset"] = bank.ResetId, ["RequestValid"] = bank.RequestValidId,
            ["RequestReady"] = bank.RequestReadyId, ["RequestWrite"] = bank.RequestWriteId, ["Address"] = bank.AddressId,
            ["WriteData"] = bank.WriteDataId, ["WriteStrobes"] = bank.WriteStrobesId, ["ResponseValid"] = bank.ResponseValidId,
            ["ResponseReady"] = bank.ResponseReadyId, ["ReadData"] = bank.ReadDataId, ["Error"] = bank.ErrorId
        };
        var canonical = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var driven = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            Charge(1); var binding = current.Bindings[role.Value]; var id = binding.CanonicalId;
            bool input = role.Key is "Clock" or "Reset" or "RequestValid" or "RequestWrite" or "Address" or "WriteData" or "WriteStrobes" or "ResponseReady";
            if (input && (!current.Bindings.TryGetValue(id, out var owner) || owner.OwnerKind != RuntimeOwnerKind.ExternalInput || !driven.Add(id)))
                throw Error("ForeignContext", "Host-controlled bus roles must resolve to distinct external native inputs.");
            canonical.Add(role.Key, id);
        }
        if (canonical["Clock"] != current.ClockId) throw Error("ForeignContext", "The register bank clock differs from the actual model clock.");
        // This fixed key order is the context's canonical source-catalog form.
        // Reserve worst-case escaped UTF8 working data before serialization.
        long sourceText = sources.Values.Sum(s => (long)s.Path.Length + s.Hash.Length + 32);
        Charge(6 * sourceText);
        var sourceJson = JsonSerializer.Serialize(sources.Values.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new { hash = s.Hash, length = s.Utf16Length, path = s.Path }));
        var sourceHash = IrIdentity.Hash(sourceJson);
        var catalogs = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["aggregates"] = StructuredModelMetadata.AggregatesVersion, ["configuration"] = NativeModelMetadata.ConfigurationVersion,
            ["fifoContracts"] = MemoryModelMetadata.FifoContractsVersion, ["memories"] = MemoryModelMetadata.MemoriesVersion,
            ["metadata"] = StructuredModelMetadata.MetadataVersion, ["origins"] = NativeModelMetadata.OriginsVersion,
            ["registers"] = NativeModelMetadata.RegistersVersion, ["types"] = StructuredModelMetadata.TypesVersion
        };
        var data = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["bankId"] = bank.Id, ["catalogVersions"] = catalogs, ["configurationHash"] = configuration,
            ["contentHash"] = current.ContentHash, ["contractHash"] = contract.Sha256, ["endpoints"] = canonical,
            ["frontend"] = "m17-frontend-v1", ["instanceId"] = current.Model.Instances.Single(i => i.Instance == bank.Instance).Id,
            ["modelId"] = current.ModelId, ["nativeProfile"] = current.Model.Profile.Id, ["nativeRules"] = current.Model.Profile.NativeRules,
            ["nativeSchema"] = current.Model.Profile.Schema, ["profileContractHash"] = current.Model.Profile.ContractHash,
            ["schema"] = "chdl.native.register-context.v1", ["semantics"] = current.Model.Profile.Semantics,
            ["sourceCatalogHash"] = sourceHash, ["sourceMode"] = current.SourceMode.ToString(), ["version"] = Version
        };
        Charge(16_384);
        var json = JsonSerializer.Serialize(data);
        if (json.Length > 65_536 || new UTF8Encoding(false, true).GetByteCount(json) > 65_536) throw Error("ResourceLimit", "Register context encoding exceeds64KiB.");
        token.ThrowIfCancellationRequested();
        return new NativeRegisterContext(current, bank, new ReadOnlyDictionary<string, IrSourceFile>(sources),
            new ReadOnlyDictionary<string, string>(canonical), configuration, sourceHash, expectedCanonicalProjectionJson, json, token);
    }
}
