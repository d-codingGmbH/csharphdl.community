using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpHDL.Compiler
{
    // This session binds declarations only. Its public results contain no symbols or executable callbacks.
    internal sealed class StructuredValueDiscovery
    {
        private readonly CSharpCompilation compilation;
        private readonly ApiSymbols api;
        private readonly ElaborationOptions options;
        private readonly CancellationToken token;
        private readonly Func<SyntaxNode, string, IrSource> source;
        private readonly Action<AttributeData, string> trackAttribute;
        private readonly Action<IOperation> trackConstants;
        private readonly Action<FrontendFinding> finding;
        private readonly Func<ITypeSymbol, SyntaxNode, bool, int?> computedWidth;
        private readonly Dictionary<string, ElaboratedValueShape> shapes = new Dictionary<string, ElaboratedValueShape>(StringComparer.Ordinal);
        private readonly Dictionary<string, ElaboratedValueShape> shapesById = new Dictionary<string, ElaboratedValueShape>(StringComparer.Ordinal);
        private readonly Dictionary<ITypeSymbol, ElaboratedValueShape> closedScalars =
            new Dictionary<ITypeSymbol, ElaboratedValueShape>(SymbolEqualityComparer.Default);
        private readonly HashSet<string> active = new HashSet<string>(StringComparer.Ordinal);
        internal StructuredValueDiscovery(CSharpCompilation compilation, ApiSymbols api, ElaborationOptions options, CancellationToken token,
            Func<SyntaxNode, string, IrSource> source, Action<AttributeData, string> trackAttribute,
            Action<IOperation> trackConstants, Action<FrontendFinding> finding, Func<ITypeSymbol, SyntaxNode, bool, int?> computedWidth = null)
        { this.compilation = compilation; this.api = api; this.options = options; this.token = token; this.source = source; this.trackAttribute = trackAttribute; this.trackConstants = trackConstants; this.finding = finding; this.computedWidth = computedWidth; }
        internal IEnumerable<ElaboratedValueShape> Shapes => shapes.Values;
        internal ElaboratedValueShape FindById(string id) => shapesById[id];
        internal bool IsResolving => active.Count != 0;
        internal ElaboratedValueShape Resolve(ITypeSymbol type, IReadOnlyDictionary<ITypeParameterSymbol, ITypeSymbol> parameters,
            SyntaxNode site, bool report, bool predicate = false)
        {
            token.ThrowIfCancellationRequested();
            var useSource = source(site, "M15/type-use");
            if (options.IsM17 && type != null && closedScalars.TryGetValue(type, out var cached))
            {
                options.ProductionBudget.Reserve(useSource);
                return cached;
            }
            GuardType(type, useSource);
            type = Close(type, parameters, useSource, 0);
            GuardType(type, useSource);
            string key = ApiSymbols.TypeKey(type);
            if (type.SpecialType == SpecialType.System_Boolean && !predicate)
                return Fail("UnsupportedType", "CLR bool is a process predicate, not a stored bundle member.", site, key, report);
            ElaboratedValueShape result;
            if (shapes.TryGetValue(key, out result)) return result;
            if (active.Count >= 128) return Fail("ResourceLimit", "M15 value type nesting exceeds its finite depth cap.", site, key, report);
            if (!active.Add(key)) return Fail("UnsupportedType", "Recursive bundle value declarations are not admitted.", site, key, report);
            try
            {
                if (options.IsM31 && (api.IsType(type, "Logic2") || api.IsType(type, "StdLogic9")))
                    return Scalar(type, new IrType(1, false, api.IsType(type, "Logic2") ? IrDomain.Binary2 : IrDomain.StdLogic9), null, StructuredTypeFacts.MetadataIdentity(type), null);
                if (api.IsType(type, "Logic4")) return Scalar(type, IrType.Logic, null, StructuredTypeFacts.MetadataIdentity(type), null);
                if (type.SpecialType == SpecialType.System_Boolean)
                    return predicate ? Scalar(type, IrType.Boolean, null, StructuredTypeFacts.MetadataIdentity(type), null) : Fail("UnsupportedType", "CLR bool is a process predicate, not a stored bundle member.", site, key, report);
                var named = type as INamedTypeSymbol;
                if (named == null || ContainsOpen(named, useSource, 0)) return Fail("UnsupportedType", "Hardware values require closed admitted types.", site, key, report);
                if (options.IsM31 && (api.IsType(named, "BinaryBits`1") || api.IsType(named, "StdLogicVector`1")))
                {
                    var width = Width(named.TypeArguments[0], site, report);
                    if (!width.HasValue) return null;
                    if (width.Value > 8) return Fail("ResolutionWidth", "M31 new value domains require unsigned widths1..8.", site, key, report);
                    var origin = StructuredTypeFacts.WidthSource(named.TypeArguments[0], api, compilation, options, token);
                    return Scalar(named, new IrType(width.Value, false, api.IsType(named, "BinaryBits`1") ? IrDomain.Binary2 : IrDomain.StdLogic9), origin,
                        origin == null ? StructuredTypeFacts.MetadataIdentity(named.TypeArguments[0]) : null, new[] { ApiSymbols.TypeKey(named.TypeArguments[0]) });
                }
                if (api.IsType(named, "Bits`1") || api.IsType(named, "SignedBits`1"))
                {
                    var width = Width(named.TypeArguments[0], site, report);
                    if (!width.HasValue) return null;
                    var origin = StructuredTypeFacts.WidthSource(named.TypeArguments[0], api, compilation, options, token);
                    return Scalar(named, new IrType(width.Value, api.IsType(named, "SignedBits`1")), origin,
                        origin == null ? StructuredTypeFacts.MetadataIdentity(named.TypeArguments[0]) : null,
                        new[] { ApiSymbols.TypeKey(named.TypeArguments[0]) });
                }
                if (api.IsType(named, "EnumBits`1")) return EnumValue(named, site, report);
                if (api.Attribute(named, "BundleAttribute") != null) return Bundle(named, site, report, parameters);
                return Fail("UnsupportedType", "Only trusted scalar, EnumBits and marked Bundle values are admitted.", site, key, report);
            }
            finally { active.Remove(key); }
        }

        private ElaboratedValueShape Scalar(ITypeSymbol type, IrType physical, IrSource origin, string trusted, IEnumerable<string> arguments)
        {
            var key = ApiSymbols.TypeKey(type); var args = (arguments ?? Enumerable.Empty<string>()).ToArray();
            var id = StructuredIdentity.Type(key, args);
            var definition = new StructuredTypeDefinition(id, StructuredTypeKind.Scalar, key, physical, origin, trusted, args);
            var result = Add(new ElaboratedValueShape(definition, new[] { new ElaboratedValueLeaf("", id, physical, physical.Width - 1, 0) }));
            // These are already verified, closed Roslyn symbols for this compilation.
            // Predicates still require a use-specific admission check.
            if (options.IsM17 && type.SpecialType != SpecialType.System_Boolean) closedScalars.Add(type, result);
            return result;
        }
        private int? Width(ITypeSymbol type, SyntaxNode site, bool report)
        {
            if (options.UsesMemoryCore && (api.IsType(type, "DepthAddress`1") || api.IsType(type, "DepthCount`1"))) return computedWidth(type, site, report);
            var marker = type as INamedTypeSymbol; var attribute = marker == null ? null : api.Attribute(marker, "BitWidthAttribute");
            if (marker == null || marker.TypeKind != TypeKind.Struct || marker.IsGenericType || !marker.AllInterfaces.Any(api.IsWidthInterface) ||
                attribute == null || attribute.ConstructorArguments.Length != 1 || !(attribute.ConstructorArguments[0].Value is int bits) || bits <= 0 || marker.GetMembers().Any(m => !m.IsImplicitlyDeclared))
            { Fail("InvalidWidth", "Width requires an empty nongeneric struct marker with genuine positive constant BitWidth metadata.", site, ApiSymbols.TypeKey(type), report); return null; }
            if (bits > 1048576) { Fail("ResourceLimit", "M15 bit width exceeds its finite cap.", site, ApiSymbols.TypeKey(type), report); return null; }
            foreach (var declaration in marker.DeclaringSyntaxReferences.Where(r => compilation.ContainsSyntaxTree(r.SyntaxTree))) source(declaration.GetSyntax(token), ApiSymbols.DeclarationKey(marker));
            trackAttribute(attribute, ApiSymbols.DeclarationKey(marker));
            return bits;
        }
        private ElaboratedValueShape EnumValue(INamedTypeSymbol wrapper, SyntaxNode site, bool report)
        {
            var type = wrapper.TypeArguments[0] as INamedTypeSymbol; var key = ApiSymbols.TypeKey(wrapper);
            var declarations = type == null ? new SyntaxReference[0] : type.DeclaringSyntaxReferences.ToArray();
            if (type == null || type.TypeKind != TypeKind.Enum || type.IsGenericType || declarations.Length == 0 ||
                declarations.Any(r => !compilation.ContainsSyntaxTree(r.SyntaxTree) || !(r.GetSyntax(token) is EnumDeclarationSyntax)))
                return Fail("UnsupportedType", "EnumBits requires a source-declared nongeneric enum.", site, key, report);
            var flags = compilation.GetTypeByMetadataName("System.FlagsAttribute");
            if (type.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, flags)))
                return Fail("UnsupportedType", "Flags semantics are outside the admitted enum profile.", site, key, report);
            var attribute = api.Attribute(type, "BitWidthAttribute");
            if (attribute == null || attribute.ConstructorArguments.Length != 1 || !(attribute.ConstructorArguments[0].Value is int width) || width <= 0)
                return Fail("InvalidWidth", "Hardware enums require genuine positive constant BitWidth metadata.", site, key, report);
            if (width > 1048576) return Fail("ResourceLimit", "Enum packed width exceeds the native cap.", site, key, report);
            trackAttribute(attribute, ApiSymbols.DeclarationKey(type));
            var originNode = declarations.Select(r => r.GetSyntax(token)).OrderBy(n => n.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(n => n.SpanStart).First();
            var origin = source(originNode, ApiSymbols.DeclarationKey(type));
            var members = new List<StructuredEnumMember>(); var encodings = new HashSet<string>(StringComparer.Ordinal);
            var all = type.GetMembers(); options.ProductionBudget.Reserve(origin, all.Length);
            var declared = all.OfType<IFieldSymbol>().Where(f => !f.IsImplicitlyDeclared && f.HasConstantValue).OrderBy(f => f.Name, StringComparer.Ordinal);
            foreach (var field in declared)
            {
                token.ThrowIfCancellationRequested();
                var syntax = field.DeclaringSyntaxReferences.Select(r => r.GetSyntax(token)).OfType<EnumMemberDeclarationSyntax>().SingleOrDefault();
                if (syntax?.EqualsValue == null) return Fail("UnsupportedType", "Each hardware enum member requires an explicit compiler-constant encoding.", syntax ?? site, key, report);
                var number = BigInteger.Parse(Convert.ToString(field.ConstantValue, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                string encoding = number.ToString(CultureInfo.InvariantCulture);
                if (number < 0 || number >= (BigInteger.One << Math.Min(width, 64)) || !encodings.Add(encoding))
                    return Fail("InvalidLiteral", "Enum encodings must be nonnegative, unique and fit the packed width.", syntax, key, report);
                var memberSource = source(syntax, ApiSymbols.DeclarationKey(field));
                options.ProductionBudget.Reserve(memberSource); options.ProductionBudget.Text(memberSource, encoding, field.Name);
                members.Add(new StructuredEnumMember(ApiSymbols.DeclarationKey(field), field.Name, encoding, memberSource));
                trackConstants(compilation.GetSemanticModel(syntax.SyntaxTree).GetOperation(syntax.EqualsValue.Value, token));
            }
            var arguments = new[] { ApiSymbols.TypeKey(type) }; var id = StructuredIdentity.Type(key, arguments); var physical = new IrType(width);
            var underlying = type.EnumUnderlyingType.ContainingNamespace.ToDisplayString() + "." + type.EnumUnderlyingType.MetadataName;
            return Add(new ElaboratedValueShape(new StructuredTypeDefinition(id, StructuredTypeKind.Enum, key, physical, origin,
                closedTypeArguments: arguments, enumUnderlyingType: underlying, enumMembers: members),
                new[] { new ElaboratedValueLeaf("", id, physical, width - 1, 0) }));
        }
        private ElaboratedValueShape Bundle(INamedTypeSymbol type, SyntaxNode site, bool report, IReadOnlyDictionary<ITypeParameterSymbol, ITypeSymbol> parameters)
        {
            var key = ApiSymbols.TypeKey(type); var declarations = type.DeclaringSyntaxReferences;
            if (type.TypeKind != TypeKind.Struct || type.IsRefLikeType || declarations.Length == 0 ||
                declarations.Any(r => !compilation.ContainsSyntaxTree(r.SyntaxTree) || !(r.GetSyntax(token) is StructDeclarationSyntax)) ||
                type.Interfaces.Length != 1 || !api.IsType(type.Interfaces[0], "IHardwareValue"))
                return Fail("UnsupportedType", "Bundles require plain source structs implementing the genuine hardware-value marker.", site, key, report);
            var layout = compilation.GetTypeByMetadataName("System.Runtime.InteropServices.StructLayoutAttribute");
            if (type.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, layout)))
                return Fail("UnsupportedType", "Explicit CLR layout is not a hardware bundle layout.", site, key, report);
            var args = new List<string>();
            var genericChain = new Stack<INamedTypeSymbol>();
            for (var generic = type; generic != null; generic = generic.ContainingType) genericChain.Push(generic);
            foreach (var generic in genericChain)
            {
                if (generic.TypeParameters.Any(p => !p.HasValueTypeConstraint || !p.ConstraintTypes.Any(api.IsWidthInterface)))
                    return Fail("UnsupportedType", "Bundle generic parameters are restricted to closed struct/IWidth markers.", site, key, report);
                foreach (var argument in generic.TypeArguments)
                { if (!Width(argument, site, report).HasValue) return null; args.Add(ApiSymbols.TypeKey(argument)); }
            }
            var declaration = declarations.Select(r => r.GetSyntax(token)).OrderBy(n => n.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(n => n.SpanStart).First();
            var origin = source(declaration, ApiSymbols.DeclarationKey(type));
            foreach (var part in declarations) source(part.GetSyntax(token), ApiSymbols.DeclarationKey(type));
            var all = type.GetMembers(); options.ProductionBudget.Reserve(origin, all.Length);
            if (all.Any(m => !m.IsImplicitlyDeclared && !(m is IFieldSymbol)))
                return Fail("DynamicElaboration", "Bundle constructors, properties, indexers and methods are not elaboration evaluators.", declaration, key, report);
            var fields = all.OfType<IFieldSymbol>().Where(f => !f.IsImplicitlyDeclared).OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
            if (fields.Length == 0) return Fail("InvalidWidth", "Bundles cannot be empty hardware values.", declaration, key, report);
            var entries = new List<Tuple<IFieldSymbol, ElaboratedValueShape, IrSource>>(); long total = 0;
            foreach (var field in fields)
            {
                token.ThrowIfCancellationRequested();
                var syntax = field.DeclaringSyntaxReferences.First().GetSyntax(token);
                if (field.IsStatic || field.DeclaredAccessibility != Accessibility.Public || field.IsFixedSizeBuffer ||
                    syntax is VariableDeclaratorSyntax variable && variable.Initializer != null)
                    return Fail("DynamicElaboration", "Bundle fields are public uninitialized admitted values without CLR state or initializers.", syntax, key, report);
                var shape = Resolve(field.Type, parameters, syntax, report);
                if (shape == null) return null;
                if (options.IsM31 && shape.Leaves.Any(l => l.Type.Domain == IrDomain.Binary2 || l.Type.Domain == IrDomain.StdLogic9))
                    return Fail("ResolutionStructure", "New-domain values retain their scalar/vector nominal family; mixed-domain bundle packing is not selected.", syntax, key, report);
                total += shape.PackedType.Width;
                if (total > 1048576) return Fail("ResourceLimit", "Packed bundle width exceeds the native cap.", syntax, key, report);
                var memberSource = source(syntax, ApiSymbols.DeclarationKey(field)); options.ProductionBudget.Reserve(memberSource);
                entries.Add(Tuple.Create(field, shape, memberSource));
            }
            var members = new List<StructuredBundleMember>(); var leaves = new List<ElaboratedValueLeaf>(); int next = (int)total;
            foreach (var entry in entries)
            {
                next -= entry.Item2.PackedType.Width;
                options.ProductionBudget.Reserve(entry.Item3);
                members.Add(new StructuredBundleMember(ApiSymbols.DeclarationKey(entry.Item1), entry.Item1.Name, entry.Item2.TypeId,
                    next + entry.Item2.PackedType.Width - 1, next, entry.Item3));
                foreach (var leaf in entry.Item2.Leaves)
                {
                    options.ProductionBudget.Reserve(entry.Item3);
                    leaves.Add(new ElaboratedValueLeaf(entry.Item1.Name + (leaf.MemberPath.Length == 0 ? "" : "." + leaf.MemberPath),
                        leaf.TypeId, leaf.Type, next + leaf.High, next + leaf.Low, leaf.Source ?? entry.Item3));
                }
            }
            return Add(new ElaboratedValueShape(new StructuredTypeDefinition(StructuredIdentity.Type(key, args), StructuredTypeKind.Bundle, key,
                new IrType((int)total), origin, closedTypeArguments: args, bundleMembers: members), leaves));
        }
        private ElaboratedValueShape Add(ElaboratedValueShape shape)
        {
            options.ProductionBudget.Reserve(shape.Definition.Source);
            options.ProductionBudget.Text(shape.Definition.Source, shape.DeclarationKey, shape.Definition.TrustedApiIdentity);
            shapes.Add(shape.DeclarationKey, shape);
            shapesById.Add(shape.TypeId, shape);
            return shape;
        }
        private ElaboratedValueShape Fail(string code, string message, SyntaxNode site, string key, bool report)
        { if (report) finding(new FrontendFinding(code, message, source(site, key))); return null; }
        private void TypeStep(IrSource useSource, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 128) throw new StructuredProductionLimitException(new FrontendFinding("ResourceLimit",
                "M15 closed type traversal exceeds its finite depth cap.", useSource, ruleId: "M01-BND-HOST"));
            options.ProductionBudget.Reserve(useSource);
        }
        internal void GuardType(ITypeSymbol type, IrSource useSource, int initialDepth = 0)
        {
            var work = new Stack<Tuple<ITypeSymbol, int>>(); work.Push(Tuple.Create(type, initialDepth));
            while (work.Count != 0)
            {
                var item = work.Pop(); TypeStep(useSource, item.Item2);
                var array = item.Item1 as IArrayTypeSymbol;
                if (array != null) { options.ProductionBudget.Reserve(useSource); work.Push(Tuple.Create(array.ElementType, item.Item2 + 1)); continue; }
                var named = item.Item1 as INamedTypeSymbol;
                if (named == null) continue;
                if (named.ContainingType != null) { options.ProductionBudget.Reserve(useSource); work.Push(Tuple.Create((ITypeSymbol)named.ContainingType, item.Item2 + 1)); }
                foreach (var argument in named.TypeArguments)
                { options.ProductionBudget.Reserve(useSource); work.Push(Tuple.Create(argument, item.Item2 + 1)); }
            }
        }
        private bool ContainsOpen(ITypeSymbol type, IrSource useSource, int depth)
        {
            TypeStep(useSource, depth);
            if (type is ITypeParameterSymbol) return true;
            var named = type as INamedTypeSymbol;
            if (named == null) return false;
            foreach (var argument in named.TypeArguments) if (ContainsOpen(argument, useSource, depth + 1)) return true;
            return named.ContainingType != null && ContainsOpen(named.ContainingType, useSource, depth + 1);
        }
        private ITypeSymbol Close(ITypeSymbol type, IReadOnlyDictionary<ITypeParameterSymbol, ITypeSymbol> parameters, IrSource useSource, int depth)
        {
            TypeStep(useSource, depth);
            var parameter = type as ITypeParameterSymbol; ITypeSymbol value;
            if (parameter != null)
            {
                if (!parameters.TryGetValue(parameter, out value)) return type;
                GuardType(value, useSource, depth); return value;
            }
            var named = type as INamedTypeSymbol;
            if (named == null) return type;
            var owner = named.ContainingType == null ? null : Close(named.ContainingType, parameters, useSource, depth + 1) as INamedTypeSymbol;
            var definition = owner == null ? named.OriginalDefinition : owner.GetTypeMembers(named.Name, named.Arity)
                .First(n => SymbolEqualityComparer.Default.Equals(n.OriginalDefinition, named.OriginalDefinition));
            if (named.Arity == 0) return definition;
            var arguments = new List<ITypeSymbol>();
            foreach (var argument in named.TypeArguments)
            { options.ProductionBudget.Reserve(useSource); arguments.Add(Close(argument, parameters, useSource, depth + 1)); }
            return definition.Construct(arguments.ToArray());
        }
    }
}
