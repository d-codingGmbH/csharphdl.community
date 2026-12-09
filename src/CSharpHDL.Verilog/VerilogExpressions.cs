using System.Diagnostics;
using System.Globalization;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

/// <summary>A trusted emitter's typed SSA local binding, never a serialized expression or callback.</summary>
public sealed class VerilogLocalBinding
{
    public VerilogLocalBinding(IrType type, string symbol)
    {
        ArgumentNullException.ThrowIfNull(type); ArgumentNullException.ThrowIfNull(symbol);
        if (symbol.Length is < 3 or > 128 || !(symbol.StartsWith("l_",StringComparison.Ordinal) || symbol.StartsWith("t_",StringComparison.Ordinal)) || symbol.Any(c => !(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')))
            throw new VerilogContractException("LocalSymbol", "A bounded ASCII l_/t_ SSA identifier is required.");
        Type = type; Symbol = symbol;
    }
    public IrType Type { get; }
    public string Symbol { get; }
}

public sealed record VerilogExpressionTemporary(string ExpressionId, string Name, IrType Type, string Rhs, IrSource OriginalSource, int Ordinal)
{
    public string Declaration => "wire " + VerilogExpressions.TypeText(Type) + Name + ";";
    public string Assignment => "assign " + Name + " = " + Rhs + ";";
    public int GeneratedStartLine => 1 + 2 * Ordinal;
    public int GeneratedEndLine => 2 + 2 * Ordinal;
    public int GeneratedEndColumn => Encoding.UTF8.GetByteCount(Assignment) + 1;
}

/// <summary>Ordered typed DAG temporaries and exact original regions. No I/O or publication.</summary>
public sealed class VerilogExpressionFragment
{
    internal VerilogExpressionFragment(IEnumerable<VerilogExpressionTemporary> temporaries, string root, IrType type, long bytes)
        : this(temporaries, root, type, bytes, null, false) { }
    internal VerilogExpressionFragment(IEnumerable<VerilogExpressionTemporary> temporaries, string root, IrType type, long bytes, IEnumerable<VerilogResolvedLogicGuard>? guards, bool edge)
    { Temporaries = Array.AsReadOnly(temporaries.ToArray()); Root = root; Type = type; ByteLength = bytes; Guards = Array.AsReadOnly((guards ?? []).ToArray()); AtEdge = edge; }
    internal IReadOnlyList<VerilogResolvedLogicGuard> Guards { get; }
    private bool AtEdge { get; }
    public IReadOnlyList<VerilogExpressionTemporary> Temporaries { get; }
    public string Root { get; }
    public IrType Type { get; }
    public long ByteLength { get; }
    public string Text => string.Join("\n", Temporaries.SelectMany(t => new[] { t.Declaration, t.Assignment })) + "\n" + (AtEdge ? "" : string.Concat(Guards.Select(g => g.Deferred)));
}

/// <summary>Exact closed native-expression lowering to portable Verilog-2001 continuous assignments.</summary>
public static class VerilogExpressions
{
    internal static string TypeText(IrType type) => (type.Signed ? "signed " : "") + "[" + Number(type.Width - 1) + ":0] ";
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    public static VerilogExpressionFragment Lower(VerifiedVerilogModel input, string expressionId, string? scopeId = null,
        IReadOnlyDictionary<string, VerilogLocalBinding>? locals = null, int? maxBytes = null, CancellationToken cancellationToken = default)
        => LowerCore(input,expressionId,scopeId,locals,maxBytes,false,cancellationToken);

    internal static VerilogExpressionFragment LowerAtExactEdge(VerifiedVerilogModel input,string expressionId,string scopeId,
        IReadOnlyDictionary<string,VerilogLocalBinding> locals,int maxBytes,CancellationToken token)
        => LowerCore(input,expressionId,scopeId,locals,maxBytes,true,token);

    internal static VerilogExpressionFragment LowerM31(VerifiedVerilogModel input, string id, string scope, IReadOnlyDictionary<string, VerilogLocalBinding> locals, int bytes, bool edge, string enable, CancellationToken token)
        => LowerCore(input, id, scope, locals, bytes, edge, token, enable);

    private static VerilogExpressionFragment LowerCore(VerifiedVerilogModel input,string expressionId,string? scopeId,
        IReadOnlyDictionary<string,VerilogLocalBinding>? locals,int? maxBytes,bool exactEdge,CancellationToken cancellationToken,string guardEnable="1'b1")
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(expressionId);
        bool m15 = IrProfile.IsM15(input.Model.Profile) || IrProfile.IsM16(input.Model.Profile) || IrProfile.IsM17(input.Model.Profile) || IrProfile.IsM30(input.Model.Profile) || IrProfile.IsM31(input.Model.Profile);
        bool m31 = IrProfile.IsM31(input.Model.Profile);
        var graph = input.Model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
        if (!graph.TryGetValue(expressionId, out var root)) throw new VerilogContractException("ExpressionIdentity", "Expression does not belong to the admitted model.");
        var policy = input.Configuration.GetProperty("limits");
        int Limit(string key) => policy.GetProperty(key).GetInt32();
        int byteLimit = maxBytes ?? Limit("maxGeneratedBytes");
        if (byteLimit < 1 || byteLimit > Limit("maxGeneratedBytes")) throw Error("ExpressionBytes", "Expression budget must be within the admitted request limit.", root, VerilogStatus.ResourceLimit);
        scopeId ??= expressionId;
        if (!input.Plan.Symbols.ContainsKey(scopeId)) throw Error("ExpressionScope", "Evaluation scope is not an admitted element.", root);
        var knownLocals = input.Model.Processes.Single(p => p.Id == root.Process).Locals.ToDictionary(l => l.Id, StringComparer.Ordinal);
        if(exactEdge&&input.Model.Processes.Single(p=>p.Id==root.Process).Kind!=IrProcessKind.Clocked)
            throw Error("ClockedExpression","Exact-edge specialization requires a native clocked owner.",root);
        if (locals is not null)
            foreach (var pair in locals)
                if (!knownLocals.TryGetValue(pair.Key, out var local) || pair.Value is null || !local.Type.Equals(pair.Value.Type))
                    throw Error("LocalBinding", "Local binding differs from its exact native owner/type.", root);
        string evaluation = input.Model.Id + "\n" + scopeId + "\n" + string.Join("\n", (locals ?? new Dictionary<string,VerilogLocalBinding>()).OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>p.Key+"="+p.Value.Symbol));
        if(exactEdge)evaluation+="\nexact-clock-0-to-1";
        var guards = new List<VerilogResolvedLogicGuard>();
        var output = new List<VerilogExpressionTemporary>(); var done = new Dictionary<string, string>(StringComparer.Ordinal);
        var elapsed = Stopwatch.StartNew(); long work = 0, bytes = 0;
        void Check(IrExpression at, long charge = 1)
        {
            if (cancellationToken.IsCancellationRequested) throw Error("Canceled", "Expression lowering canceled.", at, VerilogStatus.Canceled);
            if (!IrProfile.IsM17(input.Model.Profile) && (charge < 0 || charge > Limit("maxLoweringWork") - work || elapsed.ElapsedMilliseconds > Limit("maxLoweringMilliseconds")))
                throw Error("ExpressionWork", "Expression lowering exceeded its finite work/time budget.", at, VerilogStatus.ResourceLimit);
            if (IrProfile.IsM17(input.Model.Profile))
            {
                if (charge < 0 || charge > Limit("maxLoweringWork") - work)
                    throw Error("ExpressionWork", $"Verilog expression lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {Limit("maxLoweringWork")} units (used {work}, requested {charge}, elapsed {elapsed.ElapsedMilliseconds} ms).", at, VerilogStatus.ResourceLimit);
                int milliseconds = Limit("maxLoweringMilliseconds");
                if (milliseconds > 0 && elapsed.ElapsedMilliseconds > milliseconds)
                    throw Error("ExpressionDeadline", $"Verilog expression lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its explicit limit of {milliseconds} ms after {elapsed.ElapsedMilliseconds} ms.", at, VerilogStatus.ResourceLimit);
            }
            work += charge;
        }
        string Temporary(IrExpression expression, IrType type, string rhs, string? role = null)
        {
            string prefix = role is null ? m15 ? "verilog-m15-evaluation-v2" : "verilog-evaluation-v1" : "verilog-m15-helper-v2/" + role;
            string name = "t_" + VerilogNames.Stem(expression.Key) + "_" + IrIdentity.Hash(prefix + "\n" + evaluation + "\n" + expression.Id);
            var temporary = new VerilogExpressionTemporary(expression.Id, name, type, rhs, expression.Source, output.Count);
            long size = Encoding.UTF8.GetByteCount(temporary.Declaration) + Encoding.UTF8.GetByteCount(temporary.Assignment) + 2L;
            if (size > byteLimit - bytes) throw Error("ExpressionBytes", "Typed expression expansion exceeds its finite output budget.", expression, VerilogStatus.ResourceLimit);
            bytes += size; output.Add(temporary); return name;
        }
        string StructuredMultiply(IrExpression expression, string[] arguments)
        {
            var left = graph[expression.Arguments[0]].Type; var right = graph[expression.Arguments[1]].Type;
            int width = checked(left.Width + right.Width);
            if (width > Limit("maxWidth")) throw Error("IntermediateWidth", "Full multiplication width exceeds the backend cap even for a narrow result.", expression, VerilogStatus.ResourceLimit);
            string Extend(string symbol, IrType type)
            {
                int extra = width - type.Width;
                return type.Signed ? "{{" + Number(extra) + "{" + symbol + "[" + Number(type.Width - 1) + "]}}, " + symbol + "}" :
                    "{" + Number(extra) + "'b0, " + symbol + "}";
            }
            string a = Extend(arguments[0], left), b = Extend(arguments[1], right);
            if (left.Signed) { a = "$signed(" + a + ")"; b = "$signed(" + b + ")"; }
            string unknown = "(((^" + arguments[0] + ") === 1'bx) || ((^" + arguments[1] + ") === 1'bx))";
            string product = "(" + unknown + " ? {" + Number(width) + "{1'bx}} : (" + a + " * " + b + "))";
            if (expression.Op == IrOp.MultiplyFull) return product;
            // Verilog-2001 cannot part-select a general product expression. A
            // separately sized full product also prevents destination K from
            // determining the arithmetic width before the explicit low slice.
            string full = Temporary(expression, new IrType(width, left.Signed), product, "full-product");
            return full + "[" + Number(expression.Type.Width - 1) + ":0]";
        }
        string StructuredShift(IrExpression expression, string[] arguments)
        {
            int width = expression.Type.Width, countWidth = graph[expression.Arguments[1]].Type.Width;
            int comparisonWidth = 1;
            for (int magnitude = width; magnitude > 1; magnitude /= 2) comparisonWidth++;
            comparisonWidth = Math.Max(comparisonWidth, countWidth);
            string count = arguments[1], value = arguments[0];
            string fill = expression.Op == IrOp.ArithmeticShiftRight ? "{" + Number(width) + "{" + value + "[" + Number(width - 1) + "]}}" : Number(width) + "'b0";
            string shifted;
            if (expression.Op == IrOp.ArithmeticShiftRight)
            {
                // Isolate the signed operation from the outer unsigned ternary's
                // context so its X/Z sign bit is replicated exactly.
                shifted = Temporary(expression, new IrType(width, true), "($signed(" + value + ") >>> " + count + ")", "arithmetic-shift");
            }
            else shifted = "(" + value + (expression.Op == IrOp.ShiftLeft ? " << " : " >> ") + count + ")";
            return "(((^" + count + ") === 1'bx) ? {" + Number(width) + "{1'bx}} : ((" + count + " >= " +
                Number(comparisonWidth) + "'d" + Number(width) + ") ? " + fill + " : " + shifted + "))";
        }
        string Visit(string id, int depth)
        {
            var expression = graph[id]; Check(expression);
            if (done.TryGetValue(id, out var name)) return name;
            if (depth > Limit("maxExpressionDepth")) throw Error("ExpressionDepth", "Expression expansion exceeds the selected depth.", expression, VerilogStatus.ResourceLimit);
            if (m15) Check(expression, VerilogStructuredOperations.Work(expression, graph));
            var a = expression.Arguments.Select(arg => Visit(arg, depth + 1)).ToArray();
            string Bit(string text, int index) => text + "[" + Number(index) + "]";
            string Ordered(string symbol)
            {
                string cast = graph[expression.Arguments[0]].Type.Signed ? "$signed" : "$unsigned";
                return "(" + cast + "(" + a[0] + ") " + symbol + " " + cast + "(" + a[1] + "))";
            }
            string rhs = expression.Op switch
            {
                IrOp.FixedAdd or IrOp.FixedSubtract or IrOp.FixedMultiply or IrOp.FixedConvert => VerilogFixedPoint.Name(expression) + "(" + string.Join(", ", a) + ")",
                IrOp.Literal => Number(expression.Type.Width) + (expression.Type.Signed ? "'sb" : "'b") + expression.Bits!.ToLowerInvariant(),
                IrOp.BinaryToLogic4 when m31 => a[0],
                IrOp.Logic4ToBinary when m31 => input.Model.ResolutionMetadata!.Boundaries.Single(b => b.ExpressionId == expression.Id).Mode == ResolvedLogicConversionMode.Strict ? a[0] :
                    "{" + string.Join(",", Enumerable.Range(0, expression.Type.Width).Reverse().Select(i => "((" + a[0] + "[" + Number(i) + "] === 1'b1) ? 1'b1 : ((" + a[0] + "[" + Number(i) + "] === 1'b0) ? 1'b0 : 1'b" + input.Model.ResolutionMetadata.Boundaries.Single(b => b.ExpressionId == expression.Id).Xmap + "))")) + "}",
                IrOp.Read or IrOp.Q => exactEdge&&input.Plan.Storage[expression.Target!].CanonicalId==((IrProfile.IsM30(input.Model.Profile)||m31)?input.Plan.Storage[input.Model.Processes.Single(p=>p.Id==root.Process).Clock!].CanonicalId:input.Plan.ClockId)?"1'b1":input.Plan.Storage[expression.Target!].CanonicalName,
                IrOp.Local => locals is not null && locals.TryGetValue(expression.Target!, out var binding) ? binding.Symbol : throw Error("UnboundLocal", "Current ordered SSA binding is required for a local read.", expression),
                IrOp.Not => "(~" + a[0] + ")",
                IrOp.And => "(" + a[0] + " & " + a[1] + ")",
                IrOp.Or => "(" + a[0] + " | " + a[1] + ")",
                IrOp.Xor => "(" + a[0] + " ^ " + a[1] + ")",
                IrOp.Add => "(" + a[0] + " + " + a[1] + ")",
                IrOp.Subtract => "(" + a[0] + " - " + a[1] + ")",
                IrOp.LessThan => Ordered("<"),
                IrOp.GreaterThanOrEqual => Ordered(">="),
                IrOp.Equal => "(" + a[0] + " == " + a[1] + ")",
                IrOp.ExactEqual => "(" + a[0] + " === " + a[1] + ")",
                IrOp.Mux => "(" + a[0] + " ? " + a[1] + " : " + a[2] + ")",
                IrOp.Is0 or IrOp.Is1 or IrOp.IsX or IrOp.IsZ => "(" + a[0] + " === 1'b" + (expression.Op == IrOp.Is0 ? "0" : expression.Op == IrOp.Is1 ? "1" : expression.Op == IrOp.IsX ? "x" : "z") + ")",
                IrOp.Slice => a[0] + "[" + Number(expression.High) + ":" + Number(expression.Low) + "]",
                IrOp.Concat => "{" + a[0] + ", " + a[1] + "}",
                IrOp.ZeroExtend => "{" + Number(expression.Type.Width - graph[expression.Arguments[0]].Type.Width) + "'b0, " + a[0] + "}",
                IrOp.SignExtend => "{{" + Number(expression.Type.Width - graph[expression.Arguments[0]].Type.Width) + "{" + Bit(a[0], graph[expression.Arguments[0]].Type.Width - 1) + "}}, " + a[0] + "}",
                IrOp.Truncate => a[0] + "[" + Number(expression.Type.Width - 1) + ":0]",
                IrOp.AsSigned or IrOp.AsUnsigned => a[0],
                IrOp.MultiplyFull or IrOp.MultiplyNarrow when m15 => StructuredMultiply(expression, a),
                IrOp.ShiftLeft or IrOp.LogicalShiftRight or IrOp.ArithmeticShiftRight when m15 => StructuredShift(expression, a),
                _ => throw Error("UnsupportedExpression", "No lowering exists for this native operation.", expression)
            };
            name = Temporary(expression, expression.Type, rhs);
            if (m31 && (expression.Op == IrOp.Logic4ToBinary && input.Model.ResolutionMetadata!.Boundaries.Single(b => b.ExpressionId == expression.Id).Mode == ResolvedLogicConversionMode.Strict || expression.Op == IrOp.Mux && expression.Type.Domain == IrDomain.Binary2))
            {
                var guard = new VerilogResolvedLogicGuard(expression, a[0], guardEnable, expression.Op == IrOp.Mux ? 1 : graph[expression.Arguments[0]].Type.Width,
                    expression.Op == IrOp.Mux ? "UnknownMuxControl" : "UnrepresentableSymbol", name);
                string code = exactEdge ? guard.EdgeCheck : guard.Deferred; int size = Encoding.UTF8.GetByteCount(code); Check(expression, size);
                if (size > byteLimit - bytes) throw Error("ExpressionBytes", "Complete checked expression guard exceeds its byte budget.", expression, VerilogStatus.ResourceLimit);
                bytes += size; guards.Add(guard);
            }
            done.Add(id, name); return name;
        }
        string result = Visit(expressionId, 0); Check(root);
        return new(output, result, root.Type, bytes, guards, exactEdge);
    }
    private static VerilogAdmissionException Error(string code, string message, IrExpression at, VerilogStatus status = VerilogStatus.UnsupportedModel)
        => new(code, message, status, at.Id, at.Instance, at.Source);
}
