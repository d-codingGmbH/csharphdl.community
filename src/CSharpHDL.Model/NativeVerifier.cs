using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace CSharpHDL.Model
{
    internal sealed class NativeBudgetException : Exception
    {
        private readonly string counter;
        private readonly long used, charge, maximum;

        internal NativeBudgetException(string counter, long used, long charge, long maximum)
        { this.counter = counter; this.used = used; this.charge = charge; this.maximum = maximum; }

        internal IrFinding Finding(HardwareModel model, string phase)
        {
            var root = model.Instances.FirstOrDefault(instance => instance.Instance == model.Root);
            string top = model.Metadata?.Configuration?.RootMetadataName ?? root?.Key ?? model.Root;
            string message = FormattableString.Invariant(
                $"M17 whole-model verification for {top} exceeded {counter} during {phase} (used {used}, attempted charge {charge}, maximum {maximum}).");
            return new IrFinding("ResourceLimit", message, model.Id, root?.Source);
        }
    }
    internal sealed class NativeAuditBudget
    {
        private readonly CancellationToken token; private readonly long maxWork, maxProducer;
        private long work, producer;
        internal NativeAuditBudget(HardwareModel model, CancellationToken token)
        {
            this.token = token; var l = model.RegisterMetadata?.Limits ?? new NativeLimits();
            maxWork = Math.Min(67108864, l.MaxDecodedWork); maxProducer = Math.Min(1000000, l.MaxProducerWork);
            producer = (model.Metadata?.ItemCount ?? 0) + (model.MemoryMetadata?.ProducerWork ?? 0) + (model.RegisterMetadata?.ProducerWork ?? 0);
            work = (model.Metadata?.WorkCount ?? 0) + (model.MemoryMetadata?.WorkCount ?? 0) + (model.RegisterMetadata?.WorkCount ?? 0);
            // One bounded preflight visit per retained record/reference is
            // included before the three audit passes share this ledger.
            work += producer;
        }
        internal void Check(long count = 1) => Charge(count, count);
        internal void Text(long count) => Charge(0, count);

        private void Charge(long producerCharge, long workCharge)
        {
            token.ThrowIfCancellationRequested();
            if (producerCharge < 0 || producerCharge > maxProducer - producer)
                throw new NativeBudgetException(nameof(NativeLimits.MaxProducerWork), producer, producerCharge, maxProducer);
            if (workCharge < 0 || workCharge > maxWork - work)
                throw new NativeBudgetException(nameof(NativeLimits.MaxDecodedWork), work, workCharge, maxWork);
            producer += producerCharge;
            work += workCharge;
        }
    }

    internal static class NativeVerifier
    {
        internal static string Kind(IrElement row)
        { if (row is NativeRegisterBank) return NativeRegisterBank.ElementKind; if (row is NativeRegisterWord) return NativeRegisterWord.ElementKind; if (row is NativeGeneratedArtifact) return NativeGeneratedArtifact.ElementKind; if (row is NativeRegisterContract) return NativeRegisterContract.ElementKind; return "unsupported-register-row"; }
        internal static bool ValidLimits(NativeLimits l, bool wideRegisterMap = false) => l != null && l.MaxCatalogItems > 0 && l.MaxCatalogItems <= 1000000 && l.MaxProducerWork > 0 && l.MaxProducerWork <= 1000000 && l.MaxDecodedWork > 0 && l.MaxDecodedWork <= 67108864 && l.MaxTextCharacters > 0 && l.MaxTextCharacters <= 67108864 && l.MaxBanks >= 0 && l.MaxBanks <= NativeLimits.MaximumBanks && l.MaxWordsPerBank > 0 && l.MaxWordsPerBank <= (wideRegisterMap ? NativeRegisterBank.WideWords : NativeRegisterBank.LegacyWords) && l.MaxArtifacts >= 0 && l.MaxArtifacts <= NativeLimits.MaximumRegisterArtifacts && l.MaxGeneratedFileBytes > 0 && l.MaxGeneratedFileBytes <= 1048576 && l.MaxGeneratedTotalBytes > 0 && l.MaxGeneratedTotalBytes <= NativeLimits.MaximumGeneratedRegisterBytes && l.MaxSourceFiles > 0 && l.MaxSourceFiles <= NativeLimits.MaximumSourceFiles && l.MaxSourceFileBytes > 0 && l.MaxSourceFileBytes <= NativeLimits.MaximumSourceFileBytes && l.MaxSourceCatalogCharacters > 0 && l.MaxSourceCatalogCharacters <= NativeLimits.MaximumSourceCatalogCharacters;
        internal static IReadOnlyList<IrFinding> Preflight(HardwareModel model, CancellationToken token, IrVerificationLimits requested)
        {
            token.ThrowIfCancellationRequested(); var r = model.RegisterMetadata; var source = model.Instances.FirstOrDefault()?.Source;
            IReadOnlyList<IrFinding> Fail(string code, string message) => new[] { new IrFinding(code, message, model.Id, source) };
            if (r == null || model.Metadata == null || model.MemoryMetadata == null) return Fail("MissingMetadata", "M17 requires complete scalar, memory and register catalogs, including explicit empty groups.");
            var l = r.Limits;
            if (!ValidLimits(l, r.Banks.Any(b => b.BusProfile == NativeRegisterBank.WideBusVersion))) return Fail("InvalidConfiguration", "M17 limits must be positive, finite and may only reduce the frozen caps.");
            long items = model.Metadata.ItemCount + model.MemoryMetadata.ItemCount + r.ItemCount;
            long decoded = model.Metadata.WorkCount + model.MemoryMetadata.WorkCount + r.WorkCount;
            long producer = model.Metadata.ItemCount + model.MemoryMetadata.ProducerWork + r.ProducerWork;
            // M15 WorkCount is exactly ItemCount plus decoded text lengths;
            // copies have their separate producer ledger and do not add text.
            long scalarText = model.Metadata.WorkCount - model.Metadata.ItemCount;
            if (producer > l.MaxProducerWork)
                return new[] { new NativeBudgetException(nameof(l.MaxProducerWork), 0, producer, l.MaxProducerWork).Finding(model, "catalog preflight") };
            if (decoded + producer > l.MaxDecodedWork)
                return new[] { new NativeBudgetException(nameof(l.MaxDecodedWork), 0, decoded + producer, l.MaxDecodedWork).Finding(model, "catalog preflight") };
            if (items > l.MaxCatalogItems || scalarText + model.MemoryMetadata.TextCharacters + r.TextCharacters > l.MaxTextCharacters || r.Banks.Count > l.MaxBanks || r.Artifacts.Count > l.MaxArtifacts || r.Words.Count > (long)l.MaxBanks * l.MaxWordsPerBank || r.Contracts.Count > l.MaxBanks)
                return Fail("ResourceLimit", "Composed M17 catalog records, text, banks or words exceed selected limits before indexing.");
            long generated = 0, sourceChars = 0;
            foreach (var a in r.Artifacts) { token.ThrowIfCancellationRequested(); generated += a.Utf8ByteLength; if (a.Utf8ByteLength > l.MaxGeneratedFileBytes || generated > l.MaxGeneratedTotalBytes) return Fail("ResourceLimit", "Generated source bytes exceed selected limits."); }
            foreach (var f in model.Sources) { token.ThrowIfCancellationRequested(); sourceChars += f.Utf16Length; if (f.Utf16Length > l.MaxSourceFileBytes || sourceChars > l.MaxSourceCatalogCharacters) return Fail("ResourceLimit", "Source catalog characters exceed the selected cap; actual byte bounds additionally belong to the source producer."); }
            if (model.Sources.Count > l.MaxSourceFiles) return Fail("ResourceLimit", "Source file count exceeds the selected cap.");
            foreach (var bank in r.Banks) if (bank.WordIds.Count > Math.Min(l.MaxWordsPerBank, NativeRegisterBank.WordCapacity(bank.BusProfile))) return Fail("ResourceLimit", "Bank word count exceeds the selected cap.");
            long executable = (long)model.Sources.Count + model.Instances.Count + model.Storage.Count + model.Expressions.Count + model.Processes.Count + model.Connections.Count;
            int cap = Math.Min(requested.MaxElements, model.Metadata.Configuration?.Limits?.MaxElements ?? 100000);
            int depth = Math.Min(requested.MaxDepth, model.Metadata.Configuration?.Limits?.MaxDepth ?? 128);
            if (executable > cap) return Fail("ResourceLimit", "Executable element count exceeds the selected cap before nested-buffer allocation.");
            foreach (var p in model.Processes)
            {
                token.ThrowIfCancellationRequested(); executable += p.Locals.Count;
                var pending = new Stack<Tuple<IReadOnlyList<IrStatement>, int>>(); pending.Push(Tuple.Create(p.Body, 0));
                while (pending.Count != 0)
                {
                    token.ThrowIfCancellationRequested(); var b = pending.Pop(); if (b.Item2 > depth || b.Item1.Count > cap - executable) return Fail("ResourceLimit", "Executable statement count/depth exceeds the selected cap before indexing."); executable += b.Item1.Count;
                    foreach (var s in b.Item1) { if (s.WhenTrue.Count != 0) pending.Push(Tuple.Create(s.WhenTrue, b.Item2 + 1)); if (s.WhenFalse.Count != 0) pending.Push(Tuple.Create(s.WhenFalse, b.Item2 + 1)); }
                }
            }
            return executable > cap ? Fail("ResourceLimit", "Executable element count exceeds the selected cap.") : new IrFinding[0];
        }
        internal static IReadOnlyList<IrFinding> Verify(HardwareModel model, CancellationToken token, IrVerificationLimits requested, NativeAuditBudget budget = null)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                // The required empty catalog still passes preflight. There are no
                // register rows, decoder paths or generated associations to check.
                if (model.RegisterMetadata.RowCount == 0) return Array.Empty<IrFinding>();
                return new Audit(model, token, budget ?? new NativeAuditBudget(model, token)).Run();
            }
            catch (NativeBudgetException error) { return new[] { error.Finding(model, "register audit") }; }
            catch (InvalidIrException e) { return e.Findings; }
            catch (Exception e) when (e is ArgumentException || e is FormatException || e is OverflowException || e is EncoderFallbackException)
            { return new[] { new IrFinding("InvalidRegisterDeclaration", "Malformed register catalog encoding or value.", model.Id, model.Instances.FirstOrDefault()?.Source) }; }
        }
        private sealed class Audit
        {
            private readonly HardwareModel model; private readonly NativeModelMetadata metadata; private readonly CancellationToken token; private readonly NativeAuditBudget budget;
            private readonly List<IrFinding> findings = new List<IrFinding>();
            private readonly Dictionary<string, IrElement> elements = new Dictionary<string, IrElement>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrStorage> storage = new Dictionary<string, IrStorage>(StringComparer.Ordinal);
            private readonly Dictionary<string, NativeRegisterBank> banks = new Dictionary<string, NativeRegisterBank>(StringComparer.Ordinal);
            private readonly Dictionary<string, NativeRegisterWord> words = new Dictionary<string, NativeRegisterWord>(StringComparer.Ordinal);
            private readonly Dictionary<string, NativeGeneratedArtifact> artifacts = new Dictionary<string, NativeGeneratedArtifact>(StringComparer.Ordinal);
            private readonly Dictionary<string, NativeGeneratedArtifact> artifactsByPath = new Dictionary<string, NativeGeneratedArtifact>(StringComparer.Ordinal);
            private readonly Dictionary<string, NativeRegisterContract> contracts = new Dictionary<string, NativeRegisterContract>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrSourceFile> files = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredElementOrigin> origins = new Dictionary<string, StructuredElementOrigin>(StringComparer.Ordinal);
            private readonly Dictionary<string, NativeGeneratedSpanAssociation> associations = new Dictionary<string, NativeGeneratedSpanAssociation>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> endpointOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            private ILookup<(string Bank, string Declaration), NativeRegisterWord> wordDeclarations;
            private ILookup<string, IrStatement> combinationalDrives;
            internal Audit(HardwareModel m, CancellationToken t, NativeAuditBudget b) { model = m; metadata = m.RegisterMetadata; token = t; budget = b; }
            private void Error(string code, string message, IrElement at) => findings.Add(new IrFinding(code, message, at?.Id ?? model.Id, at?.Source ?? model.Instances.FirstOrDefault()?.Source));
            private static bool Hash(string s) => s != null && s.Length == 64 && s.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');
            private static bool Same(IrSource a, IrSource b) => StructuredProfiles.SameSource(a, b);
            private bool Source(IrSource s)
            { budget.Check(); IrSourceFile f; return s != null && files.TryGetValue(s.Path ?? "", out f) && s.Hash == f.Hash && s.Start >= 0 && s.Length > 0 && (long)s.Start + s.Length <= f.Utf16Length && !string.IsNullOrWhiteSpace(s.Declaration); }
            internal IReadOnlyList<IrFinding> Run()
            {
                foreach (var f in model.Sources) { budget.Check(); files.Add(f.Path, f); }
                foreach (var e in StructuredProfiles.Elements(model)) { budget.Check(); elements.Add(e.Id, e); }
                foreach (var s in model.Storage) { budget.Check(); storage.Add(s.Id, s); }
                foreach (var o in model.Metadata.Origins.Elements) { budget.Check(); origins.Add(o.ElementId, o); }
                foreach (var b in metadata.Banks) { budget.Check(); banks.Add(b.Id, b); }
                foreach (var w in metadata.Words) { budget.Check(); words.Add(w.Id, w); }
                if (metadata.Banks.Any(b => b.BusProfile == NativeRegisterBank.WideBusVersion))
                {
                    budget.Check(metadata.Words.Count);
                    wordDeclarations = metadata.Words.Where(w => !w.ContractWordIndex.HasValue).ToLookup(w => (w.BankId, w.Key));
                    IEnumerable<IrStatement> Drives(IEnumerable<IrStatement> statements)
                    {
                        foreach (var statement in statements)
                        {
                            budget.Check();
                            if (statement.Kind == IrStatementKind.Drive) yield return statement;
                            foreach (var child in Drives(statement.WhenTrue)) yield return child;
                            foreach (var child in Drives(statement.WhenFalse)) yield return child;
                        }
                    }
                    combinationalDrives = model.Processes.Where(p => p.Kind == IrProcessKind.Combinational)
                        .SelectMany(p => Drives(p.Body)).ToLookup(statement => statement.Target, StringComparer.Ordinal);
                }
                foreach (var a in metadata.Artifacts)
                {
                    budget.Check(); artifacts.Add(a.Id, a);
                    if (artifactsByPath.TryGetValue(a.RelativePath ?? "", out var shared))
                    {
                        if (a.Sha256 != shared.Sha256 || a.Role != shared.Role || a.Key != shared.Key ||
                            !Same(a.Source, shared.Source) || !a.DeclarationKeys.SequenceEqual(shared.DeclarationKeys, StringComparer.Ordinal))
                            Error("InvalidGeneratedArtifact", "A shared path requires the exact same generated role, content and original declaration.", a);
                    }
                    else artifactsByPath.Add(a.RelativePath ?? "", a);
                }
                foreach (var c in metadata.Contracts) { budget.Check(); contracts.Add(c.Id, c); }
                foreach (var e in metadata.Elements)
                {
                    budget.Check(); StructuredElementOrigin origin; string id = e is NativeRegisterBank b ? b.OriginId : e is NativeRegisterWord w ? w.OriginId : e is NativeGeneratedArtifact a ? a.OriginId : ((NativeRegisterContract)e).OriginId;
                    if (!Source(e.Source) || !origins.TryGetValue(e.Id, out origin) || origin.Id != id || !Same(origin.Source, e.Source)) Error("InvalidOrigin", "Register row requires its complete verified real source/origin.", e);
                }
                foreach (var a in metadata.Artifacts) Artifact(a);
                if (findings.Count != 0) return findings;
                foreach (var b in metadata.Banks) Bank(b);
                foreach (var w in metadata.Words) Word(w);
                if (findings.Count != 0) return findings;
                foreach (var e in elements.Values)
                {
                    budget.Check(); if (e.Source != null && artifactsByPath.TryGetValue(e.Source.Path, out var generated) && generated.Role == "Decoder" && !(e is NativeGeneratedArtifact))
                        if (!associations.ContainsKey(e.Id)) Error("InvalidGeneratedArtifact", "Every generated executable element has an original declaration/span association.", e);
                }
                foreach (var artifact in metadata.Artifacts)
                { budget.Check(); if (metadata.Banks.Count(b => b.ArtifactIds.Contains(artifact.Id)) != 1) Error("InvalidGeneratedArtifact", "Every artifact belongs to exactly one bank.", artifact); }
                foreach (var c in metadata.Contracts) Contract(c);
                return findings;
            }
            private IrStorage Endpoint(string id, IrStorageKind kind, int width, bool logic, IrElement row, bool unique = true)
            {
                budget.Check(); IrStorage s;
                if (id == null || !storage.TryGetValue(id, out s) || s.Instance != row.Instance || s.Kind != kind || s.Type.Width != width || s.Type.Signed || s.Type.Domain != (logic ? IrDomain.Logic4 : IrDomain.Bits4))
                { Error("RegisterEndpointMismatch", "Endpoint has the wrong actual instance, direction or type.", row); return null; }
                if (unique)
                { string owner; if (endpointOwners.TryGetValue(id, out owner) && owner != row.Id) Error("MultipleOwners", "Register endpoints cannot be reassigned between logical owners.", row); else endpointOwners[id] = row.Id; }
                return s;
            }
            private void Refs(IEnumerable<string> refs, IEnumerable<string> expected, string message, IrElement row)
            { budget.Check(); var seen = new HashSet<string>(StringComparer.Ordinal); foreach (var id in refs) { budget.Check(); if (id == null || !seen.Add(id)) Error("InvalidRegisterDeclaration", "Duplicate or absent reference.", row); } if (!seen.SetEquals(expected)) Error("InvalidRegisterDeclaration", message, row); }
            private void Bank(NativeRegisterBank b)
            {
                budget.Check();
                if (b.AddressBits == 0 || b.Bus == null)
                { Error("UnsupportedRegisterProfile", "An exact supported 32-bit register bus profile is required.", b); return; }
                Endpoint(b.ClockId, IrStorageKind.Input, 1, true, b); Endpoint(b.ResetId, IrStorageKind.Input, 1, true, b);
                Endpoint(b.RequestValidId, IrStorageKind.Input, 1, true, b); Endpoint(b.RequestReadyId, IrStorageKind.Output, 1, true, b);
                Endpoint(b.RequestWriteId, IrStorageKind.Input, 1, true, b); Endpoint(b.AddressId, IrStorageKind.Input, b.AddressBits, false, b);
                var wd = Endpoint(b.WriteDataId, IrStorageKind.Input, 32, false, b); Endpoint(b.WriteStrobesId, IrStorageKind.Input, 4, false, b);
                Endpoint(b.ResponseValidId, IrStorageKind.Output, 1, true, b); Endpoint(b.ResponseReadyId, IrStorageKind.Input, 1, true, b);
                var rd = Endpoint(b.ReadDataId, IrStorageKind.Output, 32, false, b); Endpoint(b.ErrorId, IrStorageKind.Output, 1, true, b);
                var ids = new[] { b.ClockId, b.ResetId, b.RequestValidId, b.RequestReadyId, b.RequestWriteId, b.AddressId, b.WriteDataId, b.WriteStrobesId, b.ResponseValidId, b.ResponseReadyId, b.ReadDataId, b.ErrorId };
                budget.Check(ids.Length); if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) Error("RegisterEndpointMismatch", "Bus roles must have distinct endpoints.", b);
                if (wd != null && rd != null && wd.TypeId != rd.TypeId) Error("NominalTypeMismatch", "Bus data preserves one exact nominal unsigned32 type.", b);
                Refs(b.WordIds, metadata.Words.Where(w => w.BankId == b.Id).Select(w => w.Id), "Bank word membership must be exact.", b);
                var own = b.ArtifactIds.Where(artifacts.ContainsKey).Select(id => artifacts[id]).ToArray();
                if (own.Length != 3 || own.Select(a => a.Role).Distinct(StringComparer.Ordinal).Count() != 3 || own.Any(a => a.Instance != b.Instance || !Same(a.Source, b.Source))) Error("InvalidGeneratedArtifact", "Each bank owns its exact Decoder, Host and Documentation artifacts.", b);
                Refs(b.ArtifactIds, own.Select(a => a.Id), "Artifact membership differs.", b);
                NativeRegisterContract contract;
                if (!contracts.TryGetValue(b.ContractId ?? "", out contract) || contract.BankId != b.Id || metadata.Contracts.Count(c => c.BankId == b.Id) != 1) Error("InvalidRegisterProjection", "Bank must own exactly one declaration contract.", b);
                var offsets = new HashSet<int>(); foreach (var w in metadata.Words.Where(w => w.BankId == b.Id)) { budget.Check(); if (!offsets.Add(w.ByteOffset)) Error("RegisterOverlap", "Register byte addresses must be unique.", w); }
                var automatic = metadata.Words.Where(w => w.BankId == b.Id && w.ContractWordIndex.HasValue).ToArray();
                if (automatic.Length != 8 || !new HashSet<int>(automatic.Select(w => w.ContractWordIndex.Value)).SetEquals(Enumerable.Range(0, 8))) Error("InvalidRegisterProjection", "Eight distinct generated ID words are mandatory.", b);
            }
            private bool Generated(IrStorage s, NativeRegisterWord w)
            {
                NativeGeneratedSpanAssociation a; return s != null && associations.TryGetValue(s.Id, out a) && a.DeclarationKey == (w.ContractWordIndex.HasValue ? banks[w.BankId].Key : w.Key) && Same(a.DeclarationSource, w.ContractWordIndex.HasValue ? banks[w.BankId].Source : w.Source);
            }
            private bool GeneratedDrive(IrStorage output, NativeRegisterWord word)
            {
                if (output == null) return false; int count = 0;
                bool Matches(IrStatement statement)
                    => associations.TryGetValue(statement.Id, out var association) && association.DeclarationKey == word.Key &&
                        Same(association.DeclarationSource, word.Source);
                if (combinationalDrives != null)
                {
                    foreach (var drive in combinationalDrives[output.Id])
                    {
                        budget.Check(); count++;
                        if (!Matches(drive)) return false;
                    }
                    return count > 0;
                }
                bool Inspect(IEnumerable<IrStatement> body, int depth)
                {
                    if (depth > 128) return false;
                    foreach (var statement in body)
                    {
                        budget.Check();
                        if (statement.Kind == IrStatementKind.Drive && statement.Target == output.Id)
                        {
                            count++;
                            if (!Matches(statement)) return false;
                        }
                        if (!Inspect(statement.WhenTrue, depth + 1) || !Inspect(statement.WhenFalse, depth + 1)) return false;
                    }
                    return true;
                }
                foreach (var process in model.Processes.Where(p => p.Kind == IrProcessKind.Combinational)) if (!Inspect(process.Body, 0)) return false;
                return count > 0;
            }
            private void Word(NativeRegisterWord w)
            {
                budget.Check(); NativeRegisterBank b;
                if (!banks.TryGetValue(w.BankId ?? "", out b) || b.Instance != w.Instance) { Error("InvalidRegisterDeclaration", "Word bank/instance is absent or foreign.", w); return; }
                if (w.ByteOffset < 0 || w.ByteOffset > (1 << b.AddressBits) - 4 || w.ByteOffset % 4 != 0 || w.Width != 32 || !Enum.IsDefined(typeof(NativeRegisterAccess), w.Access) || w.ResetBits == null || w.ResetBits.Length != 32 || w.ResetBits.Any(c => c != '0' && c != '1')) { Error("InvalidRegisterDeclaration", "Word geometry, access or reset is invalid.", w); return; }
                if (w.ContractWordIndex.HasValue)
                { if (w.ContractWordIndex < 0 || w.ContractWordIndex > 7 || w.ByteOffset != w.ContractWordIndex.Value * 4 || w.Access != NativeRegisterAccess.ReadOnly || w.WriteMask != 0 || !Same(w.Source, b.Source)) Error("InvalidRegisterProjection", "Generated ID word must bind its exact bank/index/address.", w); }
                else if (w.ByteOffset < 32) Error("RegisterOverlap", "User words cannot overlap the eight generated ID words.", w);
                if (w.Access == NativeRegisterAccess.FifoData)
                {
                    if (w.Fifo == null || w.ValueId != null || w.BackingStorageId != null || w.HardwareSetId != null || w.ContractWordIndex.HasValue) { Error("InvalidRegisterDeclaration", "FIFO word has only its six explicit transaction endpoints.", w); return; }
                    budget.Check(6);
                    var fifoIds = new[] { w.ReadDataId, w.ReadValidId, w.ReadPopId, w.WriteReadyId, w.WritePushId, w.WriteDataId };
                    if (fifoIds.Distinct(StringComparer.Ordinal).Count() != 6) Error("RegisterEndpointMismatch", "The six FIFO roles require distinct actual endpoints.", w);
                    var read = Endpoint(w.ReadDataId, IrStorageKind.Input, 8, false, w); Endpoint(w.ReadValidId, IrStorageKind.Input, 1, true, w); var pop = Endpoint(w.ReadPopId, IrStorageKind.Output, 1, true, w);
                    Endpoint(w.WriteReadyId, IrStorageKind.Input, 1, true, w); var push = Endpoint(w.WritePushId, IrStorageKind.Output, 1, true, w); var data = Endpoint(w.WriteDataId, IrStorageKind.Output, 8, false, w);
                    if (read != null && data != null && read.TypeId != data.TypeId) Error("NominalTypeMismatch", "FIFO data roles preserve the same nominal8 type.", w);
                    if (!GeneratedDrive(pop, w) || !GeneratedDrive(push, w) || !GeneratedDrive(data, w)) Error("InvalidGeneratedArtifact", "FIFO software-effect outputs must be generated for this actual word.", w);
                    return;
                }
                if (w.Fifo != null) Error("InvalidRegisterDeclaration", "Only FIFO access may carry FIFO endpoints.", w);
                IrStorage value;
                if (w.ContractWordIndex.HasValue)
                {
                    if (!storage.TryGetValue(w.ValueId ?? "", out value) || value.Instance != w.Instance || value.Kind != IrStorageKind.Signal && value.Kind != IrStorageKind.Output || !value.Type.Equals(new IrType(32))) value = null;
                    if (value == null || !Generated(value, w)) Error("InvalidGeneratedArtifact", "ID value is an actual generated unsigned32 wire.", w);
                }
                else value = Endpoint(w.ValueId, w.Access == NativeRegisterAccess.ReadOnly ? IrStorageKind.Input : IrStorageKind.Output, 32, false, w);
                IrStorage busData; if (value != null && storage.TryGetValue(b.WriteDataId, out busData) && value.TypeId != busData.TypeId) Error("NominalTypeMismatch", "Register value and bus data nominal types differ.", w);
                if (w.Access == NativeRegisterAccess.ReadOnly)
                { if (w.BackingStorageId != null || w.HardwareSetId != null) Error("InvalidRegisterDeclaration", "Read-only values cannot own writable backing or hardware-set endpoints.", w); return; }
                var backing = Endpoint(w.BackingStorageId, IrStorageKind.Register, 32, false, w);
                if (backing != null && (backing.Initial != w.ResetBits || backing.TypeId != value?.TypeId || !Generated(backing, w))) Error("RegisterEndpointMismatch", "Writable backing must be this word's generated initialized nominal register.", w);
                if (Convert.ToUInt32(w.ResetBits, 2) > w.Maximum) Error("InvalidRegisterDeclaration", "Reset exceeds the selected maximum.", w);
                if (value != null && !GeneratedDrive(value, w)) Error("InvalidGeneratedArtifact", "Writable value must have this word's actual generated drive owner.", w);
                if (w.Access == NativeRegisterAccess.WriteOneToClear)
                { var hw = Endpoint(w.HardwareSetId, IrStorageKind.Input, 32, false, w); if (hw != null && hw.TypeId != value?.TypeId) Error("NominalTypeMismatch", "Hardware set preserves the word's nominal type.", w); }
                else if (w.HardwareSetId != null) Error("InvalidRegisterDeclaration", "Only W1C access has a hardware-set endpoint.", w);
            }
            private void Artifact(NativeGeneratedArtifact a)
            {
                budget.Check(); if (a.Role != "Decoder" && a.Role != "Host" && a.Role != "Documentation") { Error("InvalidGeneratedArtifact", "Unknown generated role.", a); return; }
                if (a.Utf8Content == null || a.Utf8Content.Length == 0 || a.Utf8Content[0] == '\ufeff' || a.Utf8Content.IndexOf('\r') >= 0 || !Hash(a.Sha256)) { Error("InvalidGeneratedArtifact", "Generated content is exact UTF8/LF without BOM and matches its SHA256.", a); return; }
                budget.Text(a.Utf8ByteLength); // reserve the actual hash's UTF8 copy before allocation
                if (IrIdentity.Hash(a.Utf8Content) != a.Sha256) { Error("InvalidGeneratedArtifact", "Generated content differs from its SHA256.", a); return; }
                if (IrIdentity.RelativePath(a.RelativePath) != a.RelativePath) Error("InvalidGeneratedArtifact", "Generated path must be normalized and project-local.", a);
                if (a.Role != "Documentation")
                { IrSourceFile file; if (!files.TryGetValue(a.RelativePath, out file) || file.Hash != a.Sha256 || file.Utf16Length != a.Utf8Content.Length) Error("InvalidGeneratedArtifact", "Generated syntax must exist in the actual source catalog.", a); }
                NativeRegisterBank owner = null;
                foreach (var b in metadata.Banks)
                {
                    budget.Check(1 + b.ArtifactIds.Count);
                    if (!b.ArtifactIds.Contains(a.Id, StringComparer.Ordinal)) continue;
                    if (owner != null) { Error("InvalidGeneratedArtifact", "Generated artifact must have one actual owning bank.", a); return; }
                    owner = b;
                }
                if (owner == null || owner.Instance != a.Instance) { Error("InvalidGeneratedArtifact", "Generated artifact has no actual owning bank in its instance.", a); return; }
                IrElement Declaration(string key)
                {
                    budget.Check(); if (key == owner.Key) return owner;
                    if (wordDeclarations != null) return wordDeclarations[(owner.Id, key)].FirstOrDefault();
                    foreach (var w in metadata.Words)
                    { budget.Check(); if (w.BankId == owner.Id && !w.ContractWordIndex.HasValue && w.Key == key) return w; }
                    return null;
                }
                var declarations = new HashSet<string>(StringComparer.Ordinal);
                foreach (var key in a.DeclarationKeys) { budget.Check(); if (key == null || !declarations.Add(key) || Declaration(key) == null) Error("InvalidGeneratedArtifact", "Generated declaration keys must uniquely name this owning bank or its actual original user words.", a); }
                foreach (var s in a.Spans)
                {
                    budget.Check(); IrElement element; var declaration = Declaration(s.DeclarationKey);
                    if (!elements.TryGetValue(s.ElementId ?? "", out element) || element.Instance != a.Instance || !declarations.Contains(s.DeclarationKey) || declaration == null || !Same(declaration.Source, s.DeclarationSource) || !Source(s.DeclarationSource) || s.GeneratedSource == null || s.GeneratedSource.Path != a.RelativePath || s.GeneratedSource.Hash != a.Sha256 || s.GeneratedSource.Start < 0 || s.GeneratedSource.Length <= 0 || (long)s.GeneratedSource.Start + s.GeneratedSource.Length > a.Utf8Content.Length || string.IsNullOrWhiteSpace(s.Role)) { Error("InvalidGeneratedArtifact", "Generated span must bind an actual element, original declaration and exact generated text.", a); continue; }
                    if (!(element is NativeRegisterWord) && !Same(element.Source, s.GeneratedSource)) Error("InvalidGeneratedArtifact", "Executable span remains the actual generated-tree span.", a);
                    if (associations.ContainsKey(element.Id)) Error("InvalidGeneratedArtifact", "Generated element association must be unique.", a); else associations.Add(element.Id, s);
                }
            }
            private void Contract(NativeRegisterContract c)
            {
                budget.Check(); NativeRegisterBank bank;
                if (!banks.TryGetValue(c.BankId ?? "", out bank) || c.Instance != bank.Instance || !Same(c.Source, bank.Source) || c.FirstOffset != 0 || c.WordBits != 32 || c.WordIds.Count != 8) { Error("InvalidRegisterProjection", "Contract must bind its actual bank and eight fixed words.", c); return; }
                string expected = NativeContractProjection.Reconcile(model, bank, c.CanonicalProjectionJson, budget);
                if (c.Sha256 != expected) Error("InvalidRegisterProjection", "Contract hash differs from its rederived declaration facts.", c);
                var automatic = metadata.Words.Where(w => w.BankId == bank.Id && w.ContractWordIndex.HasValue).OrderBy(w => w.ContractWordIndex.Value).ToArray();
                if (!c.WordIds.SequenceEqual(automatic.Select(w => w.Id), StringComparer.Ordinal)) Error("InvalidRegisterProjection", "Contract word IDs are in exact digest-address order.", c);
                for (int i = 0; i < automatic.Length && i < 8; i++)
                {
                    uint value = 0; for (int j = 0; j < 4; j++) value |= uint.Parse(expected.Substring(i * 8 + j * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) << (8 * j);
                    var bits = Convert.ToString(value, 2).PadLeft(32, '0'); var word = automatic[i];
                    var drives = model.Processes.Where(p => p.Kind == IrProcessKind.Combinational).SelectMany(p => p.Body).Where(s => s.Kind == IrStatementKind.Drive && s.Target == word.ValueId).ToArray();
                    IrElement expression; var literal = drives.Length == 1 && elements.TryGetValue(drives[0].Value, out expression) ? expression as IrExpression : null;
                    if (word.ResetBits != bits || literal == null || literal.Op != IrOp.Literal || literal.Bits != bits) Error("InvalidRegisterProjection", "ID constants are actual directly driven exact digest words.", word);
                }
            }
        }
    }
}
