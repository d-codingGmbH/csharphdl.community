using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

/// <summary>An admitted process's typed ordered-local variable, not caller executable text.</summary>
public sealed class VhdlLocalBinding
{
    public VhdlLocalBinding(IrType type, string symbol)
    {
        ArgumentNullException.ThrowIfNull(type); ArgumentNullException.ThrowIfNull(symbol);
        if (symbol.Length > 128 || !Regex.IsMatch(symbol, @"^[lt]_[a-z0-9]+(_[a-z0-9]+)*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
            throw new VhdlContractException("LocalSymbol", "Bounded lowercase basic l_/t_ variable required.");
        Type = type; Symbol = symbol;
    }
    public IrType Type { get; }
    public string Symbol { get; }
}

public sealed record VhdlExpressionTemporary(string ExpressionId, string InstanceId, IrOp Operation, string Name, IrType Type, string Rhs, IrSource OriginalSource, int Ordinal, int TotalCount)
{
    public string Declaration => "variable " + Name + ": " + new VhdlTypePlan(Type).Declaration + ";";
    public string Assignment => Name + " := " + Rhs + ";";
    public int GeneratedStartLine => Ordinal + 1;
    public int GeneratedEndLine => TotalCount + Ordinal + 1;
    public int GeneratedEndColumn => Encoding.UTF8.GetByteCount(Assignment) + 1;
    public IReadOnlyList<VhdlHelperRegion> Helpers => Array.AsReadOnly(VhdlHelpers.Regions.Where(r => Rhs.Contains(r.Function + "(", StringComparison.Ordinal))
        .Concat(VhdlStructuredOperations.IsNew(Operation) ? VhdlStructuredHelpers.ForOperation(Operation) : Enumerable.Empty<VhdlHelperRegion>()).ToArray());
}

/// <summary>All temporaries are process variables; evaluating expressions adds no hidden signal/delta stages.</summary>
public sealed class VhdlExpressionFragment
{
    internal VhdlExpressionFragment(IEnumerable<VhdlExpressionTemporary> temporaries, string root, IrType type, long bytes)
    { Temporaries = Array.AsReadOnly(temporaries.ToArray()); Root = root; Type = type; ByteLength = bytes; }
    public IReadOnlyList<VhdlExpressionTemporary> Temporaries { get; }
    public string Root { get; }
    public IrType Type { get; }
    public long ByteLength { get; }
    public string Declarations => string.Join('\n', Temporaries.Select(t => t.Declaration)) + "\n";
    public string Assignments => string.Join('\n', Temporaries.Select(t => t.Assignment)) + "\n";
    public string Text => Declarations + Assignments;
}

public static class VhdlExpressions
{
    public static string TypeText(IrType type) => new VhdlTypePlan(type).Declaration;
    public static string Literal(IrType type, string bits)
    {
        _ = new VhdlValue(type.Width, type.Signed, type.Domain.ToString(), bits);
        return type.Domain switch { IrDomain.Predicate => bits == "1" ? "true" : "false", IrDomain.Logic4 => "chdl_guard('" + bits + "')", _ => "chdl_guard(std_ulogic_vector'(\"" + bits + "\"))" };
    }
    public static VhdlExpressionFragment Lower(VerifiedVhdlModel input, string expressionId, string? scopeId = null, IReadOnlyDictionary<string,VhdlLocalBinding>? locals = null, int? maxBytes = null, CancellationToken cancellationToken = default)
        => Compile(input, expressionId, scopeId, locals, maxBytes, false, cancellationToken);
    internal static VhdlExpressionFragment LowerAtExactEdge(VerifiedVhdlModel input, string expressionId, string scopeId, IReadOnlyDictionary<string,VhdlLocalBinding> locals, int maxBytes, CancellationToken token)
        => Compile(input, expressionId, scopeId, locals, maxBytes, true, token);

    private static VhdlExpressionFragment Compile(VerifiedVhdlModel input, string expressionId, string? scopeId, IReadOnlyDictionary<string,VhdlLocalBinding>? locals, int? maxBytes, bool edge, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(expressionId);
        bool m15 = IrProfile.IsM15(input.Model.Profile) || IrProfile.IsM16(input.Model.Profile) || IrProfile.IsM17(input.Model.Profile) || IrProfile.IsM30(input.Model.Profile);
        var graph = input.Model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
        if (!graph.TryGetValue(expressionId, out var root)) throw new VhdlContractException("ExpressionIdentity", "Expression is outside the admitted native model.");
        int Cap(string key) => input.Configuration.GetProperty("limits").GetProperty(key).GetInt32();
        int budget = maxBytes ?? Cap("maxGeneratedBytes");
        if (budget < 1 || budget > Cap("maxGeneratedBytes")) throw Error("ExpressionBytes", "Expression byte cap must fit the admitted request.", root, VhdlStatus.ResourceLimit);
        scopeId ??= expressionId;
        if (!input.Plan.Symbols.ContainsKey(scopeId)) throw Error("ExpressionScope", "Evaluation scope is outside the admitted model.", root);
        var owner = input.Model.Processes.Single(p => p.Id == root.Process);
        if (edge && owner.Kind != IrProcessKind.Clocked) throw Error("ClockedExpression", "Exact-edge reads require the native clocked owner.", root);
        var owned = owner.Locals.ToDictionary(l => l.Id, StringComparer.Ordinal);
        locals = locals?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        if (locals is not null) foreach (var pair in locals)
            if (!owned.TryGetValue(pair.Key, out var local) || pair.Value is null || !local.Type.Equals(pair.Value.Type)) throw Error("LocalBinding", "Ordered-local owner/type differs.", root);
        string evaluation = input.Model.Id + "\n" + scopeId + "\n" + string.Join('\n', (locals ?? new Dictionary<string,VhdlLocalBinding>()).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value.Symbol)) + (edge ? "\nexact-clock-0-to-1" : "");
        var rows = new List<VhdlExpressionTemporary>(); var done = new Dictionary<string,string>(StringComparer.Ordinal);
        var timer = Stopwatch.StartNew(); long work = 0, bytes = 0;
        void Check(IrExpression e, long charge = 1)
        {
            if (token.IsCancellationRequested) throw Error("Canceled", "VHDL expression lowering canceled.", e, VhdlStatus.Canceled);
            if (!IrProfile.IsM17(input.Model.Profile) && (charge < 0 || charge > Cap("maxLoweringWork") - work || timer.ElapsedMilliseconds > Cap("maxLoweringMilliseconds")))
                throw Error("ExpressionWork", "Expression lowering exceeds its finite work/time cap.", e, VhdlStatus.ResourceLimit);
            if (IrProfile.IsM17(input.Model.Profile))
            {
                if (charge < 0 || charge > Cap("maxLoweringWork") - work)
                    throw Error("ExpressionWork", $"VHDL expression lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {Cap("maxLoweringWork")} units (used {work}, requested {charge}, elapsed {timer.ElapsedMilliseconds} ms).", e, VhdlStatus.ResourceLimit);
                int milliseconds = Cap("maxLoweringMilliseconds");
                if (milliseconds > 0 && timer.ElapsedMilliseconds > milliseconds)
                    throw Error("ExpressionDeadline", $"VHDL expression lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its explicit limit of {milliseconds} ms after {timer.ElapsedMilliseconds} ms.", e, VhdlStatus.ResourceLimit);
            }
            work += charge;
        }
        string Number(int n) => n.ToString(CultureInfo.InvariantCulture);
        string Visit(string id, int depth)
        {
            var e = graph[id]; Check(e);
            if (done.TryGetValue(id, out var cached)) return cached;
            if (depth > Cap("maxExpressionDepth")) throw Error("ExpressionDepth", "Expression DAG exceeds its depth cap.", e, VhdlStatus.ResourceLimit);
            if (m15)
            {
                if (VhdlStructuredOperations.IntermediateWidth(e, graph) > Cap("maxWidth")) throw Error("IntermediateWidth", "The full M15 intermediate exceeds the selected VHDL width cap even for a narrow result.", e, VhdlStatus.ResourceLimit);
                Check(e, VhdlStructuredOperations.Work(e, graph));
            }
            var a = e.Arguments.Select(x => Visit(x, depth + 1)).ToArray();
            string Call(string function) => function + "(" + string.Join(", ", a) + ")";
            string LessThan()
            {
                string signed = graph[e.Arguments[0]].Type.Signed ? "true" : "false";
                return "chdl_vector_less(" + a[0] + ", " + a[1] + ", " + signed + ")";
            }
            string rhs = e.Op switch
            {
                IrOp.FixedAdd or IrOp.FixedSubtract or IrOp.FixedMultiply or IrOp.FixedConvert => VhdlFixedPoint.Name(e) + "(" + string.Join(", ", a) + ")",
                IrOp.Literal => Literal(e.Type, e.Bits!),
                IrOp.Read or IrOp.Q => edge && input.Plan.Storage[e.Target!].CanonicalId == (IrProfile.IsM30(input.Model.Profile) ? input.Plan.Storage[owner.Clock!].CanonicalId : input.Plan.ClockId) ? "chdl_guard('1')" : "chdl_guard(" + input.Plan.Storage[e.Target!].ValueName + ")",
                IrOp.Local => locals is not null && locals.TryGetValue(e.Target!, out var binding) ? "chdl_guard(" + binding.Symbol + ")" : throw Error("UnboundLocal", "Current ordered variable binding required.", e),
                IrOp.Not => Call("chdl_not"), IrOp.And => Call("chdl_and"), IrOp.Or => Call("chdl_or"), IrOp.Xor => Call("chdl_xor"), IrOp.Add => Call("chdl_add"),
                IrOp.Subtract => Call("chdl_vector_subtract"),
                IrOp.LessThan => LessThan(),
                IrOp.GreaterThanOrEqual => "chdl_not(" + LessThan() + ")",
                IrOp.Equal => Call("chdl_equal"), IrOp.ExactEqual => Call("chdl_exact"), IrOp.Mux => Call("chdl_mux"),
                IrOp.Is0 or IrOp.Is1 or IrOp.IsX or IrOp.IsZ => "chdl_is(" + a[0] + ", '" + (e.Op == IrOp.Is0 ? "0" : e.Op == IrOp.Is1 ? "1" : e.Op == IrOp.IsX ? "X" : "Z") + "')",
                IrOp.Slice => "chdl_slice(" + a[0] + ", " + Number(e.High) + ", " + Number(e.Low) + ")",
                IrOp.Concat => Call("chdl_concat"),
                IrOp.ZeroExtend => "chdl_zero(" + a[0] + ", " + Number(e.Type.Width) + ")",
                IrOp.SignExtend => "chdl_sign(" + a[0] + ", " + Number(e.Type.Width) + ")",
                IrOp.Truncate => "chdl_truncate(" + a[0] + ", " + Number(e.Type.Width) + ")",
                IrOp.AsSigned => "chdl_guard(std_ulogic_vector(signed(chdl_guard(" + a[0] + "))))",
                IrOp.AsUnsigned => "chdl_guard(std_ulogic_vector(unsigned(chdl_guard(" + a[0] + "))))",
                IrOp.MultiplyFull when m15 => "chdl_m15_multiply_full(" + a[0] + ", " + a[1] + ", " + (e.Type.Signed ? "true" : "false") + ")",
                IrOp.MultiplyNarrow when m15 => "chdl_m15_multiply_narrow(" + a[0] + ", " + a[1] + ", " + Number(e.Type.Width) + ", " + (e.Type.Signed ? "true" : "false") + ")",
                IrOp.ShiftLeft when m15 => Call("chdl_m15_shift_left"),
                IrOp.LogicalShiftRight when m15 => Call("chdl_m15_logical_shift_right"),
                IrOp.ArithmeticShiftRight when m15 => Call("chdl_m15_arithmetic_shift_right"),
                _ => throw Error("UnsupportedExpression", "No typed native VHDL expression rule exists.", e)
            };
            string name = "t_" + VhdlNames.Stem(e.Key) + "_" + IrIdentity.Hash((m15 ? "vhdl-m15-evaluation-v2\n" : "vhdl-evaluation-v1\n") + evaluation + "\n" + e.Id);
            string instance = input.Model.Instances.Single(i => i.Instance == e.Instance).Id;
            var row = new VhdlExpressionTemporary(e.Id, instance, e.Op, name, e.Type, rhs, e.Source, rows.Count, 0);
            bytes += Encoding.UTF8.GetByteCount(row.Declaration) + Encoding.UTF8.GetByteCount(row.Assignment) + 2;
            if (bytes > budget) throw Error("ExpressionBytes", "Complete typed variable expansion exceeds its byte cap.", e, VhdlStatus.ResourceLimit);
            rows.Add(row); done.Add(id, name); return name;
        }
        string result = Visit(expressionId, 0); Check(root);
        return new(rows.Select(r => r with { TotalCount = rows.Count }), result, root.Type, bytes);
    }
    private static VhdlAdmissionException Error(string code, string text, IrExpression e, VhdlStatus status = VhdlStatus.UnsupportedModel) => new(code, text, status, e.Id, e.Instance, e.Source);
}
