using System.Globalization;
using CSharpHDL.Model;

namespace CSharpHDL.Clocks;

// A finite, typed expression DAG. Mutable local reads are substituted at the
// statement that uses them; combinational reads are expanded only after all
// drivers have been collected. In particular, a static-loop local is not the
// union of all assignments to that local.
internal sealed class CdcGraph
{
    internal sealed record Node(int Id, IrOp Op, IrType Type, string? Target, string? Bits, int High, int Low, int[] Args);
    internal sealed record Write(string Target, IrProcess Process, IrStatement Statement, int Value);
    private readonly CancellationToken token;
    private int work;
    private readonly Dictionary<string, IrExpression> expressions;
    private readonly Dictionary<string, int> intern = new(StringComparer.Ordinal);
    private readonly List<Node> nodes = [];
    private readonly Dictionary<int, int> expanded = [];
    private readonly Dictionary<int, IReadOnlySet<string>> leaves = [];
    internal IReadOnlyDictionary<string, string> Canonical { get; }
    internal Dictionary<string, IrStorage> Storage { get; }
    internal Dictionary<string, Write> Next { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Write> Drives { get; } = new(StringComparer.Ordinal);
    internal List<(IrProcess Process, IrStatement Statement)> Unsupported { get; } = [];

    internal CdcGraph(HardwareModel model, CancellationToken token)
    {
        this.token = token;
        expressions = model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var aliases = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
        var canonical = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var storage in model.Storage)
        {
            var id = storage.Id; var seen = new HashSet<string>(StringComparer.Ordinal);
            while (aliases.TryGetValue(id, out var parent))
            {
                Tick(); if (!seen.Add(id)) throw new CdcInspectionException("InvalidModel", "Cyclic storage aliases."); id = parent;
            }
            canonical.Add(storage.Id, id);
        }
        Canonical = canonical;
        Storage = model.Storage.Where(s => canonical[s.Id] == s.Id).ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var process in model.Processes.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            var locals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var statement in process.Body)
            {
                Tick();
                if (statement.Kind == IrStatementKind.If) { Unsupported.Add((process, statement)); continue; }
                int value = Normalize(statement.Value, locals, 0);
                if (statement.Kind == IrStatementKind.AssignLocal) { locals[statement.Target] = value; continue; }
                var target = canonical[statement.Target];
                var output = statement.Kind == IrStatementKind.Next ? Next : Drives;
                if (!output.TryAdd(target, new Write(target, process, statement, value)))
                    throw new CdcInspectionException("UnsupportedWriters", "CDC normalization requires a unique unconditional writer for each target.");
            }
        }
    }

    internal void Tick(int count = 1)
    {
        token.ThrowIfCancellationRequested();
        if (count > 1_000_000 - work) throw new CdcInspectionException("ResourceLimit", "CDC graph work exceeds 1,000,000 operations.");
        work += count;
    }
    private int Normalize(string id, Dictionary<string, int> locals, int depth)
    {
        Tick(); if (depth > 128) throw new CdcInspectionException("ResourceLimit", "CDC expression depth exceeds 128.");
        var expression = expressions[id];
        if (expression.Op == IrOp.Local)
        {
            if (!locals.TryGetValue(expression.Target, out var local)) throw new CdcInspectionException("UnsupportedControlFlow", "A local is not unconditionally assigned before use.");
            return local;
        }
        var args = expression.Arguments.Select(a => Normalize(a, locals, depth + 1)).ToArray();
        return Make(expression.Op, expression.Type, args, expression.Target is null ? null : Canonical[expression.Target], expression.Bits, expression.High, expression.Low);
    }
    internal int Make(IrOp op, IrType type, int[]? args = null, string? target = null, string? bits = null, int high = 0, int low = 0)
    {
        Tick(); args ??= [];
        string key = string.Join("|", (int)op, type.Width, type.Signed ? 1 : 0, (int)type.Domain, target ?? "", bits ?? "", high, low, string.Join(',', args));
        if (intern.TryGetValue(key, out var existing)) return existing;
        int id = nodes.Count; nodes.Add(new Node(id, op, type, target, bits, high, low, args)); intern.Add(key, id); return id;
    }
    internal Node this[int id] => nodes[id];
    internal int Q(string id) => Make(IrOp.Q, Storage[id].Type, target: id);
    internal int Read(string id) => Expand(Make(IrOp.Read, Storage[id].Type, target: id));
    internal int Literal(IrType type, ulong value) => Make(IrOp.Literal, type, bits: Convert.ToString((long)value, 2).PadLeft(type.Width, '0'));
    internal int Zero(IrType type) => Literal(type, 0);
    internal int Unary(IrOp op, int a) => Make(op, this[a].Type, [a]);
    internal int Binary(IrOp op, int a, int b) => Make(op, op is IrOp.Equal or IrOp.ExactEqual ? IrType.Logic : this[a].Type, [a, b]);
    internal int Mux(int condition, int yes, int no) => Make(IrOp.Mux, this[yes].Type, [condition, yes, no]);
    internal int Value(Write write) => Expand(write.Value);
    internal int Expand(int id) => Expand(id, new HashSet<int>(), 0);
    private int Expand(int id, HashSet<int> visiting, int depth)
    {
        Tick(); if (expanded.TryGetValue(id, out int cached)) return cached;
        if (depth > 128) throw new CdcInspectionException("ResourceLimit", "CDC expanded expression depth exceeds 128.");
        if (!visiting.Add(id)) throw new CdcInspectionException("UnsupportedControlFlow", "A combinational cycle cannot be structurally normalized.");
        var node = this[id]; int result;
        if (node.Op == IrOp.Read && node.Target is not null && Drives.TryGetValue(node.Target, out var driver)) result = Expand(driver.Value, visiting, depth + 1);
        else result = Make(node.Op, node.Type, node.Args.Select(a => Expand(a, visiting, depth + 1)).ToArray(), node.Target, node.Bits, node.High, node.Low);
        visiting.Remove(id); expanded[id] = result; return result;
    }
    internal IReadOnlySet<string> Leaves(int id)
    {
        Tick(); id = Expand(id); if (leaves.TryGetValue(id, out var cached)) return cached;
        var node = this[id]; var result = new HashSet<string>(StringComparer.Ordinal);
        if (node.Op is IrOp.Read or IrOp.Q && node.Target is not null) result.Add(node.Target);
        foreach (int arg in node.Args) result.UnionWith(Leaves(arg));
        leaves[id] = result; return result;
    }
    internal bool Contains(int root, int expected)
    {
        Tick(); root = Expand(root); if (root == expected) return true;
        foreach (int arg in this[root].Args) if (Contains(arg, expected)) return true;
        return false;
    }
}
