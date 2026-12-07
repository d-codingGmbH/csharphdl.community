using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CSharpHDL.Compiler
{
    internal static class MemoryProfileGate
    {
        // No symbol is inferred from spelling: names only avoid binding unrelated host syntax.
        // The first actual forbidden use is enough; no per-root/duplicate finding lists accumulate.
        internal static FrontendFinding Find(CSharpCompilation compilation, ApiSymbols api, ElaborationOptions options, CancellationToken token)
        {
            if (options.UsesMemoryCore) return null;
            var names = new HashSet<string>(ApiSymbols.MemoryTypes.Select(n => n.Split('`')[0]), StringComparer.Ordinal);
            foreach (var name in ApiSymbols.MemoryTypes.Where(n => n.EndsWith("Attribute", StringComparison.Ordinal))) names.Add(name.Substring(0, name.Length - 9));
            names.Add("MemoryCapacity"); names.Add("MemoryLastAddress");
            int candidates = 0;
            foreach (var tree in compilation.SyntaxTrees)
            {
                var semantic = compilation.GetSemanticModel(tree);
                foreach (var syntax in tree.GetRoot(token).DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    token.ThrowIfCancellationRequested();
                    if (!names.Contains(syntax.Identifier.ValueText)) continue;
                    var symbol = semantic.GetSymbolInfo(syntax, token).Symbol;
                    var type = symbol as ITypeSymbol ?? symbol?.ContainingType;
                    var method = symbol as IMethodSymbol;
                    bool forbidden = api.IsM16Type(type) || method != null && SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, api.Assembly) &&
                        api.IsType(method.ContainingType, "Hw") && (method.Name == "MemoryCapacity" || method.Name == "MemoryLastAddress");
                    if (!forbidden && ++candidates <= 100000) continue;
                    var path = tree.FilePath;
                    try { path = SourcePaths.Relative(path, options.SourceRoot); }
                    catch (ArgumentException) { path = "outside-source-root"; }
                    var text = tree.GetText(token);
                    if (text.Length > 16777216) return new FrontendFinding("ResourceLimit", "Profile-use source exceeds the finite source envelope.", null, ruleId: "M01-BND-HOST");
                    var source = new IrSource(path, IrIdentity.Hash(text.ToString()), syntax.SpanStart, syntax.Span.Length,
                        symbol?.ToDisplayString() ?? "M16/profile-use");
                    return new FrontendFinding(forbidden ? "UnsupportedProfile" : "ResourceLimit", forbidden ?
                        "This genuine memory API use requires the explicitly selected M16 profile." : "Profile-use candidate work exceeds its finite cap.", source, ruleId: "M01-BND-HOST");
                }
            }
            return null;
        }
    }
}
