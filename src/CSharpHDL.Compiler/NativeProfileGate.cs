using System;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CSharpHDL.Compiler
{
    internal static class NativeProfileGate
    {
        internal static FrontendFinding Find(CSharpCompilation compilation, ApiSymbols api, ElaborationOptions options, CancellationToken token)
        {
            int candidates = 0;
            foreach (var tree in compilation.SyntaxTrees)
            {
                var semantic = compilation.GetSemanticModel(tree);
                foreach (var syntax in tree.GetRoot(token).DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    token.ThrowIfCancellationRequested();
                    if (syntax.Identifier.ValueText != "RegisterBank" && syntax.Identifier.ValueText != "RegisterBankAttribute" && syntax.Identifier.ValueText != "RegisterWord" && syntax.Identifier.ValueText != "RegisterWordAttribute" && syntax.Identifier.ValueText != "RegisterAccess") continue;
                    if (++candidates > 1000000) return new FrontendFinding("ResourceLimit", "Register profile-use scan exceeds its finite candidate budget.", null, ruleId: "M01-BND-HOST");
                    var symbol = semantic.GetSymbolInfo(syntax, token).Symbol; var type = symbol as ITypeSymbol ?? symbol?.ContainingType;
                    if (!api.IsM17Type(type)) continue;
                    if (options.IsM17) continue;
                    string path = ExpressionBinding.Path(tree.FilePath, options.SourceRoot);
                    var text = tree.GetText(token);
                    if (text.Length > 16777216) return new FrontendFinding("ResourceLimit", "Register profile-use source exceeds its finite cap.", null, ruleId: "M01-BND-HOST");
                    return new FrontendFinding("UnsupportedRegisterProfile", "This genuine register declaration API requires m17-v1.",
                        new IrSource(path, IrIdentity.Hash(text.ToString()), syntax.SpanStart, syntax.Span.Length, symbol.ToDisplayString()), ruleId: "M01-BND-HOST");
                }
            }
            return null;
        }
    }
}
