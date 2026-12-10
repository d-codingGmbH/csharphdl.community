using System.Text;

namespace CSharpHDL.Eda;

// Deliberately a bounded data grammar, not Tcl, Verilog or a general SDF evaluator.
internal sealed record Ecp5SdfNode(string? Atom, IReadOnlyList<Ecp5SdfNode> Items)
{
    internal string Tag => Items.Count > 0 ? Items[0].Word : "";
    internal string Word => Atom ?? throw Ecp5TimingWire.Error("SdfShape", "/sdf", "Scalar SDF token required.");
    internal void Shape(int count) { if (Items.Count != count) throw Ecp5TimingWire.Error("SdfShape", "/sdf/" + Tag, "Unexpected SDF arity."); }
    internal Ecp5SdfNode One(string tag)
    {
        var matches = Items.Skip(1).Where(x => x.Tag == tag).ToArray();
        if (matches.Length != 1) throw Ecp5TimingWire.Error("SdfShape", "/sdf/" + tag, "Exactly one SDF statement required.");
        return matches[0];
    }
    internal void Only(params string[] tags)
    {
        if (Items.Skip(1).Any(x => x.Atom is not null || !tags.Contains(x.Tag, StringComparer.Ordinal)))
            throw Ecp5TimingWire.Error("SdfUnsupported", "/sdf/" + Tag, "Unsupported SDF statement.");
        foreach (string tag in tags.Where(x => x is not ("CELL" or "IOPATH" or "INTERCONNECT" or "SETUPHOLD")))
            if (Items.Skip(1).Count(x => x.Tag == tag) > 1) throw Ecp5TimingWire.Error("SdfDuplicate", "/sdf/" + tag, "Duplicate statement.");
    }
}

internal static class Ecp5Sdf
{
    internal static Ecp5SdfNode Parse(string text, int maxTokens = 200000, CancellationToken token = default)
    {
        int index = 0, work = 0;
        void Space() { while (index < text.Length && char.IsWhiteSpace(text[index])) index++; }
        Ecp5SdfNode Read(int depth)
        {
            if (depth > 32 || ++work > maxTokens) throw Ecp5TimingWire.Error("SdfLimit", "/sdf", "SDF depth/token budget exceeded.");
            if ((work & 4095) == 0) token.ThrowIfCancellationRequested();
            Space();
            if (index >= text.Length || text[index] == ')') throw Ecp5TimingWire.Error("SdfShape", "/sdf", "Unexpected SDF end.");
            if (text[index] == '(')
            {
                index++; var list = new List<Ecp5SdfNode>(); Space();
                while (index < text.Length && text[index] != ')') { list.Add(Read(depth + 1)); Space(); }
                if (index >= text.Length || list.Count == 0) throw Ecp5TimingWire.Error("SdfShape", "/sdf", "Unclosed or empty SDF list.");
                index++; return new(null, list);
            }
            var word = new StringBuilder(); bool quoted = text[index] == '"'; if (quoted) index++;
            bool closed = !quoted;
            while (index < text.Length)
            {
                char c = text[index];
                if (quoted && c == '"') { index++; closed = true; break; }
                if (!quoted && (char.IsWhiteSpace(c) || c is '(' or ')')) break;
                index++;
                if (c == '\\')
                { if (index >= text.Length) throw Ecp5TimingWire.Error("SdfShape", "/sdf", "Truncated escape."); c = text[index++]; }
                if (char.IsControl(c) || word.Length >= 1024) throw Ecp5TimingWire.Error("SdfLimit", "/sdf", "Invalid or excessive SDF token.");
                word.Append(c);
            }
            if (!closed || word.Length == 0) throw Ecp5TimingWire.Error("SdfShape", "/sdf", "Invalid SDF token.");
            return new(word.ToString(), []);
        }
        token.ThrowIfCancellationRequested();
        var root = Read(0); Space();
        if (index != text.Length || root.Tag != "DELAYFILE") throw Ecp5TimingWire.Error("SdfShape", "/sdf", "One complete DELAYFILE required.");
        return root;
    }

    internal static (decimal Min, decimal Max) Range(Ecp5SdfNode node)
    {
        node.Shape(1); var parts = node.Items[0].Word.Split(':');
        if (parts.Length != 3) throw Ecp5TimingWire.Error("SdfRange", "/sdf", "Complete min:typ:max triple required.");
        decimal[] values = parts.Select(x => Ecp5TimingWire.Number(x)).ToArray();
        if (values[0] > values[1] || values[1] > values[2]) throw Ecp5TimingWire.Error("SdfRange", "/sdf", "Ordered delay triple required.");
        return (values[0], values[2]);
    }
    internal static (decimal Min, decimal Max) Both(Ecp5SdfNode rise, Ecp5SdfNode fall)
    { var a = Range(rise); var b = Range(fall); return (Math.Min(a.Min, b.Min), Math.Max(a.Max, b.Max)); }
}
