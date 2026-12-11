using System.Collections.ObjectModel;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public enum RuntimeSourceMode { CurrentCatalogVerified, FrozenArtifact }
public enum RuntimeOwnerKind { ExternalInput, Process, Alias, Memory, Resolver }

public sealed class RuntimeBinding
{
    internal RuntimeBinding(IrStorage storage, string canonicalId, RuntimeOwnerKind ownerKind, string ownerId)
    { Storage = storage; CanonicalId = canonicalId; OwnerKind = ownerKind; OwnerId = ownerId; }
    public IrStorage Storage { get; }
    public string CanonicalId { get; }
    public RuntimeOwnerKind OwnerKind { get; }
    public string OwnerId { get; }
}

/// <summary>Explicit verified data admission; no filesystem lookup or description activation.</summary>
public static class RuntimeLoader
{
    public static LoadedModel Load(ModelDescriptor descriptor, IReadOnlyDictionary<string, IrSourceFile> currentSources,
        RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor); ArgumentNullException.ThrowIfNull(currentSources);
        return Admit(descriptor.CanonicalIr, descriptor.ContentHash, descriptor, currentSources, RuntimeSourceMode.CurrentCatalogVerified, limits, cancellationToken);
    }

    public static LoadedModel LoadFrozen(ModelDescriptor descriptor, RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return Admit(descriptor.CanonicalIr, descriptor.ContentHash, descriptor, null, RuntimeSourceMode.FrozenArtifact, limits, cancellationToken);
    }

    public static LoadedModel LoadCanonical(string canonicalIr, string expectedContentHash,
        IReadOnlyDictionary<string, IrSourceFile> currentSources, RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentSources);
        return Admit(canonicalIr, expectedContentHash, null, currentSources, RuntimeSourceMode.CurrentCatalogVerified, limits, cancellationToken);
    }

    public static LoadedModel LoadCanonicalFrozen(string canonicalIr, string expectedContentHash,
        RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
        => Admit(canonicalIr, expectedContentHash, null, null, RuntimeSourceMode.FrozenArtifact, limits, cancellationToken);

    private static RuntimeException Invalid(string code, string text) => new(new RuntimeDiagnostic(RuntimeFailure.InvalidModel, text, code: code));
    internal static RuntimeLimits EffectiveM17Limits(RuntimeLimits requested, bool largeMemory = false)
        => new(
            maxWidth: Math.Min(requested.MaxWidth, 1_048_576),
            maxModelElements: Math.Min(requested.MaxModelElements, 100_000),
            maxDepth: Math.Min(requested.MaxDepth, 128),
            maxCanonicalChars: Math.Min(requested.MaxCanonicalChars, 67_108_864),
            maxStoredBits: Math.Min(requested.MaxStoredBits, largeMemory ? MemoryLimits.MaximumNativeStoredBits : 4_194_304),
            maxEvents: Math.Min(requested.MaxEvents, 262_144),
            maxTimestamps: Math.Min(requested.MaxTimestamps, 65_536),
            maxObservations: Math.Min(requested.MaxObservations, 262_144),
            maxObservationBits: Math.Min(requested.MaxObservationBits, 268_435_456),
            maxWork: Math.Min(requested.MaxWork, 1_000_000_000),
            deltaBudget: Math.Min(requested.DeltaBudget, 32),
            maxDiagnostics: Math.Min(requested.MaxDiagnostics, 256),
            maxQueuedBits: Math.Min(requested.MaxQueuedBits, 4_194_304),
            maxEventIdChars: Math.Min(requested.MaxEventIdChars, 128),
            maxDiagnosticChars: Math.Min(requested.MaxDiagnosticChars, 4096));
    internal static RuntimeLimits EffectiveM15Limits(RuntimeLimits requested, StructuredLimits declared)
        => new(
            maxWidth: Math.Min(requested.MaxWidth, declared.MaxWidth),
            maxModelElements: Math.Min(requested.MaxModelElements, declared.MaxElements),
            maxDepth: Math.Min(requested.MaxDepth, declared.MaxDepth),
            maxCanonicalChars: Math.Min(requested.MaxCanonicalChars, declared.MaxCanonicalCharacters),
            maxStoredBits: Math.Min(requested.MaxStoredBits, declared.MaxStoredBits),
            maxEvents: requested.MaxEvents,
            maxTimestamps: requested.MaxTimestamps,
            maxObservations: requested.MaxObservations,
            maxObservationBits: requested.MaxObservationBits,
            maxWork: Math.Min(requested.MaxWork, declared.MaxRuntimeWork),
            deltaBudget: requested.DeltaBudget,
            maxDiagnostics: requested.MaxDiagnostics,
            maxQueuedBits: requested.MaxQueuedBits,
            maxEventIdChars: requested.MaxEventIdChars,
            maxDiagnosticChars: requested.MaxDiagnosticChars);
    internal static RuntimeLimits EffectiveM30Limits(RuntimeLimits requested)
    {
        var limits = EffectiveM17Limits(requested);
        return new(maxWidth: limits.MaxWidth, maxModelElements: limits.MaxModelElements, maxDepth: limits.MaxDepth,
            maxCanonicalChars: limits.MaxCanonicalChars, maxStoredBits: limits.MaxStoredBits,
            maxEvents: Math.Min(limits.MaxEvents, 8192), maxTimestamps: Math.Min(limits.MaxTimestamps, 4096),
            maxObservations: limits.MaxObservations, maxObservationBits: limits.MaxObservationBits,
            maxWork: limits.MaxWork, deltaBudget: limits.DeltaBudget, maxDiagnostics: limits.MaxDiagnostics,
            maxQueuedBits: limits.MaxQueuedBits, maxEventIdChars: limits.MaxEventIdChars,
            maxDiagnosticChars: limits.MaxDiagnosticChars);
    }
    private static void Findings(IReadOnlyList<IrFinding> findings, RuntimeLimits limits)
    {
        if (findings.Count == 0) return;
        if (findings.Count > limits.MaxDiagnostics || findings.Count > 256)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Complete verifier findings exceed the declared diagnostic budget; no plan admitted.");
        var failure = findings.Any(f => f.Code == "ResourceLimit") ? RuntimeFailure.ResourceLimit : RuntimeFailure.InvalidModel;
        throw new RuntimeException(new RuntimeDiagnostic(failure, "Native model verification rejected the artifact.",
            sources: findings.Where(f => f.Source is not null).Select(f => f.Source), code: findings[0].Code, findings: findings));
    }

    private static LoadedModel Admit(string canonical, string expectedHash, ModelDescriptor? descriptor,
        IReadOnlyDictionary<string, IrSourceFile>? current, RuntimeSourceMode sourceMode, RuntimeLimits? requested, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(canonical); ArgumentNullException.ThrowIfNull(expectedHash);
        RuntimeValues.CheckCancellation(token);
        // Exact bounded header recognition chooses a cap, not admission. In
        // particular old oversized artifacts still fail before their hash copy.
        RuntimeLimits limits;
        bool m17Envelope;
        try
        {
            var m31Envelope = ResolvedLogicProfileEnvelope.IsSelected(canonical, token);
            var m30Envelope = ClockedProfileEnvelope.IsSelected(canonical, token) || m31Envelope;
            m17Envelope = NativeProfileEnvelope.IsSelected(canonical, token) || m30Envelope;
            limits = requested ?? (m30Envelope ? RuntimeLimits.ForM30() : m17Envelope ? RuntimeLimits.ForM17() : new RuntimeLimits());
            if (m17Envelope) limits = m30Envelope ? EffectiveM30Limits(limits) : EffectiveM17Limits(limits);
        }
        catch (OperationCanceledException) { throw new RuntimeException(RuntimeFailure.Canceled, "Model header admission canceled."); }
        if (canonical.Length > Math.Min(limits.MaxCanonicalChars, 67_108_864))
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Canonical artifact exceeds the character budget.");
        if (!RuntimeData.IsHash(expectedHash)) throw Invalid("ContentHashMismatch", "Expected content identity must be an exact lowercase SHA-256.");
        if (descriptor is not null &&
            (descriptor.FrontendVersion is not ("m02-frontend-v1" or "m15-frontend-v1" or "m16-frontend-v1" or "m17-frontend-v1" or "m30-frontend-v1" or "m31-frontend-v1" or IrProfile.AsyncRegisterResetFrontend or IrProfile.FixedPointFrontend) ||
             descriptor.Name.Length is < 1 or > 4096))
            throw Invalid("DescriptorEnvelope", "Descriptor frontend/name envelope is not supported.");
        long hashWork = 0;
        try
        {
            if (m17Envelope)
            {
                // Reserve the actual UTF8 hash buffer before allocating it.
                hashWork = new UTF8Encoding(false, true).GetByteCount(canonical);
                if (hashWork > limits.MaxWork)
                    throw new RuntimeException(RuntimeFailure.ResourceLimit, "Canonical hash copy exceeds the selected M17 work budget.");
            }
            RuntimeValues.CheckCancellation(token);
            if (IrIdentity.Hash(canonical) != expectedHash) throw Invalid("ContentHashMismatch", "Descriptor/artifact content hash does not match exact input bytes.");
        }
        catch (EncoderFallbackException) { throw Invalid("MalformedEncoding", "Canonical artifact contains invalid Unicode."); }
        RuntimeValues.CheckCancellation(token);
        HardwareModel model;
        try { model = CanonicalIr.Deserialize(canonical, token); }
        catch (OperationCanceledException) { throw new RuntimeException(RuntimeFailure.Canceled, "Model admission canceled."); }
        catch (InvalidIrException error) { Findings(error.Findings, limits); throw; }
        bool largeMemory = IrProfile.IsM17(model.Profile) && model.MemoryMetadata?.Limits.UsesLargeNativeAggregate == true;
        limits = requested ?? (largeMemory ? RuntimeLimits.ForM17LargeMemory() : IrProfile.IsM31(model.Profile) ? RuntimeLimits.ForM31() : IrProfile.IsM30(model.Profile) ? RuntimeLimits.ForM30() : IrProfile.IsM17(model.Profile) ? RuntimeLimits.ForM17() : new RuntimeLimits());
        if (ResolvedLogicRuntime.ClockProfile(model.Profile)) limits = EffectiveM30Limits(limits);
        else if (IrProfile.IsM17(model.Profile)) limits = EffectiveM17Limits(limits, largeMemory);
        if (descriptor is not null && !IrProfile.MatchesFrontend(model.Profile, descriptor.FrontendVersion))
            throw Invalid("DescriptorEnvelope", "Descriptor frontend does not match the verified native schema/profile.");
        if (ResolvedLogicRuntime.ClockProfile(model.Profile) && (model.MemoryMetadata is not null || model.RegisterMetadata is not null))
            throw Invalid("UnsupportedM30Catalog", "The M30 scalar-domain profile does not admit unqualified memory or register-bank port catalogs.");
        if (model.Metadata is { } declarations)
        {
            limits = EffectiveM15Limits(limits, declarations.Configuration.Limits);
            if (canonical.Length > limits.MaxCanonicalChars)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Canonical artifact exceeds its declared M15 character budget.");
        }
        Dictionary<string, IrSourceFile>? sourceCopy = null;
        if (current is not null)
        {
            sourceCopy = new(StringComparer.Ordinal);
            int sourceCap = IrProfile.IsM17(model.Profile)
                ? Math.Min(limits.MaxModelElements, model.RegisterMetadata!.Limits.MaxSourceFiles)
                : limits.MaxModelElements;
            foreach (var pair in current)
            {
                RuntimeValues.CheckCancellation(token);
                if (sourceCopy.Count >= sourceCap) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Current source catalog exceeds its count budget.");
                if (pair.Value is null || !sourceCopy.TryAdd(pair.Key, pair.Value)) throw Invalid("InvalidSource", "Current source catalog is invalid.");
            }
        }
        try
        {
            Findings(IrVerifier.Verify(model, sourceCopy, token, new IrVerificationLimits(limits.MaxWidth, limits.MaxModelElements, limits.MaxDepth)), limits);
        }
        catch (OperationCanceledException) { throw new RuntimeException(RuntimeFailure.Canceled, "Current-source verification canceled."); }
        if (descriptor is not null && model.Instances.Single(i => i.Instance == model.Root).Key != "global::" + descriptor.Name)
            throw Invalid("DescriptorIdentityMismatch", "Descriptor name does not identify its verified root declaration.");

        if (IrProfile.IsM16(model.Profile) || IrProfile.IsM17(model.Profile))
        {
            long copied = (long)model.Storage.Count + model.Connections.Count + (model.MemoryMetadata?.ReadPorts.Count ?? 0);
            if (copied > limits.MaxWork || copied > limits.MaxModelElements)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Memory planning reference copies exceed the effective model/work cap.");
            RuntimeValues.CheckCancellation(token);
        }
        var storage = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
        var processOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        var memoryOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        if (model.MemoryMetadata is { } memoryCatalog)
            foreach (var read in memoryCatalog.ReadPorts) { RuntimeValues.CheckCancellation(token); memoryOwners.Add(read.ResultRegisterId, read.Id); }
        long metadataItems = (model.Metadata?.ItemCount ?? 0) + (model.MemoryMetadata?.ItemCount ?? 0) + (model.RegisterMetadata?.ItemCount ?? 0)
            + (model.ClockMetadata is { } domains ? domains.Domains.Count + domains.ProcessDomains.Count + domains.Domains.Sum(d => d.ReleaseRegisters.Count) : 0)
            + (model.AsyncResets?.Processes.Sum(p => (long)p.Values.Count + 1) ?? 0)
            + (model.ResolutionMetadata?.ItemCount ?? 0);
        long work = (long)model.Sources.Count + model.Instances.Count + model.Storage.Count +
            model.Expressions.Count + model.Processes.Count + model.Connections.Count + metadataItems + hashWork;
        long literalBits = 0;
        void Charge(long count)
        {
            RuntimeValues.CheckCancellation(token);
            if (count > limits.MaxWork - work) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Model planning exceeds the work budget.");
            work += count;
        }
        void Writers(IEnumerable<IrStatement> body, string process)
        {
            foreach (var statement in body)
            {
                Charge(1);
                if (statement.Kind is IrStatementKind.Next or IrStatementKind.Drive or IrStatementKind.Release) processOwners[statement.Target!] = process;
                Writers(statement.WhenTrue, process); Writers(statement.WhenFalse, process);
            }
        }
        Charge(0);
        foreach (var process in model.Processes) { Charge(process.Locals.Count); Writers(process.Body, process.Id); }
        if ((IrProfile.IsM17(model.Profile) ? work - metadataItems - hashWork : ResolvedLogicRuntime.ClockProfile(model.Profile) ? work - hashWork : work) > limits.MaxModelElements) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Full model including statements/locals exceeds the element budget.");
        if (model.Metadata is { } metadata)
        {
            // The neutral counter covers decoded records/text. Admission also pays
            // for the complete supplied encoding, including markup and entities.
            Charge(canonical.Length);
            Charge(Math.Max(0, metadata.WorkCount - metadata.ItemCount));
            if (model.MemoryMetadata is { } memory) Charge(Math.Max(0, memory.WorkCount - memory.ItemCount));
            if (model.RegisterMetadata is { } registers) Charge(Math.Max(0, registers.WorkCount - registers.ItemCount));
        }
        foreach (var expression in model.Expressions)
            if (expression.Bits is { } bits)
            {
                Charge(bits.Length);
                if (bits.Length > limits.MaxStoredBits - literalBits) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Model literal payload exceeds the stored-bit budget.");
                literalBits += bits.Length;
            }
        if (model.AsyncResets is { } asyncResets)
        foreach (var reset in asyncResets.Processes.SelectMany(p => p.Values))
        {
            Charge(reset.Bits.Length);
            if (reset.Bits.Length > limits.MaxStoredBits - literalBits)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Register reset payload exceeds the stored-bit budget.");
            literalBits += reset.Bits.Length;
        }
        if (model.MemoryMetadata is { } imageCatalog)
        {
            foreach (var image in imageCatalog.Images)
            {
                if (image.Pages.Count != 0)
                {
                    long bits = (long)image.ImageWords.Count * image.Pages[0].Width;
                    Charge(bits);
                    if (bits > limits.MaxStoredBits - literalBits) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Memory image payload exceeds the stored-bit budget.");
                    literalBits += bits;
                    continue;
                }
                foreach (var word in image.ImageWords)
                {
                    Charge(word.Length);
                    if (word.Length > limits.MaxStoredBits - literalBits) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Memory image payload exceeds the stored-bit budget.");
                    literalBits += word.Length;
                }
            }
        }
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        string Resolve(string id)
        {
            if (roots.TryGetValue(id, out var cached)) return cached;
            var path = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal); var cursor = id;
            while (!roots.ContainsKey(cursor))
            {
                Charge(1);
                if (!seen.Add(cursor)) throw Invalid("AliasCycle", "Directed port alias topology contains a cycle.");
                path.Add(cursor);
                if (!incoming.TryGetValue(cursor, out var from)) break;
                cursor = from;
            }
            var root = roots.TryGetValue(cursor, out cached) ? cached : cursor;
            foreach (var item in path) roots[item] = root;
            return root;
        }
        var bindings = new Dictionary<string, RuntimeBinding>(StringComparer.Ordinal);
        long cells = literalBits;
        foreach (var item in model.Storage.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            Charge(1);
            var canonicalId = Resolve(item.Id);
            var root = storage[canonicalId];
            if (canonicalId == item.Id)
            {
                if (item.Type.Width > limits.MaxStoredBits - cells) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Model canonical cells/literals exceed the stored-bit budget.");
                cells += item.Type.Width;
            }
            var owner = root.Kind == IrStorageKind.Input ? root.Id : memoryOwners.TryGetValue(root.Id, out var memoryOwner) ? memoryOwner : processOwners.TryGetValue(root.Id, out var process) ? process : root.Id;
            var kind = canonicalId != item.Id ? RuntimeOwnerKind.Alias : root.Kind == IrStorageKind.Resolved && IrProfile.IsM31(model.Profile) ? RuntimeOwnerKind.Resolver : root.Kind == IrStorageKind.Input ? RuntimeOwnerKind.ExternalInput : memoryOwners.ContainsKey(root.Id) ? RuntimeOwnerKind.Memory : RuntimeOwnerKind.Process;
            bindings.Add(item.Id, new RuntimeBinding(item, canonicalId, kind, owner));
        }
        if (model.MemoryMetadata is { } banks)
        foreach (var memory in banks.Memories)
        {
            Charge(1);
            long payload = (long)memory.Depth * model.Metadata!.Types.Single(t => t.Id == memory.WordTypeId).Type.Width;
            if (payload > limits.MaxStoredBits - cells) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Memory/scalar/literal banks exceed the stored-bit budget.");
            cells += payload;
        }
        string? clockId = null;
        var m30Roots = new HashSet<string>(StringComparer.Ordinal);
        bool domainEvents = model.AsyncResets is not null || ResolvedLogicRuntime.ClockProfile(model.Profile);
        foreach (var process in model.Processes.Where(p => p.Kind == IrProcessKind.Clocked))
        {
            Charge(1);
            var root = Resolve(process.Clock!);
            if (domainEvents)
            {
                m30Roots.Add(root);
                int maximum = IrProfile.IsM31(model.Profile) ? MultiClockMetadata.MaximumResolvedRoots : 2;
                if (m30Roots.Count > maximum) throw Invalid("UnsupportedClockDomain", "Independent root clocks exceed the selected domain profile limit.");
            }
            else if (clockId is not null && clockId != root) throw Invalid("UnsupportedClockDomain", "Clock aliases do not resolve to one native root input.");
            clockId = root;
        }
        if (model.MemoryMetadata is { } clocks)
        foreach (var read in clocks.ReadPorts)
        {
            Charge(1); var root = Resolve(read.ClockId);
            if (clockId is not null && clockId != root) throw Invalid("UnsupportedClockDomain", "Scalar and memory clocks must resolve to the same native root input.");
            clockId = root;
        }
        if (model.RegisterMetadata is { } registerClocks)
        foreach (var bank in registerClocks.Banks)
        {
            Charge(1); var root = Resolve(bank.ClockId);
            if (clockId is not null && clockId != root) throw Invalid("UnsupportedClockDomain", "Register and scalar/memory clocks must resolve to the same native root input.");
            clockId = root;
        }
        if (domainEvents)
        {
            if (m30Roots.Count == 0 && IrProfile.IsM30(model.Profile)) throw Invalid("MissingClockDomain", "M30 requires explicit clocked-domain ownership.");
            clockId = m30Roots.Count == 1 ? m30Roots.Single() : null;
        }
        return new LoadedModel(model, expectedHash, limits, sourceMode,
            new ReadOnlyDictionary<string, RuntimeBinding>(bindings),
            new ReadOnlyDictionary<string, IrExpression>(model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal)), clockId);
    }
}
