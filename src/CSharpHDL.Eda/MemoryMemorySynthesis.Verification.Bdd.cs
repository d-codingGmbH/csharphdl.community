namespace CSharpHDL.Eda;

public static partial class MemorySynthesisVerification
{
    // A finite canonical Boolean DAG proves endpoint identities for every binary
    // input combination. It does not model a DP16KD or claim mapped behavior.
    private sealed class BooleanGraph(VerificationBudget budget)
    {
        private readonly record struct Node(int Variable, int Low, int High);
        private readonly List<Node> nodes = [new(int.MaxValue, 0, 0), new(int.MaxValue, 1, 1)];
        private readonly Dictionary<Node, int> unique = [];
        private readonly Dictionary<(int Condition, int True, int False), int> cache = [];
        internal int Variable(int variable) => Make(variable, 0, 1);
        internal int Not(int value) => If(value, 0, 1);
        internal int And(int a, int b) => If(a, b, 0);
        internal int Or(int a, int b) => If(a, 1, b);
        internal int Xor(int a, int b) => If(a, Not(b), b);
        internal int If(int condition, int whenTrue, int whenFalse) => Select(condition, whenTrue, whenFalse, 0);
        private int Make(int variable, int low, int high)
        {
            budget.Charge();
            if (low == high) return low;
            var node = new Node(variable, low, high);
            if (unique.TryGetValue(node, out int prior)) return prior;
            Require(nodes.Count < 100000, "ControlConeLimit");
            int result = nodes.Count; nodes.Add(node); unique.Add(node, result); return result;
        }
        private int Select(int condition, int whenTrue, int whenFalse, int depth)
        {
            budget.Charge(); Require(depth <= 128, "ControlConeDepth");
            if (condition == 1 || whenTrue == whenFalse) return whenTrue;
            if (condition == 0) return whenFalse;
            if (whenTrue == 1 && whenFalse == 0) return condition;
            var key = (condition, whenTrue, whenFalse);
            if (cache.TryGetValue(key, out int prior)) return prior;
            int variable = Math.Min(nodes[condition].Variable, Math.Min(nodes[whenTrue].Variable, nodes[whenFalse].Variable));
            int Part(int id, bool high) => nodes[id].Variable == variable ? high ? nodes[id].High : nodes[id].Low : id;
            int low = Select(Part(condition, false), Part(whenTrue, false), Part(whenFalse, false), depth + 1);
            int high = Select(Part(condition, true), Part(whenTrue, true), Part(whenFalse, true), depth + 1);
            int result = Make(variable, low, high);
            Require(cache.Count < 200000, "ControlConeLimit"); cache.Add(key, result); return result;
        }
        internal int Lut(int initialization, IReadOnlyList<int> input)
        {
            Require(input.Count == 4, "LutInputShape");
            int SelectBit(int level, int index)
                => level < 0 ? initialization >> index & 1 : If(input[level], SelectBit(level - 1, index | 1 << level), SelectBit(level - 1, index));
            return SelectBit(3, 0);
        }
    }
}
