using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    internal static class NativeProfileBuilder
    {
        internal static IEnumerable<StructuredWidthBinding> WidthBindings(ElaboratedDesign design)
            => design.Widths.Select(w => new StructuredWidthBinding(w.Instance, w.ParameterKey, w.Width, w.ArgumentDeclaration, w.Source,
                w.DependencyDeclarations.Select(k => StructuredIdentity.Binding(design.Root, k)).Concat((design.MemoryMetadata ?? new MemoryModelMetadata()).DepthBindings.Where(d => d.Instance == w.Instance &&
                    (w.ArgumentDeclaration == "global::CSharpHDL.DepthAddress<" + d.ArgumentDeclaration + ">" || w.ArgumentDeclaration == "global::CSharpHDL.DepthCount<" + d.ArgumentDeclaration + ">")).Select(d => d.Id)).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal)));
        internal static StructuredDeclaredCatalog Merge(IEnumerable<StructuredDeclaredCatalog> catalogs, CancellationToken token)
        {
            var all = catalogs.ToArray();
            return new StructuredDeclaredCatalog(all.SelectMany(c => c.Types), all.SelectMany(c => c.Aggregates),
                new StructuredOrigins(all.SelectMany(c => c.Origins.Constructs), all.SelectMany(c => c.Origins.Contexts), all.SelectMany(c => c.Origins.Elements), new NativeLimits(), token),
                all.SelectMany(c => c.Evaluations), all.SelectMany(c => c.Streams), all.SelectMany(c => c.Latencies), all.SelectMany(c => c.Resources), all.SelectMany(c => c.Bindings));
        }
        internal static IEnumerable<StructuredBinding> Constants(ElaboratedDesign design)
        {
            var owner = design.Instances.Single(i => i.Instance == design.Root);
            return design.Constants.Select(c => new StructuredBinding(StructuredIdentity.Binding(design.Root, c.DeclarationKey), owner.Id, c.DeclarationKey, c.Name, c.Kind, c.Value, c.Source,
                c.TypeId, dependencies: c.DependencyDeclarations.Select(k => StructuredIdentity.Binding(design.Root, k)).OrderBy(k => k, StringComparer.Ordinal)));
        }
        internal static HardwareModel ProjectionDraft(Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation, ElaboratedDesign design, IReadOnlyList<NativeBankPlan> banks, ElaborationOptions options, CancellationToken token)
        {
            options.ProductionBudget.Reserve(null, design.Constants.Count + design.Widths.Count + design.Instances.Count + design.Storage.Count + design.Catalog.Aggregates.Count);
            var bindings = Constants(design).Concat(NativeProcessConstants.Read(compilation, design, options, token)).Concat(WidthBindings(design).Select(w => new StructuredBinding(StructuredIdentity.Binding(w.Instance, w.ParameterKey), design.Instances.Single(i => i.Instance == w.Instance).Id,
                w.ParameterKey, w.ParameterKey.Substring(w.ParameterKey.LastIndexOf('.') + 1), StructuredBindingKind.Width, w.Width.ToString(CultureInfo.InvariantCulture), w.Source,
                argumentDeclaration: w.ArgumentDeclaration, dependencies: w.Dependencies))).ToArray();
            var configuration = new StructuredConfiguration(design.Instances.Single(i => i.Instance == design.Root).Key.Replace("global::", ""), IrProfile.M17, NativeLimits.CreateScalarLimits(), bindings,
                closedTypeArguments: bindings.Where(b => b.Kind == StructuredBindingKind.Width || b.Kind == StructuredBindingKind.Type).Select(b => b.Id).Concat((design.MemoryMetadata ?? new MemoryModelMetadata()).DepthBindings.Select(d => d.Id)));
            options.ProductionBudget.Reserve(null, bindings.Sum(b => b.Dependencies.Count + 1));
            var rows = Rows(design.Storage, banks, null, token, NativeLimits.ForRegisterModel(design.Sources, banks.Count,
                banks.Any(b => b.BusProfile == NativeRegisterBank.WideBusVersion)));
            var origins = new List<StructuredElementOrigin>();
            foreach (var row in rows.Elements)
            {
                token.ThrowIfCancellationRequested(); var owner = design.Instances.Single(i => i.Instance == row.Instance);
                var context = design.Catalog.Origins.Elements.Single(o => o.ElementId == owner.Id);
                var ids = bindings.Where(b => design.Instances.Any(i => i.Id == b.OwnerId && (i.Instance == row.Instance || row.Instance.StartsWith(i.Instance + "/", StringComparison.Ordinal)))).Select(b => b.Id)
                    .Concat((design.MemoryMetadata ?? new MemoryModelMetadata()).DepthBindings.Where(d => d.Instance == row.Instance || row.Instance.StartsWith(d.Instance + "/", StringComparison.Ordinal)).Select(d => d.Id)).ToArray();
                origins.Add(new StructuredElementOrigin(StructuredIdentity.Origin(row.Id, row.Key), row.Id, row.Key, row.Source, contextIds: context.ContextIds, bindingIds: ids));
            }
            var metadata = new StructuredModelMetadata(design.Catalog.Types, design.Catalog.Aggregates, configuration, new StructuredOrigins(null, null, origins, new NativeLimits(), token), new NativeLimits(), token);
            return new HardwareModel(design.Root, design.Sources, design.Instances, design.Storage, null, null, design.Connections, IrProfile.M17, null, metadata, design.MemoryMetadata ?? new MemoryModelMetadata(), rows);
        }
        internal static HardwareModel Complete(HardwareModel scalar, ElaboratedDesign design, NativeRegisterGenerationPlan plan, ElaborationOptions options, CancellationToken token)
        {
            options.ProductionBudget.Reserve(null, scalar.Instances.Count + scalar.Storage.Count + scalar.Metadata.Origins.Elements.Count);
            string root = scalar.Instances.Single(i => i.Instance == scalar.Root).Key;
            var own = plan.Banks.Where(b => b.RootDeclarationKey == root).ToArray();
            bool wide = own.Any(b => b.BusProfile == NativeRegisterBank.WideBusVersion);
            var limits = NativeLimits.ForRegisterModel(scalar.Sources, own.Length, wide);
            var rows = Rows(scalar.Storage, own, plan.Sources, token, limits);
            var metadata = scalar.Metadata; var origins = metadata.Origins.Elements.ToList();
            var instanceOrigins = scalar.Instances.ToDictionary(i => i.Instance, i => metadata.Origins.Elements.Single(o => o.ElementId == i.Id), StringComparer.Ordinal);
            foreach (var row in rows.Elements)
            {
                token.ThrowIfCancellationRequested(); var owner = instanceOrigins[row.Instance];
                options.ProductionBudget.Reserve(row.Source, 1 + owner.ContextIds.Count + owner.BindingIds.Count);
                origins.Add(new StructuredElementOrigin(StructuredIdentity.Origin(row.Id, row.Key), row.Id, row.Key, row.Source, contextIds: owner.ContextIds, bindingIds: owner.BindingIds));
            }
            var artifacts = new List<NativeGeneratedArtifact>();
            var elementsList = new List<IrElement>();
            foreach (var element in Elements(scalar)) { token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(element.Source); elementsList.Add(element); }
            options.ProductionBudget.Reserve(null, elementsList.Count); var elements = elementsList.ToArray();
            foreach (var artifact in rows.Artifacts)
            {
                token.ThrowIfCancellationRequested(); var generated = plan.Sources.Single(s => s.RelativePath == artifact.RelativePath); var bank = own.Single(b => b.InstancePath == artifact.Instance && b.DeclarationKey == generated.BankDeclarationKey);
                var spans = new List<NativeGeneratedSpanAssociation>();
                bool wideBank = bank.BusProfile == NativeRegisterBank.WideBusVersion;
                var sections = wideBank ? generated.SpanMap.Where(m => m.Start != 0 || m.Length != generated.Text.Length).OrderBy(m => m.Start).ToArray() : null;
                var whole = wideBank ? generated.SpanMap.Single(m => m.Start == 0 && m.Length == generated.Text.Length) : null;
                if (wideBank && sections.Zip(sections.Skip(1), (left, right) => (long)left.Start + left.Length > right.Start).Any(overlap => overlap))
                    throw new InvalidIrException(new[] { new IrFinding("InvalidGeneratedArtifact", "Generated word sections overlap.", artifact.Id, artifact.Source) });
                var declarations = bank.Words.ToDictionary(w => w.DeclarationKey, w => w.Source, StringComparer.Ordinal);
                foreach (var element in elements.Where(e => e.Instance == artifact.Instance && e.Source != null && e.Source.Path == artifact.RelativePath))
                {
                    token.ThrowIfCancellationRequested();
                    NativeGeneratedSpanMap map;
                    if (wideBank)
                    {
                        // Generated word sections are disjoint. A larger
                        // executable span spanning sections belongs to the bank.
                        int first = 0, last = sections.Length;
                        while (first < last)
                        {
                            options.ProductionBudget.Reserve(element.Source);
                            int middle = first + (last - first) / 2;
                            if (sections[middle].Start <= element.Source.Start) first = middle + 1;
                            else last = middle;
                        }
                        options.ProductionBudget.Reserve(element.Source);
                        int index = first - 1;
                        var section = index < 0 ? null : sections[index];
                        long end = (long)element.Source.Start + element.Source.Length;
                        map = section != null && end <= (long)section.Start + section.Length ? section
                            : end <= whole.Length && element.Source.Start >= whole.Start ? whole : null;
                    }
                    else
                    {
                        options.ProductionBudget.Reserve(element.Source, generated.SpanMap.Count + 1);
                        map = generated.SpanMap.Where(m => m.Start <= element.Source.Start && (long)m.Start + m.Length >= (long)element.Source.Start + element.Source.Length).OrderBy(m => m.Length).FirstOrDefault();
                    }
                    if (map == null) throw new InvalidIrException(new[] { new IrFinding("InvalidGeneratedArtifact", "Generated IR has no actual writer span mapping.", element.Id, element.Source) });
                    var source = map.OriginalDeclarationKey == bank.DeclarationKey ? bank.Source : declarations[map.OriginalDeclarationKey];
                    spans.Add(new NativeGeneratedSpanAssociation(element.Id, map.OriginalDeclarationKey, source, element.Source, map.Role));
                }
                artifacts.Add(new NativeGeneratedArtifact(artifact.Instance, artifact.Key, artifact.Source, artifact.Role, artifact.RelativePath, artifact.Utf8Content, artifact.Sha256, artifact.DeclarationKeys, spans, artifact.OriginId, artifact.Id));
            }
            var files = scalar.Sources.ToDictionary(f => f.Path, StringComparer.Ordinal);
            foreach (var generated in plan.Sources.Where(s => s.Role != "Documentation" && own.Any(b => b.DeclarationKey == s.BankDeclarationKey)))
            {
                var catalog = options.ProductionBudget.NativeSources;
                files[generated.RelativePath] = catalog.Read(catalog.Tree(generated.RelativePath), options.SourceRoot, token);
            }
            rows = new NativeModelMetadata(rows.Banks, rows.Words, artifacts, rows.Contracts, NativeLimits.ForRegisterModel(files.Values.ToArray(), own.Length, wide), token);
            var finalMetadata = new StructuredModelMetadata(metadata.Types, metadata.Aggregates, metadata.Configuration,
                new StructuredOrigins(metadata.Origins.Constructs, metadata.Origins.Contexts, origins, rows.Limits, token), rows.Limits, token);
            var result = new HardwareModel(scalar.Root, files.Values, scalar.Instances, scalar.Storage, scalar.Expressions, scalar.Processes, scalar.Connections, IrProfile.M17, scalar.Id, finalMetadata, scalar.MemoryMetadata, rows);
            var findings = IrVerifier.Verify(result, files, token);
            if (findings.Count != 0) throw new InvalidIrException(findings);
            return result;
        }
        private static NativeModelMetadata Rows(IEnumerable<IrStorage> inventory, IReadOnlyList<NativeBankPlan> plans, IReadOnlyList<NativeGeneratedSource> sources, CancellationToken token, NativeLimits limits = null)
        {
            var storage = inventory.ToArray(); var banks = new List<NativeRegisterBank>(); var words = new List<NativeRegisterWord>(); var artifacts = new List<NativeGeneratedArtifact>(); var contracts = new List<NativeRegisterContract>();
            foreach (var bank in plans)
            {
                token.ThrowIfCancellationRequested(); string instance = bank.InstancePath, key = bank.DeclarationKey;
                string Id(string kind, string declaration) => IrIdentity.Element(kind, instance, declaration);
                string Port(string name) => name == null ? null : storage.Single(s => s.Instance == instance && s.Key == key + "." + name.TrimStart('@')).Id;
                string bankId = Id(NativeRegisterBank.ElementKind, key), contractKey = key + "/contract", contractId = Id(NativeRegisterContract.ElementKind, contractKey);
                var ownWords = new List<NativeRegisterWord>();
                if (sources != null)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        string wordKey = key + ".CONTRACT_ID" + i; uint value = bank.ContractWord(i);
                        ownWords.Add(new NativeRegisterWord(instance, wordKey, bank.Source, bankId, i * 4, 32, NativeRegisterAccess.ReadOnly, Bits(value), 0, uint.MaxValue, Port("__chdl_id_" + i), contractWordIndex: i,
                            originId: StructuredIdentity.Origin(Id(NativeRegisterWord.ElementKind, wordKey), wordKey)));
                    }
                }
                foreach (var word in bank.Words)
                {
                    token.ThrowIfCancellationRequested(); var fifo = word.Access == NativeRegisterAccess.FifoData ? new NativeFifoEndpoints(Port(word.ReadDataName), Port(word.ReadValidName), Port(word.ReadPopName), Port(word.WriteReadyName), Port(word.WritePushName), Port(word.WriteDataName)) : null;
                    ownWords.Add(new NativeRegisterWord(instance, word.DeclarationKey, word.Source, bankId, word.ByteOffset, 32, word.Access, Bits(word.Reset), word.WriteMask, word.Maximum, Port(word.ValueName),
                        sources != null && (word.Access == NativeRegisterAccess.ReadWrite || word.Access == NativeRegisterAccess.WriteOneToClear) ? Port(word.BackingName) : null,
                        Port(word.HardwareSetName), fifo, originId: StructuredIdentity.Origin(Id(NativeRegisterWord.ElementKind, word.DeclarationKey), word.DeclarationKey)));
                }
                var ownArtifacts = new List<NativeGeneratedArtifact>();
                foreach (var generated in sources == null ? Enumerable.Empty<NativeGeneratedSource>() : sources.Where(s => s.BankDeclarationKey == key))
                {
                    string ak = key + "/" + generated.Role;
                    ownArtifacts.Add(new NativeGeneratedArtifact(instance, ak, bank.Source, generated.Role, generated.RelativePath, generated.Text, IrIdentity.Hash(generated.Text),
                        new[] { key }.Concat(bank.Words.Select(w => w.DeclarationKey)), originId: StructuredIdentity.Origin(Id(NativeGeneratedArtifact.ElementKind, ak), ak)));
                }
                if (sources != null) contracts.Add(new NativeRegisterContract(instance, contractKey, bank.Source, bankId, bank.CanonicalProjectionJson, bank.ContractSha256, ownWords.Take(8).Select(w => w.Id),
                    originId: StructuredIdentity.Origin(contractId, contractKey)));
                banks.Add(new NativeRegisterBank(instance, key, bank.Source, bank.BusProfile, Port(bank.ClockName), Port(bank.ResetName),
                    new NativeBusEndpoints(Port(bank.RequestValidName), Port(bank.RequestReadyName), Port(bank.RequestWriteName), Port(bank.AddressName), Port(bank.WriteDataName), Port(bank.WriteStrobesName), Port(bank.ResponseValidName), Port(bank.ResponseReadyName), Port(bank.ReadDataName), Port(bank.ErrorName)),
                    ownWords.Select(w => w.Id), ownArtifacts.Select(a => a.Id), contractId, StructuredIdentity.Origin(bankId, key)));
                words.AddRange(ownWords); artifacts.AddRange(ownArtifacts);
            }
            return new NativeModelMetadata(banks, words, artifacts, contracts, limits, token);
        }
        private static string Bits(uint value) => Convert.ToString(value, 2).PadLeft(32, '0');
        private static IEnumerable<IrElement> Elements(HardwareModel model) => model.Instances.Cast<IrElement>().Concat(model.Storage).Concat(model.Expressions).Concat(model.Processes).Concat(model.Processes.SelectMany(p => p.Locals)).Concat(model.Processes.SelectMany(p => Statements(p.Body))).Concat(model.Connections);
        private static IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> body) { foreach (var s in body) { yield return s; foreach (var x in Statements(s.WhenTrue)) yield return x; foreach (var x in Statements(s.WhenFalse)) yield return x; } }
    }
}
