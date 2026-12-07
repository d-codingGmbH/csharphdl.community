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
    public static partial class SymbolElaborator
    {
        private sealed partial class Session
        {
            // Only genuine hardware process bodies participate. This collects
            // Roslyn's constant data and descriptions; it never lowers a body.
            private void ScanRegisterProcessConstants(Scope scope, IMethodSymbol method)
            {
                var clocked = api.Attribute(method, "ClockedAttribute");
                var combinational = api.Attribute(method, "CombinationalAttribute");
                if (clocked == null && combinational == null) return;
                token.ThrowIfCancellationRequested(); activeScope = scope;
                var syntax = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) as MethodDeclarationSyntax;
                var body = (SyntaxNode)syntax?.Body ?? syntax?.ExpressionBody?.Expression;
                if (body == null) return;
                string key = ApiSymbols.DeclarationKey(method); var semantic = compilation.GetSemanticModel(body.SyntaxTree);
                TrackAttribute(clocked, key); TrackAttribute(combinational, key);
                TrackConstants(semantic.GetOperation(body, token));
                foreach (var declaration in body.DescendantNodesAndSelf().OfType<VariableDeclaratorSyntax>())
                {
                    token.ThrowIfCancellationRequested();
                    var local = semantic.GetDeclaredSymbol(declaration, token) as ILocalSymbol;
                    if (local?.IsConst == true && local.Type.TypeKind == TypeKind.Enum && api.Attribute(local.Type, "BitWidthAttribute") != null)
                        values.Resolve(api.TypeSymbol("EnumBits`1").Construct(local.Type), scope.Parameters, declaration, true);
                }
                var clockName = clocked?.ConstructorArguments.FirstOrDefault().Value as string;
                var clock = clockName == null ? null : scope.Fields.FirstOrDefault(p => p.Key.Name == clockName).Value?.Id;
                Reserve(Source(syntax, key));
                processes.Add(new ElaboratedProcess(scope.Path, key, Source(syntax, key), Source(body, key),
                    clocked == null ? IrProcessKind.Combinational : IrProcessKind.Clocked, clock, new ElaboratedLocal[0], new IntrinsicUse[0]));
            }
        }
    }
    internal static class NativeProcessConstants
    {
        internal static IReadOnlyList<StructuredBinding> Read(CSharpCompilation compilation, ElaboratedDesign design,
            ElaborationOptions options, CancellationToken token)
        {
            var result = new List<StructuredBinding>();
            foreach (var process in design.Processes)
            {
                token.ThrowIfCancellationRequested();
                var tree = compilation.SyntaxTrees.Single(t => ExpressionBinding.Path(t.FilePath, options.SourceRoot) == process.Body.Path);
                var body = tree.GetRoot(token).FindNode(new Microsoft.CodeAnalysis.Text.TextSpan(process.Body.Start, process.Body.Length), getInnermostNodeForTie: true);
                var values = new ExpressionBinding(compilation, design, process, options, token);
                values.RecordConstantReferences(compilation.GetSemanticModel(tree).GetOperation(body, token));
                if (values.Findings.Count != 0) throw new InvalidIrException(values.Findings.Select(f => new IrFinding(f.Code, f.Message, process.Id, f.Source)));
                foreach (var binding in values.LocalConstants) { options.ProductionBudget.Reserve(binding.Source); result.Add(binding); }
            }
            return result.AsReadOnly();
        }
    }
}
