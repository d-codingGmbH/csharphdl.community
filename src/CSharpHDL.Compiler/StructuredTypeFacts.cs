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
    // Only compiler-bound facts cross into the neutral catalogs. No Roslyn object escapes this helper.
    internal static class StructuredTypeFacts
    {
        internal static ElaboratedValueShape ResolveValue(ITypeSymbol type, string instance, ElaboratedDesign design,
            ApiSymbols api, CSharpCompilation compilation, ElaborationOptions options, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string key = ClosedTypeKey(type, instance, design.Widths, design.MemoryMetadata?.DepthBindings);
            var shape = design.ValueTypes.FirstOrDefault(s => s.DeclarationKey == key);
            if (shape != null) return shape;
            IrType physical = type.SpecialType == SpecialType.System_Boolean ? IrType.Boolean : api.IsType(type, "Logic4") ? IrType.Logic : options.IsM31 && api.IsType(type, "Logic2") ? new IrType(1, false, IrDomain.Binary2) : options.IsM31 && api.IsType(type, "StdLogic9") ? new IrType(1, false, IrDomain.StdLogic9) : null;
            if (physical == null) return null;
            var definition = new StructuredTypeDefinition(StructuredIdentity.Type(key), StructuredTypeKind.Scalar, key, physical,
                trustedApiIdentity: MetadataIdentity(type));
            return new ElaboratedValueShape(definition, new[] { new ElaboratedValueLeaf("", definition.Id, physical, physical.Width - 1, 0) });
        }
        internal static string ClosedTypeKey(ITypeSymbol type, string instance, IEnumerable<ElaboratedWidth> widths, IEnumerable<MemoryDepthBinding> depths = null)
        {
            return string.Concat(type.ToDisplayParts(SymbolDisplayFormat.FullyQualifiedFormat).Select(part => {
                var parameter = part.Symbol as ITypeParameterSymbol;
                var binding = parameter == null ? null : widths.FirstOrDefault(w => w.Instance == instance && w.ParameterKey == ApiSymbols.DeclarationKey(parameter));
                var depth = parameter == null ? null : depths?.FirstOrDefault(d => d.Instance == instance && d.Key == ApiSymbols.DeclarationKey(parameter));
                return binding != null ? binding.ArgumentDeclaration : depth != null ? depth.ArgumentDeclaration : part.ToString();
            }));
        }
        internal static StructuredDeclaredTypeBinding ForShape(string elementId, ElaboratedValueShape shape)
            => new StructuredDeclaredTypeBinding(elementId, shape.DeclarationKey, shape.PackedType, shape.Definition.Source,
                shape.Definition.TrustedApiIdentity, shape.Definition.ClosedTypeArguments);

        internal static StructuredDeclaredTypeBinding ForElement(string elementId, ITypeSymbol type, IrType physicalType,
            string instance, IEnumerable<ElaboratedWidth> widths, ApiSymbols api, CSharpCompilation compilation,
            ElaborationOptions options, CancellationToken token, IEnumerable<MemoryDepthBinding> depths = null)
        {
            token.ThrowIfCancellationRequested();
            var named = type as INamedTypeSymbol;
            if (named != null && api.IsType(named, "EnumBits`1"))
            {
                var argument = named.TypeArguments[0];
                return new StructuredDeclaredTypeBinding(elementId, ApiSymbols.TypeKey(type), physicalType,
                    DeclarationSource(argument, compilation, options, token), closedTypeArguments: new[] { ApiSymbols.TypeKey(argument) });
            }
            if (named != null && (api.IsType(named, "Bits`1") || api.IsType(named, "SignedBits`1") || options.IsM31 && (api.IsType(named, "BinaryBits`1") || api.IsType(named, "StdLogicVector`1"))))
            {
                var argument = named.TypeArguments[0];
                var parameter = argument as ITypeParameterSymbol;
                var binding = parameter == null ? null : widths.Single(w => w.Instance == instance && w.ParameterKey == ApiSymbols.DeclarationKey(parameter));
                string argumentKey = binding == null ? ClosedTypeKey(argument, instance, widths, depths) : binding.ArgumentDeclaration;
                IrSource source = binding == null ? WidthSource(argument, api, compilation, options, token) : binding.ArgumentSource;
                string identity = binding == null ? argument.ContainingAssembly.Identity.Name + "/" + argumentKey : binding.TrustedApiIdentity;
                string key = "global::CSharpHDL." + named.Name + "<" + argumentKey + ">";
                return new StructuredDeclaredTypeBinding(elementId, key, physicalType, source,
                    source == null ? identity : null, new[] { argumentKey });
            }
            return new StructuredDeclaredTypeBinding(elementId, ApiSymbols.TypeKey(type), physicalType,
                trustedApiIdentity: MetadataIdentity(type));
        }

        internal static IrSource WidthSource(ITypeSymbol type, ApiSymbols api, CSharpCompilation compilation,
            ElaborationOptions options, CancellationToken token)
        {
            var attribute = api.Attribute(type, "BitWidthAttribute");
            var syntax = attribute == null || attribute.ApplicationSyntaxReference == null ? null : attribute.ApplicationSyntaxReference.GetSyntax(token);
            if (syntax == null || !compilation.ContainsSyntaxTree(syntax.SyntaxTree))
                syntax = type.DeclaringSyntaxReferences.Where(r => compilation.ContainsSyntaxTree(r.SyntaxTree))
                    .Select(r => r.GetSyntax(token)).OrderBy(n => n.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(n => n.SpanStart).FirstOrDefault();
            if (syntax == null) return null;
            string path;
            try { path = SourcePaths.Relative(syntax.SyntaxTree.FilePath, options.SourceRoot); }
            catch (ArgumentException) { return null; } // Discovery retains the located InvalidSourcePath finding.
            return new IrSource(path,
                SourceHash(syntax.SyntaxTree, options, token), syntax.SpanStart, syntax.Span.Length,
                ApiSymbols.DeclarationKey(type));
        }

        internal static string MetadataIdentity(ITypeSymbol type)
            => type.ContainingAssembly.Identity.Name + "/" + ApiSymbols.TypeKey(type);

        internal static IrSource DeclarationSource(ITypeSymbol type, CSharpCompilation compilation, ElaborationOptions options, CancellationToken token)
        {
            var syntax = type.DeclaringSyntaxReferences.Where(r => compilation.ContainsSyntaxTree(r.SyntaxTree)).Select(r => r.GetSyntax(token))
                .OrderBy(n => n.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(n => n.SpanStart).FirstOrDefault();
            if (syntax == null) return null;
            return new IrSource(SourcePaths.Relative(syntax.SyntaxTree.FilePath, options.SourceRoot),
                SourceHash(syntax.SyntaxTree, options, token), syntax.SpanStart, syntax.Span.Length, ApiSymbols.DeclarationKey(type));
        }

        private static string SourceHash(SyntaxTree tree, ElaborationOptions options, CancellationToken token)
            => options.IsM17 ? options.ProductionBudget.NativeSources.Read(tree, options.SourceRoot, token).Hash :
                IrIdentity.Hash(tree.GetText(token).ToString());

        internal static SyntaxNode WidthArgumentSite(INamedTypeSymbol constructed, SyntaxNode site, int ordinal,
            CSharpCompilation compilation, CancellationToken token)
        {
            var variable = site as VariableDeclaratorSyntax;
            var declaration = variable == null ? null : variable.Parent as VariableDeclarationSyntax;
            var syntax = declaration == null ? site : declaration.Type;
            if (syntax == null) return null;
            var semantic = compilation.GetSemanticModel(syntax.SyntaxTree);
            foreach (var generic in syntax.DescendantNodesAndSelf().OfType<GenericNameSyntax>())
            {
                token.ThrowIfCancellationRequested();
                var bound = semantic.GetTypeInfo(generic, token).Type as INamedTypeSymbol;
                if (bound != null && SymbolEqualityComparer.Default.Equals(bound.OriginalDefinition, constructed.OriginalDefinition) &&
                    ordinal < generic.TypeArgumentList.Arguments.Count)
                    return generic.TypeArgumentList.Arguments[ordinal];
            }
            // A source alias is itself the real binding site when it hides the type argument syntax.
            return syntax;
        }
    }
}
