using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpHDL.Compiler
{
    internal sealed partial class ExpressionBinding
    {
        internal static string IntegerImage(BigInteger residue, int width)
        {
            var bytes = residue.ToByteArray();
            var states = new char[width];
            for (int bit = 0; bit < width; bit++)
                states[width - 1 - bit] = bit / 8 < bytes.Length && (bytes[bit / 8] & (1 << (bit % 8))) != 0 ? '1' : '0';
            return new string(states);
        }
    }

    internal sealed partial class BodyBinding
    {
        // Even a single accumulator update needs a read, a term, an addition,
        // a statement and iteration provenance in the expanded representation.
        private const int CompactThreshold = MaximumExpandedIterations / 4;

        private bool TryCompactLoop(IForLoopOperation root, string role, out IReadOnlyList<IrStatement> statements)
        {
            statements = Array.Empty<IrStatement>();
            var syntax = new List<IForLoopOperation>();
            IOperation body = root;
            while (body is IForLoopOperation loop)
            {
                token.ThrowIfCancellationRequested();
                syntax.Add(loop);
                if (syntax.Count > 64) return false;
                body = OneLoopStatement(loop.Body);
            }
            var assignment = body as ISimpleAssignmentOperation;
            var target = assignment?.Target as ILocalReferenceOperation;
            if (target == null ||
                !values.LocalValues.TryGetValue(target.Local, out var group) || group.Shape.Definition.Kind != StructuredTypeKind.Scalar ||
                group.Shape.PackedType.Domain != IrDomain.Bits4 || !Addition(ValueOperand(assignment.Value), out _, out _)) return false;

            var plans = new List<StructuredLoopPlan>(syntax.Count);
            long iterations = 1;
            foreach (var loop in syntax)
            {
                var plan = LoopPlan(loop, StructuredConstructEvaluation.MaximumCompactIterations);
                if (plan == null) return true;
                plans.Add(plan);
                iterations *= plan.Count;
                if (iterations > StructuredConstructEvaluation.MaximumCompactIterations)
                {
                    Error("ResourceLimit", "Nested compact loop product exceeds its finite range.", root, "M15-LOOP");
                    return true;
                }
            }
            if (iterations < CompactThreshold) return false;

            var type = group.Shape.PackedType;
            var bound = BigInteger.One << (type.Signed ? type.Width - 1 : type.Width);
            var minimum = type.Signed ? -bound : BigInteger.Zero;
            int reads = 0;
            var sum = AccumulatorTotal(assignment.Value, target.Local, plans, iterations, minimum, bound - 1, ref reads);
            if (sum == null || reads != 1) return false;
            var indices = new HashSet<ILocalSymbol>(plans.Select(plan => plan.Index), SymbolEqualityComparer.Default);
            if (!ValidateLoopValue(assignment.Value, indices)) return true;

            values.RecordConstantReferences(assignment.Value);
            var modulus = BigInteger.One << type.Width;
            BigInteger residue = sum.Value % modulus;
            if (residue.Sign < 0) residue += modulus;
            var leaf = group.Shape.Leaves.Single();
            string local = group.Leaves[leaf.MemberPath].Id;
            var parent = values.BaseContexts.LastOrDefault();
            try
            {
                foreach (var plan in plans) parent = EnterCompactRange(plan, parent);
                values.BeginValue(assignment.Value, role + "/compact");
                var read = values.EmitLeaf(target, IrOp.Local, leaf, target: local, suffix: "compact-seed");
                var increment = values.EmitLeaf(assignment.Value, IrOp.Literal, leaf,
                    bits: ExpressionBinding.IntegerImage(residue, type.Width), suffix: "compact-total");
                // Keep one actual Add even for a zero residue. The original
                // nonempty loop turns an unknown input into an all-X result.
                var next = values.EmitLeaf(assignment.Value, IrOp.Add, leaf, new[] { read.Id, increment.Id }, suffix: "compact-add");
                statements = new[] { Statement(assignment, role + "/compact", IrStatementKind.AssignLocal, next, local) };
                return true;
            }
            finally { values.LoopContexts.Clear(); }
        }

        private string EnterCompactRange(StructuredLoopPlan plan, string parent)
        {
            token.ThrowIfCancellationRequested();
            options.ProductionBudget.Reserve(plan.Source, 3 + plan.Bindings.Count);
            var owner = design.Instances.Single(instance => instance.Instance == process.Instance).Id;
            loopDefinitions.Add(plan.Id, new StructuredConstruct(plan.Id, owner, plan.Key, StructuredConstructKind.ProcessLoop, "loop_" + plan.Index.Name, plan.Source));
            loopEvaluations.Add(plan.Id, new StructuredConstructEvaluation(plan.Id, plan.Start, plan.Count, plan.Step, plan.End,
                condition: null, selectedBranch: null, indices: null, bindingIds: plan.Bindings, compact: true));
            values.LoopKeys.Add(plan.Id, plan.Key.Substring(process.Key.Length).TrimStart('/'));
            const string branch = StructuredConstructEvaluation.CompactContextBranch;
            var context = new StructuredOriginContext(StructuredIdentity.Context(plan.Id, parent, null, branch), plan.Id, parent,
                selectedBranch: branch, bindingIds: plan.Bindings);
            loopContexts.Add(context.Id, context);
            values.LoopContexts.Add(context);
            return context.Id;
        }

        private BigInteger? AccumulatorTotal(IOperation value, ILocalSymbol target, IReadOnlyList<StructuredLoopPlan> plans,
            long iterations, BigInteger minimum, BigInteger maximum, ref int reads, int depth = 0)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 64) return null;
            value = ValueOperand(value);
            if (value is ILocalReferenceOperation local && SymbolEqualityComparer.Default.Equals(local.Local, target))
            {
                reads++;
                return BigInteger.Zero;
            }
            if (Addition(value, out var left, out var right))
            {
                var first = AccumulatorTotal(left, target, plans, iterations, minimum, maximum, ref reads, depth + 1);
                return first.HasValue ? first + AccumulatorTotal(right, target, plans, iterations, minimum, maximum, ref reads, depth + 1) : null;
            }
            var literal = value as IInvocationOperation;
            if (literal == null || !api.IsIntrinsic(literal.TargetMethod) || literal.Arguments.Length != 1 ||
                literal.TargetMethod.Name != (minimum.Sign < 0 ? "S" : "U")) return null;
            var term = IntegralTerm(literal.Arguments[0].Value, plans, iterations, depth + 1);
            return term.HasValue && term.Value.Min >= minimum && term.Value.Max <= maximum ? (BigInteger?)term.Value.Sum : null;
        }

        private (BigInteger Min, BigInteger Max, BigInteger Sum)? IntegralTerm(IOperation value, IReadOnlyList<StructuredLoopPlan> plans,
            long iterations, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 64) return null;
            if (value.ConstantValue.HasValue && Integral(value.ConstantValue.Value) is BigInteger constant)
                return (constant, constant, constant * iterations);
            if (value is IParenthesizedOperation group) return IntegralTerm(group.Operand, plans, iterations, depth + 1);
            if (value is ILocalReferenceOperation local)
            {
                var plan = plans.FirstOrDefault(range => SymbolEqualityComparer.Default.Equals(range.Index, local.Local));
                if (plan == null) return null;
                long first = plan.Start, last = first + (long)(plan.Count - 1) * plan.Step;
                BigInteger sum = (BigInteger)(first + last) * plan.Count / 2 * (iterations / plan.Count);
                return (Math.Min(first, last), Math.Max(first, last), sum);
            }
            if (value is IConversionOperation conversion && conversion.OperatorMethod == null)
            {
                var operand = IntegralTerm(conversion.Operand, plans, iterations, depth + 1);
                var bounds = IntegralBounds(conversion.Type.SpecialType);
                if (operand.HasValue && bounds.HasValue && operand.Value.Min >= bounds.Value.Min && operand.Value.Max <= bounds.Value.Max)
                    return operand;
            }
            return null;
        }

        private bool Addition(IOperation value, out IOperation left, out IOperation right)
        {
            left = right = null;
            if (value is IInvocationOperation call && call.TargetMethod.Name == "Add" && call.Arguments.Length == 2 &&
                api.IsIntrinsic(call.TargetMethod) && !api.IsFixedPointIntrinsic(call.TargetMethod))
            {
                var arguments = call.Arguments.OrderBy(argument => argument.Parameter.Ordinal).ToArray();
                left = arguments[0].Value;
                right = arguments[1].Value;
                return true;
            }
            return false;
        }

        private static IOperation OneLoopStatement(IOperation body)
        {
            while (body is IBlockOperation block)
            {
                if (block.Operations.Length != 1) return null;
                body = block.Operations[0];
            }
            return body is IExpressionStatementOperation expression ? expression.Operation : body;
        }

        private static IOperation ValueOperand(IOperation value)
        {
            while (value is IParenthesizedOperation parenthesized) value = parenthesized.Operand;
            return value;
        }

        private static (BigInteger Min, BigInteger Max)? IntegralBounds(SpecialType type)
        {
            switch (type)
            {
                case SpecialType.System_SByte: return (sbyte.MinValue, sbyte.MaxValue);
                case SpecialType.System_Byte: return (byte.MinValue, byte.MaxValue);
                case SpecialType.System_Int16: return (short.MinValue, short.MaxValue);
                case SpecialType.System_UInt16:
                case SpecialType.System_Char: return (ushort.MinValue, ushort.MaxValue);
                case SpecialType.System_Int32: return (int.MinValue, int.MaxValue);
                case SpecialType.System_UInt32: return (uint.MinValue, uint.MaxValue);
                case SpecialType.System_Int64: return (long.MinValue, long.MaxValue);
                case SpecialType.System_UInt64: return (ulong.MinValue, ulong.MaxValue);
                default: return null;
            }
        }
    }
}
