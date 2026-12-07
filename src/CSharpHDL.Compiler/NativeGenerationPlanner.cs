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
            long chars = 0; int files = 0;
            foreach (var tree in compilation.SyntaxTrees)
            {
                token.ThrowIfCancellationRequested(); var text = tree.GetText(token); chars += text.Length;
                if (++files > 64 || text.Length > 1048576 || chars > 16777216 || Encoding.UTF8.GetByteCount(text.ToString()) > 1048576)
                {
                    IrSource source = null;
                    if (text.Length <= 16777216)
                    {
                        token.ThrowIfCancellationRequested();
                        string path = null;
                        try { path = SourcePaths.Relative(tree.FilePath, options.SourceRoot); }
                        catch (ArgumentException) { /* No invented path for a source outside its declared root. */ }
                        if (path != null) source = new IrSource(path, IrIdentity.Hash(text.ToString()), 0, 0, path);
                        token.ThrowIfCancellationRequested();
                    }
                    findings.Add(new FrontendFinding("ResourceLimit", "M17 source files exceed the finite count/UTF8/character envelope.", source, ruleId: "M01-BND-HOST")); return Finish(compilation);
                }
                options.ProductionBudget.Reserve(null); options.ProductionBudget.SourceText(tree, text.Length); options.ProductionBudget.TextLength(null, text.Length);
                var semantic = compilation.GetSemanticModel(tree);
                foreach (var declaration in tree.GetRoot(token).DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    token.ThrowIfCancellationRequested(); var type = semantic.GetDeclaredSymbol(declaration, token);
                    if (type != null && api.Attribute(type, "RegisterBankAttribute") != null && api.Attribute(type, "ModuleAttribute") == null)
                    { findings.Add(new FrontendFinding("InvalidRegisterDeclaration", "RegisterBank belongs on an actual partial Module.", new IrSource(ExpressionBinding.Path(tree.FilePath, options.SourceRoot), IrIdentity.Hash(text.ToString()), declaration.SpanStart, declaration.Span.Length, ApiSymbols.DeclarationKey(type)), ruleId: "M01-BND-HOST")); }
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
                    findings.Add(new FrontendFinding("CyclicHierarchy", "A nonempty M17 module graph requires a maximal closed source root.", new IrSource(ExpressionBinding.Path(tree.FilePath, options.SourceRoot), IrIdentity.Hash(tree.GetText(token).ToString()), node.SpanStart, node.Span.Length, ApiSymbols.DeclarationKey(type)), ruleId: "M01-BND-HOST")); return Finish(compilation);
                }
            }
            var definitions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in roots)
            {
                token.ThrowIfCancellationRequested();
                var result = SymbolElaborator.DiscoverRegisters(compilation, root.ToDisplayString(), options, token, out var ownBanks);
                if (!result.Success) { findings.AddRange(result.Findings); continue; }
                foreach (var bank in ownBanks)
                {
                    if (!definitions.Add(bank.DefinitionTypeKey))
                    { findings.Add(new FrontendFinding("UnsupportedRegisterProfile", "SharedBankSpecialization: initial M17 source admission requires one actual closed instance per original bank definition.", bank.Source, ruleId: "M01-BND-HOST")); continue; }
                    if (banks.Count >= 4) { findings.Add(new FrontendFinding("ResourceLimit", "M17 admits at most four bank definitions.", bank.Source, ruleId: "M01-BND-HOST")); continue; }
                    options.ProductionBudget.Reserve(bank.Source); banks.Add(bank);
                }
                if (findings.Count != 0) continue;
                var draft = NativeProfileBuilder.ProjectionDraft(compilation, result.Design, ownBanks, options, token);
                foreach (var bank in ownBanks)
                {
                    token.ThrowIfCancellationRequested();
                    bank.CanonicalProjectionJson = NativeContractProjection.Create(draft, IrIdentity.Element(NativeRegisterBank.ElementKind, bank.InstancePath, bank.DeclarationKey), token);
                    bank.ContractSha256 = IrIdentity.Hash(bank.CanonicalProjectionJson);
                    options.ProductionBudget.Text(bank.Source, bank.CanonicalProjectionJson, bank.ContractSha256);
                    foreach (var generated in NativeRegisterSourceWriter.Generate(bank, token))
                    {
                        options.ProductionBudget.Reserve(bank.Source, generated.SpanMap.Count + 1); options.ProductionBudget.Text(bank.Source, generated.Text);
                        if (generated.Text.Length > 1048576 || new UTF8Encoding(false, true).GetByteCount(generated.Text) > 1048576)
                        { findings.Add(new FrontendFinding("ResourceLimit", "Generated M17 file exceeds1MiB.", bank.Source, ruleId: "M01-BND-HOST")); continue; }
                        if (compilation.SyntaxTrees.Any(t => ExpressionBinding.Path(t.FilePath, options.SourceRoot) == generated.RelativePath) || sources.Any(s => s.RelativePath == generated.RelativePath))
                        { findings.Add(new FrontendFinding("InvalidRegisterDeclaration", "Generated M17 logical source path collides with an existing source.", bank.Source, ruleId: "M01-BND-HOST")); continue; }
                        sources.Add(generated);
                    }
                }
            }
            if (findings.Count != 0) return Finish(compilation);
            if (sources.Count > 32 || sources.Sum(s => (long)Encoding.UTF8.GetByteCount(s.Text)) > 4194304)
            { findings.Add(new FrontendFinding("ResourceLimit", "Generated M17 artifacts exceed their aggregate count/byte cap.", banks.FirstOrDefault()?.Source, ruleId: "M01-BND-HOST")); return Finish(compilation); }
            if (files + sources.Count(s => s.Role != "Documentation") > 64 || chars + sources.Where(s => s.Role != "Documentation").Sum(s => (long)s.Text.Length) > 16777216)
            { findings.Add(new FrontendFinding("ResourceLimit", "M17 original and generated hardware sources exceed the composed envelope.", banks.FirstOrDefault()?.Source, ruleId: "M01-BND-HOST")); return Finish(compilation); }
            var parse = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions ?? CSharpParseOptions.Default;
            var trees = sources.Where(s => s.Role != "Documentation").Select(s => CSharpSyntaxTree.ParseText(s.Text, parse, s.RelativePath, Encoding.UTF8, token)).ToArray();
            return Finish(compilation.AddSyntaxTrees(trees));
        }
    }
}
