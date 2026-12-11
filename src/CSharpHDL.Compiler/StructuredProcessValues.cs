using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpHDL.Compiler
{
    internal sealed class StructuredLoweredLeaf
    {
        internal StructuredLoweredLeaf(string path, IrExpression value) { Path = path; Value = value; }
        internal string Path { get; } internal IrExpression Value { get; }
    }
    internal sealed class StructuredLoweredValue
    {
        internal StructuredLoweredValue(ElaboratedValueShape shape, IEnumerable<StructuredLoweredLeaf> leaves) { Shape = shape; Leaves = leaves.ToArray(); }
        internal ElaboratedValueShape Shape { get; } internal IReadOnlyList<StructuredLoweredLeaf> Leaves { get; }
    }
    internal sealed class StructuredLocalGroup
    {
        internal StructuredLocalGroup(ElaboratedValueShape shape, IReadOnlyDictionary<string, IrLocal> leaves) { Shape = shape; Leaves = leaves; }
        internal ElaboratedValueShape Shape { get; } internal IReadOnlyDictionary<string, IrLocal> Leaves { get; }
    }

    internal sealed partial class ExpressionBinding
    {
        internal readonly Dictionary<ILocalSymbol, StructuredLocalGroup> LocalValues = new Dictionary<ILocalSymbol, StructuredLocalGroup>(SymbolEqualityComparer.Default);
        internal readonly Dictionary<ILocalSymbol, int> IndexValues = new Dictionary<ILocalSymbol, int>(SymbolEqualityComparer.Default);
        internal readonly List<StructuredOriginContext> LoopContexts = new List<StructuredOriginContext>();
        internal readonly Dictionary<string, string> LoopKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, StructuredBinding> localConstants = new Dictionary<string, StructuredBinding>(StringComparer.Ordinal);
        private readonly Dictionary<string, Tuple<IrElement, string[]>> loopOrigins = new Dictionary<string, Tuple<IrElement, string[]>>(StringComparer.Ordinal);
        private readonly Dictionary<string, StructuredTypeDefinition> resolvedDefinitions = new Dictionary<string, StructuredTypeDefinition>(StringComparer.Ordinal);
        private IReadOnlyList<string> baseContexts;
        private IReadOnlyList<string> baseBindings;
        internal string LoopSuffix => LoopContexts.Count == 0 ? "" : "/iterations/" + string.Join("/", LoopContexts.Select(c => LoopKeys[c.ConstructId] +
            (c.Index.HasValue ? "/index/" + c.Index.Value.ToString(CultureInfo.InvariantCulture) : "/compact")));
        internal ElaboratedValueShape ValueShape(ITypeSymbol type)
        {
            if (type == null) return null;
            var shape = StructuredTypeFacts.ResolveValue(type, process.Instance, design, api, compilation, options, token);
            if (shape != null) resolvedDefinitions[shape.TypeId] = shape.Definition;
            return shape;
        }
        internal StructuredTypeDefinition ValueDefinition(string id) => resolvedDefinitions.TryGetValue(id, out var known) ? known : design.ValueTypes.Select(t => t.Definition).First(t => t.Id == id);
        internal StructuredDeclaredTypeBinding LeafBinding(string id, string typeId)
        {
            var definition = ValueDefinition(typeId);
            return new StructuredDeclaredTypeBinding(id, definition.DeclarationKey, definition.Type, definition.Source, definition.TrustedApiIdentity, definition.ClosedTypeArguments);
        }
        internal void AddLeafBinding(string id, string typeId)
        { options.ProductionBudget.Reserve(process.Source); typeBindings.Add(LeafBinding(id, typeId)); }
        internal IReadOnlyList<string> BaseContexts
        {
            get
            {
                EnsureBaseOrigins(); return baseContexts;
            }
        }
        private void EnsureBaseOrigins()
        {
            if (baseContexts != null) return;
            var declared = design.Catalog.Origins;
            if (declared == null) { baseContexts = Array.Empty<string>(); baseBindings = Array.Empty<string>(); return; }
            // Only actual instance ancestry participates. An absent ordinary
            // descendant row can inherit an ancestor's supplied facts, while an
            // explicit empty or malformed row is preserved for final rejection.
            options.ProductionBudget.Reserve(process.Source, design.Instances.Count);
            var ancestors = design.Instances.Where(i => process.Instance == i.Instance || process.Instance.StartsWith(i.Instance + "/", StringComparison.Ordinal))
                .OrderBy(i => i.Instance.Length).ToArray();
            options.ProductionBudget.Reserve(process.Source, ancestors.Length + 1);
            var relevant = new HashSet<string>(ancestors.Select(i => i.Id), StringComparer.Ordinal) { process.Id };
            var supplied = new Dictionary<string, StructuredElementOrigin>(StringComparer.Ordinal);
            foreach (var origin in declared.Elements)
            {
                token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(process.Source);
                if (relevant.Contains(origin.ElementId) && !supplied.ContainsKey(origin.ElementId)) { options.ProductionBudget.Reserve(process.Source); supplied.Add(origin.ElementId, origin); }
            }
            StructuredElementOrigin nearest = null;
            var applicable = new HashSet<string>(StringComparer.Ordinal);
            void Include(IEnumerable<string> ids)
            {
                foreach (var id in ids) { token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(process.Source); applicable.Add(id); }
            }
            foreach (var ancestor in ancestors)
            {
                StructuredElementOrigin origin;
                if (!supplied.TryGetValue(ancestor.Id, out origin)) continue;
                nearest = origin; Include(origin.BindingIds);
            }
            StructuredElementOrigin explicitProcess;
            if (supplied.TryGetValue(process.Id, out explicitProcess)) { nearest = explicitProcess; Include(explicitProcess.BindingIds); }
            baseContexts = nearest == null ? Array.Empty<string>() : nearest.ContextIds;
            options.ProductionBudget.Reserve(process.Source, baseContexts.Count);
            var selectedContexts = new HashSet<string>(baseContexts, StringComparer.Ordinal);
            foreach (var context in declared.Contexts)
            {
                token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(process.Source);
                if (selectedContexts.Contains(context.Id)) Include(context.BindingIds);
            }
            options.ProductionBudget.Reserve(process.Source, applicable.Count);
            baseBindings = applicable.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        }
        internal void RecordLoopOrigin(IrElement element)
        {
            if (!options.UsesM15Core || LoopContexts.Count == 0 || loopOrigins.ContainsKey(element.Id)) return;
            var parents = BaseContexts;
            options.ProductionBudget.Reserve(element.Source, 1 + parents.Count + LoopContexts.Count);
            loopOrigins.Add(element.Id, Tuple.Create(element, parents.Concat(LoopContexts.Select(c => c.Id)).ToArray()));
        }
        internal IEnumerable<StructuredElementOrigin> LoopOrigins
        {
            get
            {
                if (loopOrigins.Count == 0) return Enumerable.Empty<StructuredElementOrigin>();
                EnsureBaseOrigins();
                options.ProductionBudget.Reserve(process.Source, design.Constants.Count + design.Widths.Count + localConstants.Count + baseBindings.Count);
                var bindingIds = design.Constants.Select(c => StructuredIdentity.Binding(design.Root, c.DeclarationKey))
                    .Concat(design.Widths.Where(w => w.Instance == process.Instance || process.Instance.StartsWith(w.Instance + "/", StringComparison.Ordinal)).Select(w => StructuredIdentity.Binding(w.Instance, w.ParameterKey)))
                    .Concat(baseBindings).Concat(localConstants.Keys).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
                long references = loopOrigins.Values.Sum(entry => (long)entry.Item2.Length + bindingIds.Length);
                options.ProductionBudget.Reserve(process.Source, references > 100000 ? 100001 : (int)references);
                return loopOrigins.Values.Select(entry => new StructuredElementOrigin(StructuredIdentity.Origin(entry.Item1.Id, entry.Item1.Key), entry.Item1.Id, entry.Item1.Key, entry.Item1.Source, contextIds: entry.Item2, bindingIds: bindingIds));
            }
        }
        internal IEnumerable<StructuredBinding> LocalConstants => localConstants.Values;
        private bool TryM15Scalar(IOperation operation, int depth, out IrExpression result)
        {
            result = null;
            if (operation.Type?.SpecialType == SpecialType.System_Boolean && operation.ConstantValue.HasValue && operation.ConstantValue.Value is bool boolean)
            { RecordConstantReferences(operation); result = Emit(operation, IrOp.Literal, IrType.Boolean, bits: boolean ? "1" : "0"); return true; }
            if (operation is ILocalReferenceOperation local && LocalValues.ContainsKey(local.Local) ||
                operation is IFieldReferenceOperation field && field.Instance != null && ValueShape(field.Instance.Type)?.Definition.Kind == StructuredTypeKind.Bundle)
            {
                var value = LowerValue(operation, depth + 1);
                if (value != null && value.Shape.Definition.Kind != StructuredTypeKind.Bundle && value.Leaves.Count == 1) result = value.Leaves[0].Value;
                else if (value != null) result = Fail("UnsupportedExpression", "Whole bundle values are expanded within their admitted process use.", operation.Syntax, "M15-VALUE");
                return true;
            }
            var call = operation as IInvocationOperation;
            if (call == null || !api.IsIntrinsic(call.TargetMethod)) return false;
            if (call.TargetMethod.Name == "Enum" || call.TargetMethod.Name == "Read" || call.TargetMethod.Name == "Q")
            {
                var value = LowerValue(operation, depth + 1);
                if (value != null && value.Shape.Definition.Kind != StructuredTypeKind.Bundle && value.Leaves.Count == 1) result = value.Leaves[0].Value;
                else if (value != null) result = Fail("UnsupportedExpression", "Whole bundle values require fieldwise process lowering.", operation.Syntax, "M15-VALUE");
                return true;
            }
            if ((call.TargetMethod.Name == "Equal" || call.TargetMethod.Name == "ExactEqual") && ValueShape(call.Arguments[0].Value.Type)?.Definition.Kind == StructuredTypeKind.Bundle)
            { result = BundleEqual(call, depth + 1); return true; }
            return false;
        }
        internal StructuredLoweredValue LowerValue(IOperation operation, int depth = 0)
        {
            token.ThrowIfCancellationRequested();
            if (operation == null || depth > 128) { Fail("ResourceLimit", "Aggregate expression exceeds its bounded depth.", operation?.Syntax, "M15-VALUE"); return null; }
            if (operation is IParenthesizedOperation paren) return LowerValue(paren.Operand, depth + 1);
            if (operation is IConversionOperation conversion)
            {
                if (conversion.OperatorMethod != null || !conversion.IsImplicit || !SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type)) { Fail("ImplicitConversion", "Aggregate values preserve their exact nominal types.", operation.Syntax, "M15-VALUE"); return null; }
                return LowerValue(conversion.Operand, depth + 1);
            }
            var shape = ValueShape(operation.Type);
            if (shape == null) { Fail("UnsupportedType", "Value needs an admitted closed nominal hardware type.", operation.Syntax, "M15-VALUE"); return null; }
            if (operation is ILocalReferenceOperation local && LocalValues.TryGetValue(local.Local, out var group))
                return new StructuredLoweredValue(shape, shape.Leaves.Select(leaf => new StructuredLoweredLeaf(leaf.MemberPath, EmitLeaf(operation, IrOp.Local, leaf, target: group.Leaves[leaf.MemberPath].Id, suffix: "local"))));
            if (operation is IFieldReferenceOperation member && member.Instance != null && ValueShape(member.Instance.Type)?.Definition.Kind == StructuredTypeKind.Bundle)
            {
                int beforeProjection = findings.Count;
                var direct = DirectProjection(member, shape);
                if (direct != null || findings.Count != beforeProjection) return direct;
                var parent = LowerValue(member.Instance, depth + 1); if (parent == null) return null;
                var projected = new List<StructuredLoweredLeaf>();
                foreach (var leaf in shape.Leaves)
                {
                    var path = member.Field.Name + (leaf.MemberPath.Length == 0 ? "" : "." + leaf.MemberPath);
                    var original = parent.Leaves.SingleOrDefault(l => l.Path == path);
                    if (original == null) { Fail("InvalidMember", "Projection is not an actual bundle member.", operation.Syntax, "M15-VALUE"); return null; }
                    var e = original.Value;
                    projected.Add(new StructuredLoweredLeaf(leaf.MemberPath, EmitLeaf(operation, e.Op, leaf, e.Arguments, e.Target, e.Bits, e.High, e.Low, "projection")));
                }
                return new StructuredLoweredValue(shape, projected);
            }
            var call = operation as IInvocationOperation;
            if (call != null && api.IsIntrinsic(call.TargetMethod))
            {
                var args = call.Arguments.OrderBy(a => a.Parameter.Ordinal).Select(a => a.Value).ToArray();
                if (call.TargetMethod.Name == "Read" || call.TargetMethod.Name == "Q")
                {
                    var handle = StorageValue(args[0]); if (handle == null) return null;
                    if (handle.TypeId != shape.TypeId) { Fail("TypeMismatch", "Read retains the exact declared value type.", operation.Syntax, "M15-VALUE"); return null; }
                    var read = new List<StructuredLoweredLeaf>();
                    foreach (var leaf in shape.Leaves)
                    {
                        var storage = handle.Leaves.Single(l => l.MemberPath == leaf.MemberPath).Storage;
                        if ((call.TargetMethod.Name == "Q") != (storage.Kind == IrStorageKind.Register)) { Fail("InvalidHandle", "Use Q only for registers and Read only for declared ports/signals.", operation.Syntax, "M15-VALUE"); return null; }
                        read.Add(new StructuredLoweredLeaf(leaf.MemberPath, EmitLeaf(operation, call.TargetMethod.Name == "Q" ? IrOp.Q : IrOp.Read, leaf, target: storage.Id, suffix: "read")));
                    }
                    return new StructuredLoweredValue(shape, read);
                }
                if (call.TargetMethod.Name == "Enum") return EnumLiteral(call, args[0], shape);
                if (call.TargetMethod.Name == "Mux" && shape.Definition.Kind == StructuredTypeKind.Bundle)
                {
                    var select = Lower(args[0], depth + 1); var yes = LowerValue(args[1], depth + 1); var no = LowerValue(args[2], depth + 1);
                    if (select == null || yes == null || no == null || !SameValue(shape, yes, operation) || !SameValue(shape, no, operation)) return null;
                    return new StructuredLoweredValue(shape, shape.Leaves.Select(leaf => new StructuredLoweredLeaf(leaf.MemberPath,
                        EmitLeaf(operation, IrOp.Mux, leaf, new[] { select.Id, yes.Leaves.Single(l => l.Path == leaf.MemberPath).Value.Id, no.Leaves.Single(l => l.Path == leaf.MemberPath).Value.Id }, suffix: "mux"))));
                }
            }
            if (operation is IObjectCreationOperation creation && shape.Definition.Kind == StructuredTypeKind.Bundle)
                return BundleLiteral(creation, shape, depth + 1);
            if (shape.Definition.Kind == StructuredTypeKind.Bundle) { Fail("UnsupportedExpression", "Bundle expression is outside the admitted literal/read/local/Mux/member grammar.", operation.Syntax, "M15-VALUE"); return null; }
            var scalar = Lower(operation, depth + 1);
            return scalar == null ? null : new StructuredLoweredValue(shape, new[] { new StructuredLoweredLeaf("", scalar) });
        }
        private bool SameValue(ElaboratedValueShape expected, StructuredLoweredValue actual, IOperation at)
        { if (expected.TypeId == actual.Shape.TypeId) return true; Fail("TypeMismatch", "Aggregate operands retain their exact nominal type.", at.Syntax, "M15-VALUE"); return false; }
        private StructuredLoweredValue DirectProjection(IFieldReferenceOperation projection, ElaboratedValueShape shape)
        {
            var names = new List<string>(); IOperation root = projection;
            while (root is IFieldReferenceOperation member && member.Instance != null && ValueShape(member.Instance.Type)?.Definition.Kind == StructuredTypeKind.Bundle)
            {
                token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(process.Source);
                if (names.Count >= 128) { Fail("ResourceLimit", "Bundle projection exceeds its bounded member depth.", projection.Syntax, "M15-VALUE"); return null; }
                names.Insert(0, member.Field.Name); root = member.Instance;
            }
            var prefix = string.Join(".", names); StructuredLocalGroup local = null; ElaboratedStorageValue storage = null; IrOp op;
            if (root is ILocalReferenceOperation reference && LocalValues.TryGetValue(reference.Local, out local)) op = IrOp.Local;
            else if (root is IInvocationOperation call && api.IsIntrinsic(call.TargetMethod) && (call.TargetMethod.Name == "Read" || call.TargetMethod.Name == "Q"))
            {
                storage = StorageValue(call.Arguments.Single().Value); if (storage == null) return null;
                op = call.TargetMethod.Name == "Read" ? IrOp.Read : IrOp.Q;
            }
            else return null;
            var result = new List<StructuredLoweredLeaf>();
            foreach (var leaf in shape.Leaves)
            {
                var path = prefix + (leaf.MemberPath.Length == 0 ? "" : "." + leaf.MemberPath);
                var target = local != null ? local.Leaves[path].Id : storage.Leaves.Single(l => l.MemberPath == path).Storage.Id;
                result.Add(new StructuredLoweredLeaf(leaf.MemberPath, EmitLeaf(projection, op, leaf, target: target, suffix: "projection")));
            }
            return new StructuredLoweredValue(shape, result);
        }
        private StructuredLoweredValue EnumLiteral(IInvocationOperation call, IOperation argument, ElaboratedValueShape shape)
        {
            while (argument is IConversionOperation conversion && conversion.IsImplicit && SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type)) argument = conversion.Operand;
            var field = argument as IFieldReferenceOperation;
            var member = field == null || field.Field.ContainingType.TypeKind != TypeKind.Enum ? null : shape.Definition.EnumMembers.FirstOrDefault(m => m.Key == ApiSymbols.DeclarationKey(field.Field));
            if (shape.Definition.Kind != StructuredTypeKind.Enum || member == null) { Fail("InvalidEnumLiteral", "Hw.Enum requires an actual declared member of its exact enum.", argument.Syntax, "M15-ENUM"); return null; }
            var number = BigInteger.Parse(member.Encoding, CultureInfo.InvariantCulture); var text = new char[shape.PackedType.Width];
            for (int i = 0; i < text.Length; i++) { if ((i & 255) == 0) token.ThrowIfCancellationRequested(); text[text.Length - 1 - i] = number.IsEven ? '0' : '1'; number /= 2; }
            return new StructuredLoweredValue(shape, new[] { new StructuredLoweredLeaf("", EmitLeaf(call, IrOp.Literal, shape.Leaves[0], bits: new string(text), suffix: "enum")) });
        }
        private StructuredLoweredValue BundleLiteral(IObjectCreationOperation creation, ElaboratedValueShape shape, int depth)
        {
            if (creation.Arguments.Length != 0 || creation.Constructor == null || !creation.Constructor.IsImplicitlyDeclared || creation.Initializer == null) { Fail("InvalidBundleLiteral", "Bundle literals require the implicit constructor and every field exactly once.", creation.Syntax, "M15-BUNDLE"); return null; }
            var values = new Dictionary<string, StructuredLoweredValue>(StringComparer.Ordinal);
            foreach (var initializer in creation.Initializer.Initializers)
            {
                token.ThrowIfCancellationRequested(); var assignment = initializer as ISimpleAssignmentOperation; var target = assignment?.Target as IFieldReferenceOperation;
                var definition = target == null ? null : shape.Definition.BundleMembers.FirstOrDefault(m => m.Name == target.Field.Name);
                if (assignment == null || target == null || definition == null || values.ContainsKey(target.Field.Name)) { Fail("InvalidBundleLiteral", "Bundle initializer members must be exact and unique.", initializer.Syntax, "M15-BUNDLE"); return null; }
                var value = LowerValue(assignment.Value, depth + 1); if (value == null) return null;
                if (value.Shape.TypeId != definition.TypeId) { Fail("TypeMismatch", "Bundle initializer preserves each member's exact nominal type.", initializer.Syntax, "M15-BUNDLE"); return null; }
                values.Add(target.Field.Name, value);
            }
            if (values.Count != shape.Definition.BundleMembers.Count) { Fail("InvalidBundleLiteral", "Bundle initializer must assign every member exactly once.", creation.Syntax, "M15-BUNDLE"); return null; }
            var result = new List<StructuredLoweredLeaf>();
            foreach (var member in shape.Definition.BundleMembers) foreach (var leaf in values[member.Name].Leaves)
                result.Add(new StructuredLoweredLeaf(member.Name + (leaf.Path.Length == 0 ? "" : "." + leaf.Path), leaf.Value));
            return new StructuredLoweredValue(shape, result);
        }
        private IrExpression BundleEqual(IInvocationOperation call, int depth)
        {
            var args = call.Arguments.OrderBy(argument => argument.Parameter.Ordinal).Select(argument => argument.Value).ToArray();
            var a = LowerValue(args[0], depth + 1); var b = LowerValue(args[1], depth + 1);
            if (a == null || b == null || !SameValue(a.Shape, b, call)) return null;
            var resultShape = ValueShape(call.Type); var output = resultShape.Leaves[0]; IrExpression result = null;
            foreach (var leaf in a.Shape.Leaves)
            {
                var part = EmitLeaf(call, call.TargetMethod.Name == "Equal" ? IrOp.Equal : IrOp.ExactEqual, output,
                    new[] { a.Leaves.Single(l => l.Path == leaf.MemberPath).Value.Id, b.Leaves.Single(l => l.Path == leaf.MemberPath).Value.Id }, suffix: "equal/" + leaf.MemberPath);
                result = result == null ? part : EmitLeaf(call, IrOp.And, output, new[] { result.Id, part.Id }, suffix: "consensus/" + leaf.MemberPath);
            }
            return result;
        }
        internal ElaboratedStorageValue StorageValue(IOperation operation)
        {
            while (operation is IConversionOperation conversion && conversion.IsImplicit && SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type)) operation = conversion.Operand;
            int? index = null; IFieldReferenceOperation field;
            if (operation is IArrayElementReferenceOperation array)
            {
                field = array.ArrayReference as IFieldReferenceOperation;
                var value = array.Indices.Length == 1 ? Constant(array.Indices[0]) : default(Optional<object>);
                var number = value.HasValue ? Integer(value.Value) : null;
                if (!number.HasValue || number.Value < int.MinValue || number.Value > int.MaxValue) { Fail("InvalidIndex", "Array handles require a constant or active static-loop Int32 index.", operation.Syntax, "M15-ARRAY"); return null; }
                index = (int)number.Value;
            }
            else field = operation as IFieldReferenceOperation;
            if (field == null || !(field.Instance is IInstanceReferenceOperation receiver) || receiver.ReferenceKind != InstanceReferenceKind.ContainingTypeInstance) { Fail("InvalidHandle", "Hardware handles bind directly to this instance's declared field/index.", operation.Syntax, "M15-ARRAY"); return null; }
            var key = ApiSymbols.DeclarationKey(field.Field);
            if (index.HasValue)
            {
                var declaredArray = design.StorageArrays.FirstOrDefault(a => a.Instance == process.Instance && a.DeclarationKey == key);
                if (declaredArray == null || index.Value < 0 || index.Value >= declaredArray.Length) { Fail("InvalidIndex", "Array index is outside the declared fixed length.", operation.Syntax, "M15-ARRAY"); return null; }
            }
            var result = design.StorageValues.FirstOrDefault(v => v.Instance == process.Instance && v.DeclarationKey == key && v.Index == index);
            if (result == null) Fail("InvalidHandle", "No actual declared hardware value matches this handle.", operation.Syntax, "M15-ARRAY");
            return result;
        }
        internal IrExpression EmitLeaf(IOperation operation, IrOp op, ElaboratedValueLeaf leaf, IEnumerable<string> arguments = null, string target = null, string bits = null, int high = 0, int low = 0, string suffix = "value")
        {
            var source = Source(operation.Syntax); options.ProductionBudget.Reserve(source);
            var key = process.Key + "/expr/" + Role(operation.Syntax) + LoopSuffix + "/leaf/" + (leaf.MemberPath.Length == 0 ? "root" : leaf.MemberPath) + "/" + suffix;
            var node = new IrExpression(process.Instance, key, source, process.Id, op, leaf.Type, arguments, target, bits, high, low);
            if (!nodeIds.Add(node.Id)) return Fail("InvalidIdentity", "Expanded expression role must be unique.", operation.Syntax, "M15-VALUE");
            options.ProductionBudget.Text(source, key, bits, target); AddLeafBinding(node.Id, leaf.TypeId); nodes.Add(node); RecordLoopOrigin(node); return node;
        }
    }
}
