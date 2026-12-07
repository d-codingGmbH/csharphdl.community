using System;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CSharpHDL.Compiler
{
    internal static class ResolvedLogicProfileGate
    {
        internal static FrontendFinding Find(CSharpCompilation compilation, ApiSymbols api, ElaborationOptions options, CancellationToken token)
        {
            if (options.IsM31) return null;
            int candidates = 0;
            foreach (var tree in compilation.SyntaxTrees)
            {
                var semantic = compilation.GetSemanticModel(tree);
                foreach (var syntax in tree.GetRoot(token).DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    token.ThrowIfCancellationRequested();
                    if (!new[] { "Logic2", "BinaryBits", "StdLogic9", "StdLogicVector", "Resolved", "Driver", "DriverFor", "DriverForAttribute", "Release", "Boundary", "BoundaryMode", "BinaryToLogic4", "BinaryToStdLogic9", "Logic4ToBinary", "Logic4ToStdLogic9", "StdLogic9ToBinary", "StdLogic9ToLogic4" }.Contains(syntax.Identifier.ValueText, StringComparer.Ordinal)) continue;
                    if (++candidates > 1000000) return new FrontendFinding("ResourceLimit", "Resolution profile-use scan exceeds its finite candidate budget.", null);
                    var symbol = semantic.GetSymbolInfo(syntax, token).Symbol;
                    var type = symbol as ITypeSymbol ?? symbol?.ContainingType;
                    bool selected = api.IsM31Type(type) || api.IsM31BoundaryType(type) || symbol is IMethodSymbol boundaryMethod && api.IsM31Boundary(boundaryMethod) || symbol is IMethodSymbol method &&
                        (method.Name == "Release" || method.Name == "BinaryBits" || method.Name == "StdLogicVector") && api.IsType(method.ContainingType, "Hw");
                    if (!selected) continue;
                    var text = tree.GetText(token);
                    if (text.Length > 16777216) return new FrontendFinding("ResourceLimit", "Resolution profile-use source exceeds its finite cap.", null);
                    return new FrontendFinding("UnsupportedResolutionProfile", "The genuine resolution/value declaration API requires exact m31-v1 selection.",
                        new IrSource(ExpressionBinding.Path(tree.FilePath, options.SourceRoot), IrIdentity.Hash(text.ToString()), syntax.SpanStart, syntax.Span.Length, symbol.ToDisplayString()));
                }
            }
            return null;
        }
    }
}
