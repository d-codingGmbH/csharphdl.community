using System.Diagnostics;
using CSharpHDL.Model;

namespace CSharpHDL.Clocks;

// Private normalization, never a replacement descriptor or an M30 projection.
// Predicate If retains its Boolean selector; it is not a Logic4 branch merge.
internal sealed class CompositionEquationGraph
{
    internal sealed record Node(IrOp Op, IrType Type, string? Target, string? Bits, int High, int Low, int[] Args);
    internal sealed record Value(int Node, HashSet<string> Expressions, HashSet<string> Statements, HashSet<string> Locals);
    internal sealed record Write(string Target, IrProcess Process, IrStatement Statement, Value Value);
    private sealed class State
    {
        internal Dictionary<string, Value> Locals = new(StringComparer.Ordinal);
        internal Dictionary<string, Write> Writes = new(StringComparer.Ordinal);
        internal State Copy() => new() { Locals = new(Locals, StringComparer.Ordinal), Writes = new(Writes, StringComparer.Ordinal) };
    }
    private readonly CancellationToken token; private readonly Stopwatch timer = Stopwatch.StartNew(); private long work;
    private readonly Dictionary<string, IrExpression> expressions;
    private readonly Dictionary<string, int> intern = new(StringComparer.Ordinal); private readonly List<Node> nodes = [];
    private readonly Dictionary<(int, string), int> expanded = []; private readonly Dictionary<int, HashSet<string>> leaves = [];
    internal Dictionary<string, IrStorage> AllStorage { get; }
    internal Dictionary<string, IrStorage> Storage { get; }
    internal Dictionary<string, string> Canonical { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Write> Next { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Write> Drives { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, int> OriginalNodes { get; } = new(StringComparer.Ordinal);

    internal CompositionEquationGraph(HardwareModel model, CancellationToken token)
    {
        this.token = token; expressions = model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal); AllStorage = model.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var aliases = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
        foreach (var cell in model.Storage)
        {
            string id = cell.Id; int depth = 0;
            while (aliases.TryGetValue(id, out var from)) { Tick(); if (++depth > 64) throw new CdcInspectionException("ResourceLimit", "M32 alias depth exceeds64."); id = from; }
            Canonical.Add(cell.Id, id);
        }
        Storage = model.Storage.Where(s => Canonical[s.Id] == s.Id).ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var p in model.Processes)
        {
            var state = new State(); Statements(p.Body, p, state, 0);
            foreach (var w in state.Writes.Values)
                if (!(p.Kind == IrProcessKind.Clocked ? Next : Drives).TryAdd(w.Target, w))
                    throw new CdcInspectionException("UnsupportedWriters", "M32 requires one actual process owner per canonical cell.");
        }
    }
    internal void Tick(long amount = 1)
    {
        token.ThrowIfCancellationRequested();
        if (amount < 0 || amount > 1_000_000 - work || timer.ElapsedMilliseconds > 5000) throw new CdcInspectionException("ResourceLimit", "M32 normalization exceeds its fixed work/time budget.");
        work += amount;
    }
    private Value Traced(int node, params Value[] values)
    {
        Tick(values.Sum(v => (long)v.Expressions.Count + v.Statements.Count + v.Locals.Count) + 1);
        return new(node, values.SelectMany(v => v.Expressions).ToHashSet(StringComparer.Ordinal), values.SelectMany(v => v.Statements).ToHashSet(StringComparer.Ordinal), values.SelectMany(v => v.Locals).ToHashSet(StringComparer.Ordinal));
    }
    private Value Normalize(string id, Dictionary<string, Value> locals, int depth)
    {
        Tick(); if (depth > 64) throw new CdcInspectionException("ResourceLimit", "M32 expression depth exceeds64.");
        var e = expressions[id]; Value value;
        if (e.Op == IrOp.Local)
        {
            if (!locals.TryGetValue(e.Target!, out var previous)) throw new CdcInspectionException("UnsupportedControlFlow", "Unassigned local in M32 normalization.");
            value = Traced(previous.Node, previous); value.Locals.Add(e.Target!);
        }
        else
        {
            var args = e.Arguments.Select(a => Normalize(a, locals, depth + 1)).ToArray();
            value = Traced(Make(e.Op, e.Type, args.Select(a => a.Node).ToArray(), e.Target is null ? null : Canonical[e.Target], e.Bits, e.High, e.Low), args);
        }
        value.Expressions.Add(e.Id); OriginalNodes[e.Id] = value.Node; return value;
    }
    private void Statements(IEnumerable<IrStatement> body, IrProcess process, State state, int depth)
    {
        Tick(); if (depth > 32) throw new CdcInspectionException("ResourceLimit", "M32 statement depth exceeds32.");
        foreach (var s in body)
        {
            Tick();
            if (s.Kind is not (IrStatementKind.AssignLocal or IrStatementKind.If or IrStatementKind.Next or IrStatementKind.Drive))
                throw new CdcInspectionException("UnsupportedControlFlow", "Released/resolved or unsupported statements are outside the M32 ordinary equation profile.");
            var value = Normalize(s.Value, state.Locals, 0);
            if (s.Kind == IrStatementKind.AssignLocal)
            { value.Statements.Add(s.Id); value.Locals.Add(s.Target!); state.Locals[s.Target!] = value; continue; }
            if (s.Kind == IrStatementKind.If)
            {
                var before = state.Copy(); var yes = state.Copy(); var no = state.Copy(); Statements(s.WhenTrue, process, yes, depth + 1); Statements(s.WhenFalse, process, no, depth + 1);
                foreach (string target in yes.Locals.Keys.Union(no.Locals.Keys).ToArray())
                {
                    if (!yes.Locals.TryGetValue(target, out var y) || !no.Locals.TryGetValue(target, out var n)) continue;
                    if (ReferenceEquals(y, n)) { state.Locals[target] = y; continue; }
                    var merged = Traced(Make(IrOp.Mux, this[y.Node].Type, [value.Node, y.Node, n.Node]), value, y, n); merged.Statements.Add(s.Id); state.Locals[target] = merged;
                }
                foreach (string target in yes.Writes.Keys.Union(no.Writes.Keys).ToArray())
                {
                    var y = yes.Writes.GetValueOrDefault(target); var n = no.Writes.GetValueOrDefault(target);
                    if (ReferenceEquals(y, n)) { if (y is not null) state.Writes[target] = y; continue; }
                    if (process.Kind != IrProcessKind.Clocked && (y is null || n is null)) throw new CdcInspectionException("UnsupportedControlFlow", "Conditional combinational hold is outside M32.");
                    Value hold = new(Q(target), [], [], []); var a = y?.Value ?? before.Writes.GetValueOrDefault(target)?.Value ?? hold; var b = n?.Value ?? before.Writes.GetValueOrDefault(target)?.Value ?? hold;
                    var merged = Traced(Make(IrOp.Mux, Storage[target].Type, [value.Node, a.Node, b.Node]), value, a, b); merged.Statements.Add(s.Id);
                    state.Writes[target] = new(target, process, (y ?? n)!.Statement, merged);
                }
                continue;
            }
            if (s.Kind != (process.Kind == IrProcessKind.Clocked ? IrStatementKind.Next : IrStatementKind.Drive)) throw new CdcInspectionException("UnsupportedControlFlow", "M32 admits only typed register-next/ordinary drive equations.");
            value.Statements.Add(s.Id); string canonical = Canonical[s.Target!]; state.Writes[canonical] = new(canonical, process, s, value);
        }
    }
    internal Node this[int id] => nodes[id];
    internal int Make(IrOp op, IrType type, int[]? args = null, string? target = null, string? bits = null, int high = 0, int low = 0)
    {
        Tick(); args ??= [];
        if (args.Length == 1 && op is IrOp.ZeroExtend or IrOp.Truncate && this[args[0]].Op == IrOp.Literal && this[args[0]].Bits is string raw && raw.All(c => c is '0' or '1') && !type.Signed)
        { bits = raw.Length < type.Width ? raw.PadLeft(type.Width, '0') : raw[^type.Width..]; op = IrOp.Literal; args = []; high = low = 0; }
        string key = string.Join('|', (int)op, type.Width, type.Signed, (int)type.Domain, target ?? "", bits ?? "", high, low, string.Join(',', args));
        if (intern.TryGetValue(key, out int found)) return found;
        int id = nodes.Count; nodes.Add(new(op, type, target, bits, high, low, args)); intern.Add(key, id); return id;
    }
    internal int Q(string id) { id = Canonical[id]; return Make(IrOp.Q, Storage[id].Type, target: id); }
    internal int Read(string id, string? scope = null) { id = Canonical[id]; return Expand(Make(IrOp.Read, Storage[id].Type, target: id), scope); }
    internal int Literal(IrType type, ulong value) => Make(IrOp.Literal, type, bits: Convert.ToString((long)value, 2).PadLeft(type.Width, '0'));
    internal int Zero(IrType type) => Literal(type, 0);
    internal int Unary(IrOp op, int a) => Make(op, op == IrOp.Is1 ? IrType.Boolean : this[a].Type, [a]);
    internal int Binary(IrOp op, int a, int b) => Make(op, op is IrOp.Equal or IrOp.ExactEqual ? IrType.Logic : this[a].Type, [a, b]);
    internal int Mux(int condition, int yes, int no) => Make(IrOp.Mux, this[yes].Type, [condition, yes, no]);
    internal int ValueOf(Write write, string? scope = null) => Expand(write.Value.Node, scope);
    internal int Expand(int id, string? scope = null) => Expand(id, scope ?? "", [], 0);
    private int Expand(int id, string scope, HashSet<int> active, int depth)
    {
        Tick(); if (expanded.TryGetValue((id, scope), out int result)) return result;
        if (depth > 64 || !active.Add(id)) throw new CdcInspectionException("UnsupportedControlFlow", "M32 graph is cyclic or exceeds depth64.");
        var n = this[id];
        if (n.Op == IrOp.Read && n.Target is not null && Drives.TryGetValue(n.Target, out var drive) && (scope.Length == 0 || drive.Process.Instance == scope)) result = Expand(drive.Value.Node, scope, active, depth + 1);
        else result = Make(n.Op, n.Type, n.Args.Select(a => Expand(a, scope, active, depth + 1)).ToArray(), n.Target, n.Bits, n.High, n.Low);
        active.Remove(id); expanded[(id, scope)] = result; return result;
    }
    internal HashSet<string> Leaves(int id)
    {
        Tick(); id = Expand(id); if (leaves.TryGetValue(id, out var found)) return found;
        var n = this[id]; var result = new HashSet<string>(StringComparer.Ordinal);
        if (n.Op is IrOp.Read or IrOp.Q && n.Target is not null) result.Add(n.Target);
        foreach (int a in n.Args) result.UnionWith(Leaves(a)); leaves[id] = result; return result;
    }
}
