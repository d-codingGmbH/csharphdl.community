using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CSharpHDL.Compiler
{
    internal static class NativeGenerationPlanner
    {
        internal static IEnumerable<INamedTypeSymbol> Roots(CSharpCompilation compilation, ApiSymbols api, CancellationToken token)
        {
            IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol n) => n.GetTypeMembers().Concat(n.GetNamespaceMembers().SelectMany(Types));
            var modules = Types(compilation.Assembly.GlobalNamespace).Where(t => api.Attribute(t, "ModuleAttribute") != null).ToArray();
            var children = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var type in modules) foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
            {
                token.ThrowIfCancellationRequested();
                if (api.Attribute(field, "InstanceAttribute") == null) continue;
                var child = (field.Type is IArrayTypeSymbol array ? array.ElementType : field.Type) as INamedTypeSymbol;
                if (child != null) children.Add(child.OriginalDefinition);
            }
            return modules.Where(t => t.Arity == 0 && t.ContainingType == null && !children.Contains(t.OriginalDefinition)).OrderBy(ApiSymbols.TypeKey, StringComparer.Ordinal);
        }
        internal static NativePreparedCompilation Prepare(CSharpCompilation compilation, ElaborationOptions options, CancellationToken token, string selectedRoot = null)
        {
            token.ThrowIfCancellationRequested(); var api = ApiSymbols.Create(compilation, options.Profile);
            var findings = new List<FrontendFinding>(); var banks = new List<NativeBankPlan>(); var sources = new List<NativeGeneratedSource>();
            NativePreparedCompilation Finish(CSharpCompilation c) => new NativePreparedCompilation(c, new NativeRegisterGenerationPlan(banks, sources, findings));
            if (api == null) { findings.Add(new FrontendFinding("UnsupportedApi", "The genuine M17 abstraction reference is required.", null, ruleId: "M01-BND-HOST")); return Finish(compilation); }
            var catalog = options.ProductionBudget.NativeSources;
            foreach (var tree in compilation.SyntaxTrees)
            {
                catalog.Read(tree, options.SourceRoot, token, requirePath: false);
                options.ProductionBudget.Reserve(null);
            }
            foreach (var tree in compilation.SyntaxTrees)
            {
                var semantic = compilation.GetSemanticModel(tree);
                foreach (var declaration in tree.GetRoot(token).DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    token.ThrowIfCancellationRequested(); var type = semantic.GetDeclaredSymbol(declaration, token);
                    if (type != null && api.Attribute(type, "RegisterBankAttribute") != null && api.Attribute(type, "ModuleAttribute") == null)
                    {
                        var file = catalog.Read(tree, options.SourceRoot, token);
                        findings.Add(new FrontendFinding("InvalidRegisterDeclaration", "RegisterBank belongs on an actual partial Module.", new IrSource(file.Path, file.Hash, declaration.SpanStart, declaration.Span.Length, ApiSymbols.DeclarationKey(type)), ruleId: "M01-BND-HOST"));
                    }
                }
            }
            var roots = selectedRoot == null ? Roots(compilation, api, token).ToArray() : new[] { compilation.GetTypeByMetadataName(selectedRoot) };
            if (roots.Any(r => r == null)) { findings.Add(new FrontendFinding("InvalidRegisterDeclaration", "The selected root is absent.", null, ruleId: "M01-BND-HOST")); return Finish(compilation); }
            if (roots.Length == 0)
            {
                foreach (var tree in compilation.SyntaxTrees) foreach (var node in tree.GetRoot(token).DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    token.ThrowIfCancellationRequested(); var type = compilation.GetSemanticModel(tree).GetDeclaredSymbol(node, token);
                    if (type == null || api.Attribute(type, "ModuleAttribute") == null) continue;
                    var file = catalog.Read(tree, options.SourceRoot, token);
                    findings.Add(new FrontendFinding("CyclicHierarchy", "A nonempty M17 module graph requires a maximal closed source root.", new IrSource(file.Path, file.Hash, node.SpanStart, node.Span.Length, ApiSymbols.DeclarationKey(type)), ruleId: "M01-BND-HOST")); return Finish(compilation);
                }
            }
            foreach (var root in roots)
            {
                token.ThrowIfCancellationRequested();
                var result = SymbolElaborator.DiscoverRegisters(compilation, root.ToDisplayString(), options, token, out var ownBanks);
                if (!result.Success) { findings.AddRange(result.Findings); continue; }
                if (ownBanks.Count == 0) continue;
                long requested = (long)banks.Count + ownBanks.Count;
                if (requested > NativeLimits.MaximumBanks)
                {
                    findings.Add(new FrontendFinding("ResourceLimit", FormattableString.Invariant(
                        $"Register bank usage {requested} exceeds the limit of {NativeLimits.MaximumBanks} instances."),
                        ownBanks.FirstOrDefault()?.Source, ruleId: "M01-BND-HOST"));
                    continue;
                }
                var draft = NativeProfileBuilder.ProjectionDraft(compilation, result.Design, ownBanks, options, token);
                foreach (var bank in ownBanks)
                {
                    token.ThrowIfCancellationRequested();
                    bank.RootDeclarationKey = ApiSymbols.TypeKey(root);
                    bank.CanonicalProjectionJson = NativeContractProjection.Create(draft, IrIdentity.Element(NativeRegisterBank.ElementKind, bank.InstancePath, bank.DeclarationKey), token);
                    bank.ContractSha256 = IrIdentity.Hash(bank.CanonicalProjectionJson);
                    options.ProductionBudget.Reserve(bank.Source);
                    options.ProductionBudget.Text(bank.Source, bank.CanonicalProjectionJson, bank.ContractSha256);
                    banks.Add(bank);
                }
            }
            if (findings.Count != 0) return Finish(compilation);
            var paths = new HashSet<string>(StringComparer.Ordinal);
            long generatedBytes = 0;
            foreach (var definition in banks.GroupBy(b => b.DefinitionTypeKey, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var bank = definition.First();
                if (definition.Count() > 1)
                {
                    var hashes = Array.AsReadOnly(definition.Select(b => b.ContractSha256).Distinct(StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal).ToArray());
                    foreach (var use in definition) use.SharedContractHashes = hashes;
                }
                foreach (var generated in NativeRegisterSourceWriter.Generate(bank, token))
                {
                    options.ProductionBudget.Reserve(bank.Source, generated.SpanMap.Count + 1);
                    options.ProductionBudget.Text(bank.Source, generated.Text);
                    generatedBytes += Encoding.UTF8.GetByteCount(generated.Text);
                    if (generatedBytes > NativeLimits.MaximumGeneratedRegisterBytes)
                    {
                        findings.Add(new FrontendFinding("ResourceLimit", FormattableString.Invariant(
                            $"Generated register source usage {generatedBytes} bytes exceeds the limit of {NativeLimits.MaximumGeneratedRegisterBytes} bytes."),
                            bank.Source, ruleId: "M01-BND-HOST"));
                        return Finish(compilation);
                    }
                    if (catalog.Contains(generated.RelativePath) || !paths.Add(generated.RelativePath))
                    {
                        findings.Add(new FrontendFinding("InvalidRegisterDeclaration", "Generated register path collides with an existing source.",
                            bank.Source, ruleId: "M01-BND-HOST"));
                        continue;
                    }
                    sources.Add(generated);
                }
            }
            if (findings.Count != 0) return Finish(compilation);
            var parse = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions ?? CSharpParseOptions.Default;
            var trees = sources.Where(s => s.Role != "Documentation").Select(s => CSharpSyntaxTree.ParseText(s.Text, parse, s.RelativePath, Encoding.UTF8, token)).ToArray();
            foreach (var tree in trees) catalog.Read(tree, options.SourceRoot, token);
            return Finish(compilation.AddSyntaxTrees(trees));
        }
    }
}
