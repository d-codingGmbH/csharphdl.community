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
    internal sealed partial class ExpressionBinding
    {
        private int constantDepth, constantDependencyDepth;
        internal string SourceRole(SyntaxNode syntax)
        {
            var roles = new Stack<int>();
            for (var current = syntax; !Same(current, body) && current.Parent != null; current = current.Parent)
                roles.Push(current.Parent.ChildNodes().TakeWhile(child => !Same(child, current)).Count());
            return roles.Count == 0 ? "root" : string.Join(".", roles.Select(n => n.ToString(CultureInfo.InvariantCulture)));
        }
        private Optional<object> StructuredConstant(IOperation operation)
        {
            if (++constantDepth > 128) { constantDepth--; Fail("ResourceLimit", "Constant/index projection exceeds its bounded depth.", operation.Syntax, "M15-LOOP"); return default(Optional<object>); }
            try { return StructuredConstantCore(operation); } finally { constantDepth--; }
        }
        private Optional<object> StructuredConstantCore(IOperation operation)
        {
            RecordConstantReferences(operation);
            var known = compilation.GetSemanticModel(operation.Syntax.SyntaxTree).GetConstantValue(operation.Syntax, token);
            if (known.HasValue) return known;
            if (operation is IParenthesizedOperation parenthesized) return StructuredConstant(parenthesized.Operand);
            if (operation is ILocalReferenceOperation local && IndexValues.TryGetValue(local.Local, out var index)) return new Optional<object>(index);
            if (operation is IConversionOperation conversion && conversion.OperatorMethod == null)
            {
                var operand = StructuredConstant(conversion.Operand); var number = operand.HasValue ? (operand.Value is char character ? (BigInteger?)(int)character : Integer(operand.Value)) : null;
                if (!number.HasValue) return default(Optional<object>);
                object value = null; var n = number.Value;
                switch (conversion.Type.SpecialType)
                {
                    case SpecialType.System_SByte: if (n >= sbyte.MinValue && n <= sbyte.MaxValue) value = (sbyte)n; break;
                    case SpecialType.System_Byte: if (n >= byte.MinValue && n <= byte.MaxValue) value = (byte)n; break;
                    case SpecialType.System_Int16: if (n >= short.MinValue && n <= short.MaxValue) value = (short)n; break;
                    case SpecialType.System_UInt16: if (n >= ushort.MinValue && n <= ushort.MaxValue) value = (ushort)n; break;
                    case SpecialType.System_Int32: if (n >= int.MinValue && n <= int.MaxValue) value = (int)n; break;
                    case SpecialType.System_UInt32: if (n >= uint.MinValue && n <= uint.MaxValue) value = (uint)n; break;
                    case SpecialType.System_Int64: if (n >= long.MinValue && n <= long.MaxValue) value = (long)n; break;
                    case SpecialType.System_UInt64: if (n >= ulong.MinValue && n <= ulong.MaxValue) value = (ulong)n; break;
                    case SpecialType.System_Char: if (n >= char.MinValue && n <= char.MaxValue) value = (char)(ushort)n; break;
                }
                if (value != null) return new Optional<object>(value);
                Fail("InvalidLiteral", "A substituted loop index must fit every admitted built-in integral cast; unchecked wrapping is not elaboration.", operation.Syntax, "M15-LOOP");
            }
            return default(Optional<object>);
        }
        internal void RecordConstantReferences(IOperation operation)
        {
            if (operation == null) return; options.ProductionBudget.Reserve(process.Source); var work = new Stack<IOperation>(); work.Push(operation);
            while (work.Count != 0)
            {
                token.ThrowIfCancellationRequested(); var current = work.Pop();
                if (current is ILocalReferenceOperation local && local.Local.IsConst) LocalConstant(local.Local);
                foreach (var child in current.ChildOperations) { options.ProductionBudget.Reserve(process.Source); work.Push(child); }
            }
        }
        internal IReadOnlyList<string> ConstantReferences(IOperation operation)
        {
            if (operation == null) return Array.Empty<string>();
            RecordConstantReferences(operation); options.ProductionBudget.Reserve(process.Source, 2); var result = new HashSet<string>(StringComparer.Ordinal); var work = new Stack<IOperation>(); work.Push(operation);
            while (work.Count != 0)
            {
                token.ThrowIfCancellationRequested(); var current = work.Pop();
                if (current is IFieldReferenceOperation field && field.Field.IsConst && design.Constants.Any(c => c.DeclarationKey == ApiSymbols.DeclarationKey(field.Field))) { options.ProductionBudget.Reserve(process.Source); result.Add(StructuredIdentity.Binding(design.Root, ApiSymbols.DeclarationKey(field.Field))); }
                if (current is ILocalReferenceOperation local && local.Local.IsConst) { var binding = LocalConstant(local.Local); if (binding != null) { options.ProductionBudget.Reserve(process.Source); result.Add(binding.Id); } }
                foreach (var child in current.ChildOperations) { options.ProductionBudget.Reserve(process.Source); work.Push(child); }
            }
            options.ProductionBudget.Reserve(process.Source, result.Count);
            return result.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        }
        private StructuredBinding LocalConstant(ILocalSymbol symbol)
        {
            if (++constantDependencyDepth > 128) { constantDependencyDepth--; Fail("ResourceLimit", "Constant dependency graph exceeds its bounded depth.", symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token), "M15-LOOP"); return null; }
            try { return LocalConstantCore(symbol); } finally { constantDependencyDepth--; }
        }
        private StructuredBinding LocalConstantCore(ILocalSymbol symbol)
        {
            var declaration = symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) as VariableDeclaratorSyntax;
            if (declaration == null) return null;
            var scope = declaration.Ancestors().OfType<BlockSyntax>().FirstOrDefault();
            var key = process.Key + "/constant/" + symbol.Name + "/scope/" + SourceRole((SyntaxNode)scope ?? declaration);
            var id = StructuredIdentity.Binding(process.Instance, key); if (localConstants.TryGetValue(id, out var previous)) return previous;
            var sourceSyntax = declaration.Initializer?.Value ?? (SyntaxNode)declaration; var original = Source(sourceSyntax);
            var source = new IrSource(original.Path, original.Hash, original.Start, original.Length, key);
            StructuredBindingKind kind; string value; string typeId = null;
            if (symbol.Type.SpecialType == SpecialType.System_String) { kind = StructuredBindingKind.String; value = symbol.ConstantValue as string; }
            else if (symbol.ConstantValue is bool boolean) { kind = StructuredBindingKind.Boolean; value = boolean ? "true" : "false"; }
            else
            {
                var integer = symbol.ConstantValue is char character ? (BigInteger?)(int)character : Integer(symbol.ConstantValue);
                if (!integer.HasValue) { Fail("UnsupportedType", "Process constants must be admitted integral, Boolean, enum-member or string data.", declaration, "M15-LOOP"); return null; }
                kind = symbol.Type.TypeKind == TypeKind.Enum && !(options.IsM31 && api.IsType(symbol.Type, "BoundaryMode")) ? StructuredBindingKind.Enum : StructuredBindingKind.Integer; value = integer.Value.ToString(CultureInfo.InvariantCulture);
                if (kind == StructuredBindingKind.Enum)
                {
                    var prefix = ApiSymbols.TypeKey(symbol.Type) + ".";
                    var enumType = design.ValueTypes.FirstOrDefault(s => s.Definition.Kind == StructuredTypeKind.Enum && s.Definition.EnumMembers.Any(m => m.Key.StartsWith(prefix, StringComparison.Ordinal)));
                    if (enumType == null) { Fail("UnsupportedType", "Enum constants require their actual admitted enum definition.", declaration, "M15-ENUM"); return null; }
                    typeId = enumType.TypeId;
                }
            }
            // C# has already rejected constant cycles. Publish the key before walking
            // dependencies so each compiler-only declaration is recorded exactly once.
            var owner = design.Instances.Single(i => i.Instance == process.Instance).Id;
            var placeholder = new StructuredBinding(id, owner, key, symbol.Name, kind, value, source, typeId);
            localConstants.Add(id, placeholder); options.ProductionBudget.Reserve(source);
            var operation = declaration.Initializer == null ? null : compilation.GetSemanticModel(declaration.SyntaxTree).GetOperation(declaration.Initializer.Value, token);
            var dependencies = operation == null ? Array.Empty<string>() : ConstantReferences(operation);
            var result = new StructuredBinding(id, owner, key, symbol.Name, kind, value, source, typeId, dependencies: dependencies);
            localConstants[id] = result; return result;
        }
    }

    internal sealed class StructuredLoopPlan
    {
        internal IForLoopOperation Loop; internal ILocalSymbol Index; internal int Start, End, Step, Count; internal string Key, Id; internal IrSource Source; internal IReadOnlyList<string> Bindings;
    }
    internal sealed partial class BodyBinding
    {
        private const int MaximumExpandedIterations = 100000;
        private readonly Dictionary<string, IrLocal> expandedLocals = new Dictionary<string, IrLocal>(StringComparer.Ordinal);
        private readonly Dictionary<string, StructuredLocalGroup> localGroups = new Dictionary<string, StructuredLocalGroup>(StringComparer.Ordinal);
        private readonly Dictionary<string, StructuredConstruct> loopDefinitions = new Dictionary<string, StructuredConstruct>(StringComparer.Ordinal);
        private readonly Dictionary<string, StructuredConstructEvaluation> loopEvaluations = new Dictionary<string, StructuredConstructEvaluation>(StringComparer.Ordinal);
        private readonly Dictionary<string, StructuredOriginContext> loopContexts = new Dictionary<string, StructuredOriginContext>(StringComparer.Ordinal);
        internal IEnumerable<IrLocal> Locals => expandedLocals.Values;
        internal StructuredDeclaredCatalog Catalog => new StructuredDeclaredCatalog(origins: new StructuredOrigins(loopDefinitions.Values, loopContexts.Values, values.LoopOrigins), evaluations: loopEvaluations.Values, bindings: values.LocalConstants);
        private StructuredLocalGroup PrepareLocal(ILocalSymbol symbol, IOperation operation)
        {
            var shape = values.ValueShape(symbol.Type);
            if (shape == null) { Error("UnsupportedLocal", "Process locals require admitted hardware values or exact predicates.", operation, "M15-LOCAL"); return null; }
            var declaration = symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token); var original = process.Locals.FirstOrDefault(l => declaration != null && l.Source.Start == declaration.SpanStart);
            if (original == null) { Error("InvalidLocal", "Local declaration is absent from its compiler-bound process.", operation, "M15-LOCAL"); return null; }
            var scope = declaration.Ancestors().OfType<BlockSyntax>().FirstOrDefault();
            var key = process.Key + "/local/" + symbol.Name + "/scope/" + values.SourceRole((SyntaxNode)scope ?? declaration) + values.LoopSuffix;
            if (localGroups.TryGetValue(key, out var existing)) { values.LocalValues[symbol] = existing; return existing; }
            var leaves = new Dictionary<string, IrLocal>(StringComparer.Ordinal);
            foreach (var leaf in shape.Leaves)
            {
                options.ProductionBudget.Reserve(original.Source); var leafKey = key + (leaf.MemberPath.Length == 0 ? "" : "/member/" + leaf.MemberPath);
                var local = new IrLocal(process.Instance, leafKey, original.Source, leaf.Type);
                expandedLocals.Add(local.Id, local); leaves.Add(leaf.MemberPath, local); values.AddLeafBinding(local.Id, leaf.TypeId); values.RecordLoopOrigin(local);
            }
            var result = new StructuredLocalGroup(shape, leaves); localGroups.Add(key, result); values.LocalValues[symbol] = result; return result;
        }
        private IReadOnlyList<IrStatement> AssignValue(IOperation operation, string role, StructuredLocalGroup local, IOperation initializer)
        {
            values.BeginValue(initializer, role + "/value"); var value = values.LowerValue(initializer); if (value == null) return Array.Empty<IrStatement>();
            if (value.Shape.TypeId != local.Shape.TypeId) { Error("TypeMismatch", "Local assignment preserves its entire nominal value type.", operation, "M15-LOCAL"); return Array.Empty<IrStatement>(); }
            var result = new List<IrStatement>(); var staged = new Dictionary<string, IrExpression>(StringComparer.Ordinal);
            if (local.Shape.Definition.Kind == StructuredTypeKind.Bundle && !(operation is IVariableDeclaratorOperation))
            {
                // Evaluate all aggregate RHS leaves before changing any target leaf,
                // including a source local used by its own whole-value assignment.
                foreach (var leaf in local.Shape.Leaves)
                {
                    var source = values.Source(operation.Syntax); options.ProductionBudget.Reserve(source);
                    var temporary = new IrLocal(process.Instance, process.Key + "/temporary/" + role + values.LoopSuffix + "/" + leaf.MemberPath, source, leaf.Type);
                    expandedLocals.Add(temporary.Id, temporary); values.AddLeafBinding(temporary.Id, leaf.TypeId); values.RecordLoopOrigin(temporary);
                    result.Add(Statement(operation, role + "/stage/" + leaf.MemberPath, IrStatementKind.AssignLocal, value.Leaves.Single(l => l.Path == leaf.MemberPath).Value, temporary.Id));
                    staged.Add(leaf.MemberPath, values.EmitLeaf(initializer, IrOp.Local, leaf, target: temporary.Id, suffix: "stage-read/" + role));
                }
            }
            foreach (var leaf in local.Shape.Leaves)
                result.Add(Statement(operation, role + "/assign/" + (leaf.MemberPath.Length == 0 ? "root" : leaf.MemberPath), IrStatementKind.AssignLocal,
                    staged.ContainsKey(leaf.MemberPath) ? staged[leaf.MemberPath] : value.Leaves.Single(l => l.Path == leaf.MemberPath).Value, local.Leaves[leaf.MemberPath].Id));
            return result;
        }
        private IReadOnlyList<IrStatement> WriteValue(IInvocationOperation call, string role)
        {
            var args = call.Arguments.OrderBy(a => a.Parameter.Ordinal).Select(a => a.Value).ToArray();
            var target = values.StorageValue(args[0]);
            if (call.TargetMethod.Name == "Release")
            {
                if (target == null) return Array.Empty<IrStatement>();
                if (!options.IsM31 || target.Leaves.Count != 1 || target.Leaves[0].Storage.Kind != IrStorageKind.Driver)
                { Error("InvalidRelease", "Release requires an actual same-instance scalar Driver field.", call, "M31-DRIVER"); return Array.Empty<IrStatement>(); }
                var location = values.Source(call.Syntax); options.ProductionBudget.Reserve(location);
                var release = new IrStatement(process.Instance, process.Key + "/" + role + "/release", location, IrStatementKind.Release, string.Empty, target.Leaves[0].Storage.Id);
                values.RecordLoopOrigin(release); return new[] { release };
            }
            values.BeginValue(args[1], role + "/value"); var value = values.LowerValue(args[1]);
            if (target == null || value == null) return Array.Empty<IrStatement>();
            if (target.TypeId != value.Shape.TypeId) { Error("TypeMismatch", "Whole-value writes retain the destination's exact nominal type.", call, "M15-VALUE"); return Array.Empty<IrStatement>(); }
            return value.Shape.Leaves.Select(leaf => Statement(call, role + "/write/" + (leaf.MemberPath.Length == 0 ? "root" : leaf.MemberPath),
                call.TargetMethod.Name == "Next" ? IrStatementKind.Next : IrStatementKind.Drive,
                value.Leaves.Single(l => l.Path == leaf.MemberPath).Value, target.Leaves.Single(l => l.MemberPath == leaf.MemberPath).Storage.Id)).ToArray();
        }
        private StructuredLoopPlan LoopPlan(IForLoopOperation loop, int maximumIterations = MaximumExpandedIterations)
        {
            var before = loop.Before.Length == 1 ? loop.Before[0] as IVariableDeclarationGroupOperation : null;
            var declaration = before != null && before.Declarations.Length == 1 && before.Declarations[0].Declarators.Length == 1 ? before.Declarations[0].Declarators[0] : null;
            var index = declaration?.Symbol; var initializer = declaration == null ? null : declaration.Initializer?.Value ?? before.Declarations[0].Initializer?.Value;
            var condition = loop.Condition as IBinaryOperation;
            var left = condition?.LeftOperand as ILocalReferenceOperation;
            var bottom = loop.AtLoopBottom.Length == 1 ? loop.AtLoopBottom[0] : null;
            if (bottom is IExpressionStatementOperation expression) bottom = expression.Operation;
            var update = bottom as ICompoundAssignmentOperation; var target = update?.Target as ILocalReferenceOperation;
            bool ascending = condition != null && condition.OperatorKind == BinaryOperatorKind.LessThan;
            bool descending = condition != null && condition.OperatorKind == BinaryOperatorKind.GreaterThan;
            if (index == null || index.Type.SpecialType != SpecialType.System_Int32 || initializer == null || left == null || !SymbolEqualityComparer.Default.Equals(left.Local, index) ||
                condition.OperatorMethod != null || !ascending && !descending || update == null || update.OperatorMethod != null || target == null || !SymbolEqualityComparer.Default.Equals(target.Local, index) ||
                update.OperatorKind != (ascending ? BinaryOperatorKind.Add : BinaryOperatorKind.Subtract))
            { Error("UnsupportedProcess", "Static loops require int index=Start; index<End/index>End; index+=PositiveStep/index-=PositiveStep.", loop, "M15-LOOP"); return null; }
            int? Bound(IOperation operation)
            {
                values.RecordConstantReferences(operation);
                var constant = operation.ConstantValue;
                return operation.Type?.SpecialType == SpecialType.System_Int32 && constant.HasValue && constant.Value is int value ? (int?)value : null;
            }
            var start = Bound(initializer); var end = Bound(condition.RightOperand); var step = Bound(update.Value);
            if (!start.HasValue || !end.HasValue || !step.HasValue || step <= 0)
            { Error("InvalidLoopBounds", "Loop bounds/positive step must be compiler-bound Int32 constants independent of every loop index.", loop, "M15-LOOP"); return null; }
            long distance = ascending ? (long)end.Value - start.Value : (long)start.Value - end.Value;
            long count = distance <= 0 ? 0 : (distance + step.Value - 1) / step.Value;
            int signedStep = ascending ? step.Value : -step.Value;
            long final = (long)start.Value + count * signedStep;
            if (count > 0 && (final < int.MinValue || final > int.MaxValue))
            { Error("InvalidLoopBounds", "The checked loop index/update sequence overflows Int32.", loop, "M15-LOOP"); return null; }
            if (count > maximumIterations) { Error("ResourceLimit", "Static loop iteration count exceeds the selected finite budget.", loop, "M15-LOOP"); return null; }
            var key = process.Key + "/loop/" + values.SourceRole(loop.Syntax) + "/" + index.Name; var source = values.Source(loop.Syntax);
            var dependencies = values.ConstantReferences(initializer).Concat(values.ConstantReferences(condition.RightOperand)).Concat(values.ConstantReferences(update.Value)).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            return new StructuredLoopPlan { Loop = loop, Index = index, Start = start.Value, End = end.Value, Step = signedStep, Count = (int)count, Key = key,
                Id = StructuredIdentity.Construct(process.Instance, key, StructuredConstructKind.ProcessLoop, "loop_" + index.Name), Source = source, Bindings = dependencies };
        }
        private bool ValidateLoop(IForLoopOperation loop, long multiplier, HashSet<ILocalSymbol> indices)
        {
            var plan = LoopPlan(loop); if (plan == null) return false;
            long work = multiplier * plan.Count;
            if (work > MaximumExpandedIterations) { Error("ResourceLimit", "Nested static-loop product exceeds the finite expansion budget.", loop, "M15-LOOP"); return false; }
            options.ProductionBudget.Reserve(plan.Source, (int)work);
            if (!loopDefinitions.ContainsKey(plan.Id))
            {
                options.ProductionBudget.Reserve(plan.Source, 2 + plan.Count);
                loopDefinitions.Add(plan.Id, new StructuredConstruct(plan.Id, design.Instances.Single(i => i.Instance == process.Instance).Id, plan.Key, StructuredConstructKind.ProcessLoop, "loop_" + plan.Index.Name, plan.Source));
                values.LoopKeys.Add(plan.Id, plan.Key.Substring(process.Key.Length).TrimStart('/'));
                loopEvaluations.Add(plan.Id, new StructuredConstructEvaluation(plan.Id, plan.Start, plan.Count, plan.Step, plan.End,
                    indices: Enumerable.Range(0, plan.Count).Select(i => checked((int)((long)plan.Start + (long)i * plan.Step))), bindingIds: plan.Bindings));
            }
            var nested = new HashSet<ILocalSymbol>(indices, SymbolEqualityComparer.Default) { plan.Index };
            return ValidateLoopStatement(loop.Body, work, nested);
        }
        private bool ValidateLoopStatement(IOperation operation, long multiplier, HashSet<ILocalSymbol> indices)
        {
            if (++statementValidationDepth > 128) { statementValidationDepth--; Error("ResourceLimit", "Loop statement grammar exceeds its bounded depth.", operation, "M15-LOOP"); return false; }
            try { return ValidateLoopStatementCore(operation, multiplier, indices); } finally { statementValidationDepth--; }
        }
        private int statementValidationDepth, valueValidationDepth;
        private bool ValidateLoopStatementCore(IOperation operation, long multiplier, HashSet<ILocalSymbol> indices)
        {
            token.ThrowIfCancellationRequested();
            if (operation is IBlockOperation block) { bool valid = true; foreach (var child in block.Operations) valid &= ValidateLoopStatement(child, multiplier, indices); return valid; }
            if (operation is IEmptyOperation) return true;
            if (operation is IForLoopOperation nested) return ValidateLoop(nested, multiplier, indices);
            if (operation is IConditionalOperation conditional && conditional.Type == null)
            { var valid = ValidateLoopValue(conditional.Condition, indices); valid &= ValidateLoopStatement(conditional.WhenTrue, multiplier, indices); if (conditional.WhenFalse != null) valid &= ValidateLoopStatement(conditional.WhenFalse, multiplier, indices); return valid; }
            if (operation is IVariableDeclarationGroupOperation group)
            {
                bool valid = true;
                foreach (var declaration in group.Declarations) foreach (var item in declaration.Declarators)
                {
                    if (item.Symbol.IsConst) continue;
                    if (values.ValueShape(item.Symbol.Type) == null) { Error("UnsupportedLocal", "Loop bodies cannot create host locals or aliases.", item, "M15-LOOP"); valid = false; }
                    var initializer = item.Initializer?.Value ?? declaration.Initializer?.Value; if (initializer != null) valid &= ValidateLoopValue(initializer, indices);
                }
                return valid;
            }
            if (operation is IExpressionStatementOperation expression) operation = expression.Operation;
            if (operation is ISimpleAssignmentOperation assignment && assignment.Target is ILocalReferenceOperation local && !indices.Contains(local.Local)) return ValidateLoopValue(assignment.Value, indices);
            if (operation is IInvocationOperation call && api.IsIntrinsic(call.TargetMethod) && (call.TargetMethod.Name == "Next" || call.TargetMethod.Name == "Drive"))
            { var args = call.Arguments.OrderBy(a => a.Parameter.Ordinal).Select(a => a.Value).ToArray(); return ValidateHandleShape(args[0], indices) & ValidateLoopValue(args[1], indices); }
            Error("UnsupportedProcess", "Loop bodies admit only hardware statements, static for loops and ordinary if/else; no escaping/index mutation/runtime control flow.", operation, "M15-LOOP"); return false;
        }
        private bool ValidateHandleShape(IOperation operation, HashSet<ILocalSymbol> indices)
        {
            while (operation is IConversionOperation conversion && conversion.IsImplicit) operation = conversion.Operand;
            if (operation is IArrayElementReferenceOperation array && array.Indices.Length == 1 && UsesIndex(array.Indices[0], indices))
            {
                var field = array.ArrayReference as IFieldReferenceOperation;
                if (field != null && field.Instance is IInstanceReferenceOperation receiver && receiver.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance &&
                    design.StorageArrays.Any(a => a.Instance == process.Instance && a.DeclarationKey == ApiSymbols.DeclarationKey(field.Field)) && IndexExpression(array.Indices[0], indices)) return true;
                Error("InvalidIndex", "A loop index must directly address this instance's declared hardware array, through only admitted integral casts.", array, "M15-LOOP"); return false;
            }
            return values.StorageValue(operation) != null;
        }
        private bool ValidateLoopValue(IOperation operation, HashSet<ILocalSymbol> indices)
        {
            if (++valueValidationDepth > 128) { valueValidationDepth--; Error("ResourceLimit", "Loop value grammar exceeds its bounded depth.", operation, "M15-LOOP"); return false; }
            try { return ValidateLoopValueCore(operation, indices); } finally { valueValidationDepth--; }
        }
        private bool ValidateLoopValueCore(IOperation operation, HashSet<ILocalSymbol> indices)
        {
            token.ThrowIfCancellationRequested();
            if (operation.Type?.SpecialType == SpecialType.System_Boolean && operation.ConstantValue.HasValue && operation.ConstantValue.Value is bool) { values.RecordConstantReferences(operation); return true; }
            if (operation is IParenthesizedOperation parenthesized) return ValidateLoopValue(parenthesized.Operand, indices);
            if (operation is IConversionOperation conversion)
            { if (conversion.OperatorMethod == null && conversion.IsImplicit && SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type)) return ValidateLoopValue(conversion.Operand, indices); }
            if (operation is ILocalReferenceOperation local && !indices.Contains(local.Local) && (values.ValueShape(local.Type) != null || local.Local.IsConst && local.Local.ConstantValue is bool)) return true;
            if (operation is ILiteralOperation literal && literal.ConstantValue.Value is bool) return true;
            if (operation is IPropertyReferenceOperation property && api.IsLiteral(property.Property)) return true;
            if (operation is IFieldReferenceOperation member && member.Instance != null && values.ValueShape(member.Instance.Type)?.Definition.Kind == StructuredTypeKind.Bundle) return ValidateLoopValue(member.Instance, indices);
            if (operation is IUnaryOperation unary && unary.OperatorMethod == null && unary.Type.SpecialType == SpecialType.System_Boolean && unary.OperatorKind == UnaryOperatorKind.Not) return ValidateLoopValue(unary.Operand, indices);
            if (operation is IBinaryOperation binary && binary.OperatorMethod == null && binary.Type.SpecialType == SpecialType.System_Boolean &&
                (binary.OperatorKind == BinaryOperatorKind.And || binary.OperatorKind == BinaryOperatorKind.ConditionalAnd || binary.OperatorKind == BinaryOperatorKind.Or || binary.OperatorKind == BinaryOperatorKind.ConditionalOr || binary.OperatorKind == BinaryOperatorKind.ExclusiveOr))
                return ValidateLoopValue(binary.LeftOperand, indices) & ValidateLoopValue(binary.RightOperand, indices);
            if (operation is IObjectCreationOperation creation && values.ValueShape(creation.Type)?.Definition.Kind == StructuredTypeKind.Bundle && creation.Constructor != null && creation.Constructor.IsImplicitlyDeclared && creation.Arguments.Length == 0 && creation.Initializer != null)
            {
                var shape = values.ValueShape(creation.Type); var members = new HashSet<string>(StringComparer.Ordinal); bool valid = true;
                foreach (var initializer in creation.Initializer.Initializers)
                {
                    var assignment = initializer as ISimpleAssignmentOperation; var field = assignment?.Target as IFieldReferenceOperation;
                    var initializedMember = field == null ? null : shape.Definition.BundleMembers.FirstOrDefault(m => m.Name == field.Field.Name);
                    if (initializedMember == null || !members.Add(field.Field.Name) || values.ValueShape(assignment.Value.Type)?.TypeId != initializedMember.TypeId) { Error("InvalidBundleLiteral", "Bundle initializer members/types must be complete and exact.", initializer, "M15-BUNDLE"); valid = false; }
                    else valid &= ValidateLoopValue(assignment.Value, indices);
                }
                if (members.Count != shape.Definition.BundleMembers.Count) { Error("InvalidBundleLiteral", "Bundle literals require every member exactly once.", creation, "M15-BUNDLE"); valid = false; }
                return valid;
            }
            if (operation is IInvocationOperation call && api.IsIntrinsic(call.TargetMethod))
            {
                var args = call.Arguments.OrderBy(a => a.Parameter.Ordinal).Select(a => a.Value).ToArray(); var name = call.TargetMethod.Name;
                if (name == "Read" || name == "Q") return ValidateHandleShape(args[0], indices);
                if (name == "Enum")
                { var field = args[0] as IFieldReferenceOperation; var shape = values.ValueShape(call.Type); if (field != null && field.Field.ContainingType.TypeKind == TypeKind.Enum && shape != null && shape.Definition.EnumMembers.Any(m => m.Key == ApiSymbols.DeclarationKey(field.Field))) return true; }
                else if (name == "U" || name == "S" || name == "Bits" || name == "SignedBits" || options.IsM31 && (name == "BinaryBits" || name == "StdLogicVector"))
                {
                    if (args[0].ConstantValue.HasValue)
                    {
                        var shape = values.ValueShape(call.Type); var constant = args[0].ConstantValue.Value;
                        if (shape != null)
                        {
                            if (name == "Bits" || name == "SignedBits" || name == "BinaryBits" || name == "StdLogicVector")
                            { var text = constant as string; if (ResolvedLogicTypes.IsLiteral(shape.PackedType, text)) return true; }
                            else
                            { var number = constant is char character ? (BigInteger?)(int)character : Integral(constant); var bound = BigInteger.One << (shape.PackedType.Signed ? shape.PackedType.Width - 1 : shape.PackedType.Width); if (number.HasValue && number.Value >= (shape.PackedType.Signed ? -bound : BigInteger.Zero) && number.Value < bound) return true; }
                        }
                        Error("InvalidLiteral", "Constant hardware literals remain exactly representable even in zero-iteration bodies.", call, "M15-LOOP"); return false;
                    }
                    if (UsesIndex(args[0], indices) && IndexExpression(args[0], indices)) return true;
                }
                else if (options.IsM31 && api.IsM31Boundary(call.TargetMethod))
                {
                    var target = values.ValueShape(call.Type);
                    return target != null && values.ValidateBoundaryPolicy(call, args, target.PackedType) & ValidateLoopValue(args[0], indices);
                }
                else if (!call.TargetMethod.ReturnsVoid)
                {
                    if (options.IsM31 && !new[] { "Not", "And", "Or", "Xor", "ExactEqual", "Mux", "Is0", "Is1", "IsX", "IsZ" }.Contains(name, StringComparer.Ordinal) &&
                        (ResolvedLogicTypes.IsNewDomain(values.ValueShape(call.Type)?.PackedType.Domain ?? IrDomain.Predicate) || args.Any(a => ResolvedLogicTypes.IsNewDomain(values.ValueShape(a.Type)?.PackedType.Domain ?? IrDomain.Predicate))))
                    { Error("UnsupportedResolutionOperation", "An unselected new-domain operation remains unsupported in every source body, including zero-iteration loops.", call, "M31-OPERATION"); return false; }
                    if (new[] { "Not", "And", "Or", "Xor", "Add", "MultiplyFull", "MultiplyNarrow", "ShiftLeft", "LogicalShiftRight", "ArithmeticShiftRight", "Slice", "Concat", "ZeroExtend", "SignExtend", "Truncate", "AsSigned", "AsUnsigned" }.Contains(name, StringComparer.Ordinal) &&
                        args.Where((argument, index) => !(index > 0 && (name == "Slice" || call.TargetMethod.Parameters[index].Type.SpecialType == SpecialType.System_Int32))).Any(argument => values.ValueShape(argument.Type)?.Definition.Kind != StructuredTypeKind.Scalar))
                    { Error("UnsupportedType", "Numeric/bitwise intrinsics cannot act as enum or bundle casts.", call, "M15-LOOP"); return false; }
                    if (name == "MultiplyFull" || name == "MultiplyNarrow")
                    {
                        var a = values.ValueShape(args[0].Type); var b = values.ValueShape(args[1].Type); var target = values.ValueShape(call.Type);
                        if (a == null || b == null || target == null || (name == "MultiplyFull" ? target.PackedType.Width != (long)a.PackedType.Width + b.PackedType.Width : target.PackedType.Width >= (long)a.PackedType.Width + b.PackedType.Width))
                        { Error("InvalidWidth", "Explicit product width remains exact in every admitted source body.", call, "M15-LOOP"); return false; }
                    }
                    bool valid = true; int operands = name == "Slice" ? 1 : args.Length;
                    for (int i = 0; i < operands; i++)
                    {
                        if (i == 1 && (name == "ShiftLeft" || name == "LogicalShiftRight" || name == "ArithmeticShiftRight") && call.TargetMethod.Parameters[1].Type.SpecialType == SpecialType.System_Int32)
                        { if (!args[i].ConstantValue.HasValue && !IndexExpression(args[i], indices)) { Error("InvalidLiteral", "Shift count is not constant or an active direct loop index.", args[i], "M15-LOOP"); valid = false; } }
                        else valid &= ValidateLoopValue(args[i], indices);
                    }
                    if (name == "Slice") foreach (var bound in args.Skip(1)) if (!bound.ConstantValue.HasValue && !IndexExpression(bound, indices)) { Error("InvalidSlice", "Slice bounds must remain compiler constants after index substitution.", bound, "M15-LOOP"); valid = false; }
                    return valid;
                }
            }
            Error("HostOperation", "Even zero-iteration loop bodies must use the admitted pure hardware value grammar.", operation, "M15-LOOP"); return false;
        }
        private bool IndexExpression(IOperation operation, HashSet<ILocalSymbol> indices)
        {
            int depth = 0;
            while (operation is IParenthesizedOperation || operation is IConversionOperation)
            {
                token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(process.Source);
                if (++depth > 128) { Error("ResourceLimit", "Index conversion grammar exceeds its bounded depth.", operation, "M15-LOOP"); return false; }
                if (operation is IParenthesizedOperation parenthesized) { operation = parenthesized.Operand; continue; }
                var conversion = (IConversionOperation)operation;
                if (conversion.OperatorMethod != null || !new[] { SpecialType.System_SByte, SpecialType.System_Byte, SpecialType.System_Int16, SpecialType.System_UInt16, SpecialType.System_Int32, SpecialType.System_UInt32, SpecialType.System_Int64, SpecialType.System_UInt64, SpecialType.System_Char }.Contains(conversion.Type.SpecialType)) return false;
                operation = conversion.Operand;
            }
            return operation is ILocalReferenceOperation local && indices.Contains(local.Local);
        }
        private bool UsesIndex(IOperation operation, HashSet<ILocalSymbol> indices)
        {
            options.ProductionBudget.Reserve(process.Source);
            var work = new Stack<IOperation>(); work.Push(operation);
            while (work.Count != 0) { token.ThrowIfCancellationRequested(); var current = work.Pop(); if (current is ILocalReferenceOperation local && indices.Contains(local.Local)) return true; foreach (var child in current.ChildOperations) { options.ProductionBudget.Reserve(process.Source); work.Push(child); } }
            return false;
        }
        private static BigInteger? Integral(object value)
        { if (value is sbyte || value is byte || value is short || value is ushort || value is int || value is uint || value is long || value is ulong) return BigInteger.Parse(Convert.ToString(value, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture); return null; }
        private IReadOnlyList<IrStatement> ExpandLoop(IForLoopOperation loop, string role, int depth)
        {
            if (options.IsM17 && values.LoopContexts.Count == 0 && TryCompactLoop(loop, role, out var compact)) return compact;
            if (!ValidateLoop(loop, 1, new HashSet<ILocalSymbol>(values.IndexValues.Keys, SymbolEqualityComparer.Default))) return Array.Empty<IrStatement>();
            var plan = LoopPlan(loop); if (plan == null) return Array.Empty<IrStatement>(); var result = new List<IrStatement>();
            for (int ordinal = 0; ordinal < plan.Count; ordinal++)
            {
                token.ThrowIfCancellationRequested(); int index = checked((int)((long)plan.Start + (long)ordinal * plan.Step));
                var parent = values.LoopContexts.Count == 0 ? values.BaseContexts.LastOrDefault() : values.LoopContexts[values.LoopContexts.Count - 1].Id;
                // Charge even duplicate attempts before the immutable constructor
                // copies the complete binding list into a transient context.
                options.ProductionBudget.Reserve(plan.Source, 1 + plan.Bindings.Count);
                var context = new StructuredOriginContext(StructuredIdentity.Context(plan.Id, parent, index), plan.Id, parent, index, bindingIds: plan.Bindings);
                if (!loopContexts.ContainsKey(context.Id)) { options.ProductionBudget.Reserve(plan.Source); loopContexts.Add(context.Id, context); }
                values.LoopContexts.Add(context); values.IndexValues[plan.Index] = index;
                try { result.AddRange(Sequence(Snapshot(Flatten(loop.Body)), role + "/index/" + index.ToString(CultureInfo.InvariantCulture), depth + 1)); }
                finally { values.IndexValues.Remove(plan.Index); values.LoopContexts.RemoveAt(values.LoopContexts.Count - 1); }
            }
            return result;
        }
    }
}
