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
    public static class ExpressionLowerer
    {
        public static ExpressionLoweringResult Lower(CSharpCompilation compilation, string rootMetadataName, string processId,
            ExpressionSyntax expression, ElaborationOptions options = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            try { return LowerCore(compilation, rootMetadataName, processId, expression, (options ?? new ElaborationOptions()).ForAnalysis(), cancellationToken); }
            catch (StructuredProductionLimitException error) { return new ExpressionLoweringResult(null, new[] { error.Finding }); }
        }
        private static ExpressionLoweringResult LowerCore(CSharpCompilation compilation, string rootMetadataName, string processId,
            ExpressionSyntax expression, ElaborationOptions configuration, CancellationToken cancellationToken)
        {
            var discovery = SymbolElaborator.ElaborateInAnalysis(compilation, rootMetadataName, configuration, cancellationToken);
            if (!discovery.Success) return new ExpressionLoweringResult(null, discovery.Findings.Select(f => WithRule(f, compilation, configuration)));
            var process = discovery.Design.Processes.FirstOrDefault(p => p.Id == processId);
            if (process == null) return new ExpressionLoweringResult(null, new[] { new FrontendFinding("InvalidProcess", "Expression requires a current declared process.", null, ruleId: "M01-STATE-LOCAL") });
            var worker = new ExpressionBinding(compilation, discovery.Design, process, configuration, cancellationToken);
            return worker.Run(expression);
        }

        internal static FrontendFinding WithRule(FrontendFinding finding, CSharpCompilation compilation, ElaborationOptions options)
        {
            if (finding.RuleId != null) return finding;
            string rule = finding.Code == "InvalidWidth" || finding.Code == "UnsupportedType" ? "M01-VEC-TYPE" : "M01-REJ-HOST";
            if (finding.Source != null && finding.Code == "CSharpCompilation")
            {
                var tree = compilation.SyntaxTrees.FirstOrDefault(t => ExpressionBinding.Path(t.FilePath, options.SourceRoot) == finding.Source.Path);
                if (tree != null)
                {
                    var node = tree.GetRoot().FindNode(new Microsoft.CodeAnalysis.Text.TextSpan(finding.Source.Start, finding.Source.Length), getInnermostNodeForTie: true);
                    var invocation = node.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault();
                    var symbols = invocation == null ? default(SymbolInfo) : compilation.GetSemanticModel(tree).GetSymbolInfo(invocation);
                    var api = ApiSymbols.Create(compilation, options.Profile);
                    var method = invocation == null ? null : symbols.Symbol as IMethodSymbol ?? symbols.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault(m => api != null && api.IsIntrinsic(m));
                    bool insideArgument = node.AncestorsAndSelf().TakeWhile(n => !(n is InvocationExpressionSyntax)).Any(n => n is ArgumentSyntax);
                    bool literalArgument = insideArgument && api != null && method != null && api.IsIntrinsic(method) && new[] { "U", "S", "Bits", "SignedBits" }.Contains(method.Name, StringComparer.Ordinal) && finding.CompilerDiagnostic != "CS0118";
                    var binary = node.AncestorsAndSelf().OfType<BinaryExpressionSyntax>().FirstOrDefault();
                    if (binary != null) rule = binary.IsKind(SyntaxKind.LeftShiftExpression) || binary.IsKind(SyntaxKind.RightShiftExpression) || binary.IsKind(SyntaxKind.UnsignedRightShiftExpression) ? "M01-REJ-SHIFT" : "M01-REJ-ARITH";
                    else if (literalArgument) rule = "M01-VAL-LITERAL";
                    else if (node.AncestorsAndSelf().OfType<PrefixUnaryExpressionSyntax>().Any()) rule = "M01-REJ-ARITH";
                    else if (node.AncestorsAndSelf().OfType<AttributeSyntax>().Any()) rule = "M01-VEC-TYPE";
                    else if (node.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().Any()) rule = "M01-VEC-TYPE";
                }
            }
            return new FrontendFinding(finding.Code, finding.Message, finding.Source, finding.CompilerDiagnostic, rule, finding.AdditionalSources);
        }
    }

    // Ephemeral semantic context, reused by process lowering later; no user code is evaluated.
    internal sealed partial class ExpressionBinding
    {
        private readonly CSharpCompilation compilation;
        private readonly ElaboratedDesign design;
        private readonly ElaboratedProcess process;
        private readonly ElaborationOptions options;
        private readonly CancellationToken token;
        private readonly ApiSymbols api;
        private readonly List<IrExpression> nodes = new List<IrExpression>();
        private readonly List<StructuredDeclaredTypeBinding> typeBindings = new List<StructuredDeclaredTypeBinding>();
        private readonly List<FrontendFinding> findings = new List<FrontendFinding>();
        private readonly HashSet<string> nodeIds = new HashSet<string>(StringComparer.Ordinal);
        private SyntaxNode body;
        private SyntaxNode valueRoot;
        private string valueRole;
        internal IReadOnlyList<IrExpression> Nodes => nodes;
        private readonly List<ResolvedLogicBoundary> boundaries = new List<ResolvedLogicBoundary>();
        internal IReadOnlyList<ResolvedLogicBoundary> Boundaries => boundaries;
        internal IReadOnlyList<StructuredDeclaredTypeBinding> TypeBindings => typeBindings;
        internal IReadOnlyList<FrontendFinding> Findings => findings;
        internal void BeginValue(IOperation operation, string role) { valueRoot = operation.Syntax; valueRole = role; }

        internal ExpressionBinding(CSharpCompilation compilation, ElaboratedDesign design, ElaboratedProcess process, ElaborationOptions options, CancellationToken token)
        {
            this.compilation = compilation; this.design = design; this.process = process; this.options = options; this.token = token; api = ApiSymbols.Create(compilation, options.Profile);
            var tree = compilation.SyntaxTrees.Single(t => Path(t.FilePath, options.SourceRoot) == process.Body.Path);
            body = tree.GetRoot(token).FindNode(new Microsoft.CodeAnalysis.Text.TextSpan(process.Body.Start, process.Body.Length), getInnermostNodeForTie: true);
        }

        internal ExpressionLoweringResult Run(ExpressionSyntax syntax)
        {
            token.ThrowIfCancellationRequested();
            if (syntax == null || !compilation.SyntaxTrees.Contains(syntax.SyntaxTree) || Path(syntax.SyntaxTree.FilePath, options.SourceRoot) != process.Body.Path ||
                syntax.SpanStart < process.Body.Start || syntax.Span.End > (long)process.Body.Start + process.Body.Length)
                return new ExpressionLoweringResult(null, new[] { new FrontendFinding("InvalidSource", "Expression must belong to this current process body.", process.Source, ruleId: "M01-BND-HOST") });
            body = syntax.SyntaxTree.GetRoot(token).FindNode(new Microsoft.CodeAnalysis.Text.TextSpan(process.Body.Start, process.Body.Length), getInnermostNodeForTie: true);
            var semantic = compilation.GetSemanticModel(syntax.SyntaxTree);
            ExpressionSyntax boundSyntax = syntax;
            while (boundSyntax is CheckedExpressionSyntax || boundSyntax is ParenthesizedExpressionSyntax)
                boundSyntax = boundSyntax is CheckedExpressionSyntax checkedExpression ? checkedExpression.Expression : ((ParenthesizedExpressionSyntax)boundSyntax).Expression;
            var root = Lower(semantic.GetOperation(boundSyntax, token), 0);
            if (root != null && findings.Count == 0)
            {
                var context = Context(design, nodes, boundaries);
                foreach (var finding in IrVerifier.VerifyExpressions(context, design.Sources.ToDictionary(f => f.Path, StringComparer.Ordinal), token))
                {
                    var node = nodes.FirstOrDefault(n => n.Id == finding.Element);
                    findings.Add(new FrontendFinding(finding.Code, finding.Message, finding.Source, ruleId: node == null ? "M01-VEC-TYPE" : IrRules.For(node)));
                }
            }
            token.ThrowIfCancellationRequested();
            return new ExpressionLoweringResult(root != null && findings.Count == 0 ? new TypedExpressionGraph(design, process.Id, root.Id, nodes, boundaries) : null, findings);
        }

        internal static HardwareModel Context(ElaboratedDesign design, IEnumerable<IrExpression> expressions, IEnumerable<ResolvedLogicBoundary> boundaries = null)
        {
            var headers = design.Processes.Select(p => new IrProcess(p.Instance, p.Key, p.Source, p.Kind,
                p.Kind == IrProcessKind.Clocked ? IrTrigger.ExactZeroToOne : IrTrigger.None, p.Clock,
                p.Locals.Where(l => l.HardwareType != null).Select(l => new IrLocal(p.Instance, l.Key, l.Source, l.HardwareType, l.Id))));
            return new HardwareModel(design.Root, design.Sources, design.Instances, design.Storage, expressions, headers, design.Connections,
                profile: design.Profile == IrProfile.AsyncRegisterReset.Id ? IrProfile.AsyncRegisterReset : design.Profile == IrProfile.M31.Id ? IrProfile.M31 : design.Profile == IrProfile.M30.Id ? IrProfile.M30 : design.Profile == IrProfile.M17.Id ? IrProfile.M17 : design.Profile == IrProfile.M16.Id ? IrProfile.M16 : design.Profile == IrProfile.M15.Id ? IrProfile.M15 : IrProfile.Current, id: null, metadata: null, memoryMetadata: null, registerMetadata: null, clockMetadata: design.ClockMetadata, resolutionMetadata: design.Profile == IrProfile.M31.Id ? new ResolvedLogicModelMetadata(null, null, boundaries) : null);
        }

        internal IrExpression Lower(IOperation operation, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (operation == null) return Fail("InvalidExpression", "Expression could not be bound.", body, "M01-VEC-TYPE");
            if (depth > 128 || nodes.Count >= 100000) return Fail("ResourceLimit", "Expression exceeds the prototype depth/node budget.", operation.Syntax, "M01-BND-HOST");
            if (operation is IParenthesizedOperation parentheses) return Lower(parentheses.Operand, depth + 1);
            if (operation is IConversionOperation conversion)
            {
                if (conversion.OperatorMethod != null || !conversion.IsImplicit || !SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type))
                    return Fail("ImplicitConversion", "Hardware values require explicit supported conversion intrinsics.", operation.Syntax, "M01-VEC-TYPE");
                return Lower(conversion.Operand, depth + 1);
            }
            if (options.UsesMemoryCore && TryM16Literal(operation, out var memoryLiteral)) return memoryLiteral;
            if (options.UsesM15Core && TryM15Scalar(operation, depth, out var expanded)) return expanded;
            if (operation is IPropertyReferenceOperation property && api.IsLiteral(property.Property))
            {
                var bits = property.Property.Name == "Zero" ? "0" : property.Property.Name == "One" ? "1" : property.Property.Name == "Dash" ? "-" : property.Property.Name;
                var literalType = api.IsType(property.Property.Type, "Logic2") ? new IrType(1, false, IrDomain.Binary2) : api.IsType(property.Property.Type, "StdLogic9") ? new IrType(1, false, IrDomain.StdLogic9) : IrType.Logic;
                return Emit(operation, IrOp.Literal, literalType, bits: bits);
            }
            if (operation is ILocalReferenceOperation local)
            {
                if (local.Local.IsConst && local.Local.ConstantValue is bool boolean) return Emit(operation, IrOp.Literal, IrType.Boolean, bits: boolean ? "1" : "0");
                var declaration = local.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token);
                var item = declaration == null ? null : process.Locals.FirstOrDefault(l => l.Source.Start == declaration.SpanStart && l.Source.Path == Path(declaration.SyntaxTree.FilePath, options.SourceRoot));
                if (item?.HardwareType == null) return Fail("UnsupportedLocal", "A hardware expression cannot inherit a host local's implicit numeric type.", operation.Syntax, "M01-STATE-LOCAL");
                return Emit(operation, IrOp.Local, item.HardwareType, target: item.Id);
            }
            if (operation is ILiteralOperation literal && literal.ConstantValue.HasValue && literal.ConstantValue.Value is bool value)
                return Emit(operation, IrOp.Literal, IrType.Boolean, bits: value ? "1" : "0");
            if (operation is IUnaryOperation unary && unary.Type.SpecialType == SpecialType.System_Boolean && unary.OperatorMethod == null && unary.OperatorKind == UnaryOperatorKind.Not)
            {
                var operand = Lower(unary.Operand, depth + 1);
                return operand == null ? null : Emit(operation, IrOp.Not, IrType.Boolean, new[] { operand.Id });
            }
            if (operation is IBinaryOperation binary && binary.Type.SpecialType == SpecialType.System_Boolean && binary.OperatorMethod == null)
            {
                IrOp? booleanOp = binary.OperatorKind == BinaryOperatorKind.And || binary.OperatorKind == BinaryOperatorKind.ConditionalAnd ? IrOp.And :
                    binary.OperatorKind == BinaryOperatorKind.Or || binary.OperatorKind == BinaryOperatorKind.ConditionalOr ? IrOp.Or : binary.OperatorKind == BinaryOperatorKind.ExclusiveOr ? IrOp.Xor : (IrOp?)null;
                if (booleanOp != null)
                {
                    var left = Lower(binary.LeftOperand, depth + 1); var right = Lower(binary.RightOperand, depth + 1);
                    return left == null || right == null ? null : Emit(operation, booleanOp.Value, IrType.Boolean, new[] { left.Id, right.Id });
                }
            }
            if (api.TryValueOperator(operation, out var valueOp, out var valueOperator))
            {
                var resultType = Type(valueOperator.ReturnType, operation.Syntax);
                if (resultType == null) return null;
                var operands = operation is IBinaryOperation valueBinary
                    ? new[] { valueBinary.LeftOperand, valueBinary.RightOperand }
                    : new[] { ((IUnaryOperation)operation).Operand };
                return LowerOperation(operation, operands, valueOp, resultType, depth);
            }
            if (operation is IDefaultValueOperation) return Fail("DefaultHardwareValue", "CLR default values do not denote hardware zero or initialization.", operation.Syntax, "M01-STATE-INIT");
            if (!(operation is IInvocationOperation call) || !api.IsIntrinsic(call.TargetMethod))
                return Fail(operation.Kind == OperationKind.Binary || operation.Kind == OperationKind.Unary ? "UnsupportedArithmetic" : "HostOperation", "Only the selected bound value intrinsics are hardware expressions.", operation.Syntax, "M01-REJ-ARITH");

            var method = call.TargetMethod;
            var args = call.Arguments.OrderBy(a => a.Parameter.Ordinal).Select(a => a.Value).ToArray();
            var type = Type(method.ReturnType, operation.Syntax);
            if (type == null) return null;
            if (method.Name == "U" || method.Name == "S" || method.Name == "Bits" || method.Name == "SignedBits" || method.Name == "BinaryBits" || method.Name == "StdLogicVector")
            {
                var constant = method.Name == "U" && TryRegisterContractWord(args[0], out var word)
                    ? new Optional<object>(word) : Constant(args[0]);
                if (!constant.HasValue) return Fail("InvalidLiteral", "Literal input must be compiler constant data.", args[0].Syntax, "M01-VAL-LITERAL");
                string bits;
                if (method.Name == "Bits" || method.Name == "SignedBits" || method.Name == "BinaryBits" || method.Name == "StdLogicVector")
                {
                    bits = constant.Value as string;
                    if (type.Domain != IrDomain.StdLogic9 && type.Domain != IrDomain.Binary2 && bits != null && bits.Any(c => "UWLH-".IndexOf(c) >= 0)) return Fail("UnsupportedNineState", "Nine-state literals have no implicit four-state conversion.", args[0].Syntax, "M01-REJ-NINE");
                    string alphabet = type.Domain == IrDomain.Binary2 ? "01" : type.Domain == IrDomain.StdLogic9 ? "UX01ZWLH-" : "01XZ";
                    if (bits == null || bits.Length != type.Width || bits.Any(c => alphabet.IndexOf(c) < 0)) return Fail("InvalidLiteral", "Bit text must have exactly width MSB-first selected-domain states.", args[0].Syntax, "M01-VAL-LITERAL");
                }
                else
                {
                    var number = Integer(constant.Value);
                    if (number == null) return Fail("InvalidLiteral", "Numeric literal requires integral constant data.", args[0].Syntax, "M01-VAL-LITERAL");
                    var bound = BigInteger.One << (type.Signed ? type.Width - 1 : type.Width);
                    if (number.Value < (type.Signed ? -bound : BigInteger.Zero) || number.Value >= bound) return Fail("InvalidLiteral", "Integer is not representable at the declared width/sign.", args[0].Syntax, "M01-VAL-LITERAL");
                    var residue = number.Value < 0 ? number.Value + (BigInteger.One << type.Width) : number.Value;
                    var bytes = residue.ToByteArray(); var states = new char[type.Width];
                    for (int i = 0; i < states.Length; i++) states[states.Length - 1 - i] = i / 8 < bytes.Length && (bytes[i / 8] & (1 << (i % 8))) != 0 ? '1' : '0';
                    bits = new string(states);
                }
                return Emit(operation, IrOp.Literal, type, bits: bits);
            }
            if (method.Name == "Read" || method.Name == "Q")
            {
                var handle = args[0];
                while (handle is IConversionOperation implicitConversion && implicitConversion.IsImplicit) handle = implicitConversion.Operand;
                var field = handle as IFieldReferenceOperation;
                var item = field == null ? null : design.Storage.FirstOrDefault(s => s.Instance == process.Instance && s.Key == ApiSymbols.DeclarationKey(field.Field));
                if (item == null || !(field.Instance is IInstanceReferenceOperation receiver) || receiver.ReferenceKind != InstanceReferenceKind.ContainingTypeInstance)
                    return Fail("InvalidHandle", "Snapshot reads require this instance's declared member.", handle.Syntax, "M01-STATE-WRITE");
                return Emit(operation, method.Name == "Q" ? IrOp.Q : IrOp.Read, type, target: item.Id);
            }
            if (api.IsFixedPointIntrinsic(method)) return LowerFixedPoint(call, args, type, depth);
            if (options.IsM31 && api.IsM31Boundary(method)) return Boundary(call, args, type, depth);
            if (options.IsM31 && !new[] { "Not", "And", "Or", "Xor", "ExactEqual", "Mux" }.Contains(method.Name, StringComparer.Ordinal) && (ResolvedLogicTypes.IsNewDomain(type.Domain) || args.Any(a => a.Type != null && ValueShape(a.Type) != null && ResolvedLogicTypes.IsNewDomain(ValueShape(a.Type).PackedType.Domain))))
                return Fail("UnsupportedResolutionOperation", "This new-domain operation is outside the explicit bitwise/exact-equality/checked-Mux selection.", operation.Syntax, "M31-OPERATION");
            switch (method.Name)
            {
                case "UnsignedLessThan":
                case "SignedLessThan":
                    return LowerOperation(operation, args, IrOp.LessThan, type, depth);
                case "UnsignedGreaterThanOrEqual":
                case "SignedGreaterThanOrEqual":
                    return LowerOperation(operation, args, IrOp.GreaterThanOrEqual, type, depth);
            }
            IrOp op;
            if (!Enum.TryParse(method.Name, out op) || op == IrOp.Literal || op == IrOp.Read || op == IrOp.Q || op == IrOp.Local)
                return Fail("UnsupportedExpression", "Intrinsic is not a value expression in this stage.", operation.Syntax, "M01-VEC-TYPE");
            if (op == IrOp.ShiftLeft || op == IrOp.LogicalShiftRight || op == IrOp.ArithmeticShiftRight)
                return Shift(call, args, op, type, depth);
            return LowerOperation(operation, args, op, type, depth);
        }

        private IrExpression LowerOperation(IOperation operation, IOperation[] args, IrOp op, IrType type, int depth)
        {
            int operandCount = op == IrOp.Slice ? 1 : args.Length;
            var operands = new List<IrExpression>();
            for (int i = 0; i < operandCount; i++) { var operand = Lower(args[i], depth + 1); if (operand == null) return null; operands.Add(operand); }
            int high = 0, low = 0;
            string rule = Rule(op, type);
            if (op == IrOp.MultiplyFull || op == IrOp.MultiplyNarrow)
            {
                var a = operands[0].Type; var b = operands[1].Type;
                if (a.Domain != IrDomain.Bits4 || b.Domain != IrDomain.Bits4 || type.Domain != IrDomain.Bits4 ||
                    a.Signed != b.Signed || type.Signed != a.Signed)
                    return Fail("TypeMismatch", "Multiplication requires same-sign bitvectors and preserves their signedness.", operation.Syntax, rule);
                long full = (long)a.Width + b.Width;
                if (op == IrOp.MultiplyFull ? type.Width != full : type.Width < 1 || type.Width >= full)
                    return Fail("InvalidWidth", op == IrOp.MultiplyFull ?
                        "Full multiplication requires the explicit result width to equal both operand widths added." :
                        "Narrow multiplication requires a positive explicit result width smaller than the full product.", operation.Syntax, rule);
            }
            if (op == IrOp.Slice)
            {
                var h = Constant(args[1]); var l = Constant(args[2]);
                if (!h.HasValue || !l.HasValue || !(h.Value is int hi) || !(l.Value is int lo) || lo < 0 || hi < lo || hi >= operands[0].Type.Width || type.Width != (long)hi - lo + 1)
                    return Fail("InvalidSlice", "Slice bounds must be constant, in range and match the explicit result width.", operation.Syntax, rule);
                high = hi; low = lo;
            }
            if ((op == IrOp.ZeroExtend || op == IrOp.SignExtend || op == IrOp.Truncate) &&
                (op == IrOp.Truncate ? type.Width >= operands[0].Type.Width : type.Width <= operands[0].Type.Width))
                return Fail("InvalidResize", "Resize target must be strictly larger/smaller as declared.", operation.Syntax, rule);
            if (op == IrOp.Concat && type.Width != (long)operands[0].Type.Width + operands[1].Type.Width)
                return Fail("InvalidConcat", "Concat result width must equal both operand widths combined.", operation.Syntax, rule);
            return Emit(operation, op, type, operands.Select(e => e.Id), high: high, low: low);
        }

        private IrExpression LowerFixedPoint(IInvocationOperation call, IOperation[] args, IrType result, int depth)
        {
            const string rule = "FIXED-POINT";
            if (!options.UsesFixedPoint)
                return Fail("FixedPointProfile", "Select the fixed-point-v1 hardware profile for this intrinsic.", call.Syntax, rule);
            IrOp operation;
            switch (call.TargetMethod.Name)
            {
                case "Add": operation = IrOp.FixedAdd; break;
                case "Subtract": operation = IrOp.FixedSubtract; break;
                case "Multiply": operation = IrOp.FixedMultiply; break;
                default: operation = IrOp.FixedConvert; break;
            }
            bool conversion = operation == IrOp.FixedConvert;
            var first = Lower(args[0], depth + 1);
            var second = conversion ? null : Lower(args[1], depth + 1);
            if (first == null || (!conversion && second == null)) return null;
            if (!IrFixedPoint.IsWidth(first.Type.Width) || !IrFixedPoint.IsWidth(result.Width))
                return Fail("FixedPointWidth", FormattableString.Invariant($"Fixed-point words require a width from 2 through {IrFixedPoint.MaximumWidth}."), call.Syntax, rule);
            int fractionIndex = conversion ? 1 : 2;
            if (!(FixedPointConstant(args[fractionIndex]) is int from))
                return Fail("FixedPointConstant", "Fraction must be an integral compiler constant.", args[fractionIndex].Syntax, rule);
            if (!IrFixedPoint.IsFraction(from, first.Type.Width))
                return Fail("FixedPointFraction", "Fraction must be at least zero and smaller than its word width.", args[fractionIndex].Syntax, rule);
            int to = from;
            if (conversion)
            {
                if (!(FixedPointConstant(args[2]) is int destination))
                    return Fail("FixedPointConstant", "Target fraction must be an integral compiler constant.", args[2].Syntax, rule);
                to = destination;
            }
            if (!IrFixedPoint.IsFraction(to, result.Width))
                return Fail("FixedPointFraction", "Target fraction must be smaller than its word width.", args[2].Syntax, rule);
            var round = IrFixedRounding.Exact;
            if (conversion || operation == IrOp.FixedMultiply)
            {
                if (!(FixedPointConstant(args[3]) is int rounding))
                    return Fail("FixedPointConstant", "Rounding mode must be a compiler constant.", args[3].Syntax, rule);
                round = (IrFixedRounding)rounding;
                if (round != IrFixedRounding.TowardZero && round != IrFixedRounding.NearestEven)
                    return Fail("FixedPointMode", "The selected rounding mode is unavailable.", args[3].Syntax, rule);
            }
            int last = args.Length - 1;
            if (!(FixedPointConstant(args[last]) is int overflow))
                return Fail("FixedPointConstant", "Overflow mode must be a compiler constant.", args[last].Syntax, rule);
            if (!Enum.IsDefined(typeof(IrFixedOverflow), overflow))
                return Fail("FixedPointMode", "The selected overflow mode is unavailable.", args[last].Syntax, rule);
            var format = new IrFixedPoint(from, to, round, (IrFixedOverflow)overflow);
            if (!format.IsValid(operation, first.Type, result, second?.Type))
                return Fail("FixedPointFormat", "The bit patterns do not match the declared format.", call.Syntax, rule);
            return Emit(call, operation, result, conversion ? new[] { first.Id } : new[] { first.Id, second.Id }, fixedPoint: format);
        }

        private object FixedPointConstant(IOperation operation)
        {
            var value = Constant(operation);
            return value.HasValue ? value.Value : null;
        }

        private IrExpression Shift(IInvocationOperation call, IOperation[] arguments, IrOp op, IrType type, int depth)
        {
            string rule = Rule(op, type);
            var data = Lower(arguments[0], depth + 1);
            if (data == null) return null;
            if (data.Type.Domain != IrDomain.Bits4 || !data.Type.Equals(type) || op == IrOp.ArithmeticShiftRight && !data.Type.Signed)
                return Fail("TypeMismatch", "Shift data must be a fixed bitvector; arithmetic right shift requires signed data and the result preserves its exact type.", call.Syntax, rule);
            IrExpression count;
            if (call.TargetMethod.Parameters[1].Type.SpecialType == SpecialType.System_Int32)
            {
                var constant = arguments[1].ConstantValue.HasValue ? arguments[1].ConstantValue : Constant(arguments[1]);
                var number = constant.HasValue ? Integer(constant.Value) : null;
                if (!number.HasValue || number.Value < 0 || number.Value > int.MaxValue)
                    return Fail("InvalidLiteral", "An int shift count must be compiler-bound constant data from 0 through Int32.MaxValue.", arguments[1].Syntax, rule);
                // This is a compiler projection of admitted constant data, never runtime CLR integer evaluation.
                uint value = (uint)number.Value;
                var states = new char[32];
                for (int i = 0; i < states.Length; i++) states[31 - i] = (value & (1u << i)) == 0 ? '0' : '1';
                count = Emit(arguments[1], IrOp.Literal, new IrType(32), bits: new string(states), syntheticShiftCount: true);
            }
            else count = Lower(arguments[1], depth + 1);
            if (count == null) return null;
            if (count.Type.Domain != IrDomain.Bits4 || count.Type.Signed)
                return Fail("TypeMismatch", "A hardware shift count must be an unsigned fixed bitvector.", arguments[1].Syntax, rule);
            return Emit(call, op, type, new[] { data.Id, count.Id });
        }

        private bool TryRegisterContractWord(IOperation operation, out ulong value)
        {
            value = 0;
            if (options.RegisterPlan == null || !(operation is ILiteralOperation) ||
                !(operation.ConstantValue.Value is ulong marker) || marker < NativeBankPlan.ContractWordPlaceholder ||
                marker - NativeBankPlan.ContractWordPlaceholder >= 8)
                return false;
            string root = design.Instances.Single(i => i.Instance == design.Root).Key;
            var bank = options.RegisterPlan.Banks.SingleOrDefault(b => b.RootDeclarationKey == root && b.InstancePath == process.Instance &&
                b.SharedContractHashes != null && process.Body.Path == b.DecoderPath &&
                process.Key == b.DefinitionTypeKey + ".__chdl_m17_comb");
            if (bank == null) return false;
            value = bank.ContractWord((int)(marker - NativeBankPlan.ContractWordPlaceholder));
            return true;
        }

        private Optional<object> Constant(IOperation operation)
        {
            token.ThrowIfCancellationRequested();
            if (options.UsesM15Core) return StructuredConstant(operation);
            // The compiler's constant domain contains no user-method execution. Hardware operations are never folded here.
            return compilation.GetSemanticModel(operation.Syntax.SyntaxTree).GetConstantValue(operation.Syntax, token);
        }
        private static BigInteger? Integer(object value)
        {
            if (value is sbyte || value is byte || value is short || value is ushort || value is int || value is uint || value is long || value is ulong)
                return BigInteger.Parse(Convert.ToString(value, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            return null;
        }
        private IrType Type(ITypeSymbol type, SyntaxNode site)
        {
            if (options.UsesM15Core)
            {
                var shape = ValueShape(type);
                if (shape != null) return shape.PackedType;
            }
            if (api.IsType(type, "Logic4")) return IrType.Logic;
            if (type.SpecialType == SpecialType.System_Boolean) return IrType.Boolean;
            if (type is INamedTypeSymbol named && (api.IsType(type, "Bits`1") || api.IsType(type, "SignedBits`1")))
            {
                var widthType = named.TypeArguments[0];
                int? width = null;
                if (widthType is ITypeParameterSymbol parameter) width = design.Widths.FirstOrDefault(w => w.Instance == process.Instance && w.ParameterKey == ApiSymbols.DeclarationKey(parameter))?.Width;
                else if (api.Attribute(widthType, "BitWidthAttribute")?.ConstructorArguments.FirstOrDefault().Value is int bits) width = bits;
                if (width > 0 && width <= 1048576) return new IrType(width.Value, api.IsType(type, "SignedBits`1"));
            }
            Fail("UnsupportedType", "Expression needs an explicit trusted hardware type and constant width.", site, "M01-VEC-TYPE"); return null;
        }

        private IrExpression Emit(IOperation operation, IrOp op, IrType type, IEnumerable<string> arguments = null, string target = null, string bits = null, int high = 0, int low = 0, bool syntheticShiftCount = false, IrFixedPoint fixedPoint = null)
        {
            var source = Source(operation.Syntax);
            options.ProductionBudget?.Reserve(source);
            string key = process.Key + "/expr/" + Role(operation.Syntax) + LoopSuffix;
            options.ProductionBudget?.Text(source, key, target, bits);
            var node = new IrExpression(process.Instance, key, source, process.Id, op, type, arguments, target, bits, high, low, null, null, fixedPoint);
            if (!nodeIds.Add(node.Id)) return Fail("InvalidIdentity", "Expression role must be unique in its process.", operation.Syntax, Rule(op, type));
            if (options.UsesM15Core)
            {
                options.ProductionBudget.Reserve(source);
                var countType = syntheticShiftCount ? compilation.GetSpecialType(SpecialType.System_UInt32) : null;
                var binding = syntheticShiftCount ? new StructuredDeclaredTypeBinding(node.Id, ApiSymbols.TypeKey(countType), type,
                    trustedApiIdentity: StructuredTypeFacts.MetadataIdentity(countType)) :
                    StructuredTypeFacts.ForElement(node.Id, operation.Type, type, process.Instance, design.Widths, api, compilation, options, token, design.MemoryMetadata?.DepthBindings);
                options.ProductionBudget.Text(source, binding.DeclarationKey, binding.TrustedApiIdentity);
                foreach (var argument in binding.ClosedTypeArguments) options.ProductionBudget.Text(source, argument);
                typeBindings.Add(binding);
            }
            nodes.Add(node); RecordLoopOrigin(node); return node;
        }
        internal string Role(SyntaxNode syntax)
        {
            var roles = new Stack<int>();
            var anchor = valueRoot ?? body;
            for (var current = syntax; !Same(current, anchor) && current.Parent != null; current = current.Parent)
                roles.Push(current.Parent.ChildNodes().TakeWhile(child => !Same(child, current)).Count());
            return (valueRole == null ? "" : valueRole + "/") + (roles.Count == 0 ? "root" : string.Join(".", roles.Select(n => n.ToString(CultureInfo.InvariantCulture))));
        }
        internal IrSource Source(SyntaxNode syntax)
        {
            var path = Path(syntax.SyntaxTree.FilePath, options.SourceRoot);
            var file = design.Sources.Single(f => f.Path == path);
            var source = new IrSource(path, file.Hash, syntax.SpanStart, syntax.Span.Length, process.Key);
            options.ProductionBudget?.Reserve(source);
            options.ProductionBudget?.Text(source, source.Path, source.Hash, source.Declaration);
            return source;
        }
        private IrExpression Fail(string code, string message, SyntaxNode syntax, string rule)
        { findings.Add(new FrontendFinding(code, message, syntax == null ? process.Source : Source(syntax), ruleId: rule)); return null; }
        private static string Rule(IrOp op, IrType type) => IrRules.For(op, type);
        private static bool Same(SyntaxNode a, SyntaxNode b) => a.RawKind == b.RawKind && a.Span == b.Span;
        internal static string Path(string path, string root)
        {
            try { return SourcePaths.Relative(path, root); }
            catch (ArgumentException) { return path.Replace('\\', '/'); }
        }
    }
}
