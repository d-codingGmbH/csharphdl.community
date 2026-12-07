using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

internal sealed record VerilogResolvedLogicGuard(IrExpression Expression, string Value, string Enable, int Width, string Code, string Symbol)
{
    internal string Deferred => VerilogResolvedLogicGuards.Code(Expression, Value, Width, Code, Symbol, Enable);
    internal string EdgeCheck => "`ifndef SYNTHESIS\nif ((" + Enable + ") && ((^" + Value + ") === 1'bx)) $fatal(1, \"CHDL_M31_REFUSAL|" + Code + "|" + Expression.Id + "|%b\", " + Value + ");\n`endif\n";
}

internal static class VerilogResolvedLogicGuards
{
    // Explicit initial scheduling covers constant invalid expressions. Snapshot
    // values and path enable together in NBA; no physical delay is introduced.
    internal static string Code(IrElement at, string value, int width, string code, string symbol, string enable = "1'b1")
    {
        string name = "g_" + IrIdentity.Hash("m31-verilog-guard-v1\n" + at.Id + "\n" + symbol);
        return "`ifndef SYNTHESIS\nreg [" + (width - 1) + ":0] " + name + "_value;\nreg " + name + "_enabled, " + name + "_ready;\n" +
            "initial begin " + name + "_ready = 1'b0; " + name + "_value <= " + value + "; " + name + "_enabled <= (" + enable + "); " + name + "_ready <= 1'b1; end\n" +
            "always @(" + value + " or " + enable + ") begin " + name + "_value <= " + value + "; " + name + "_enabled <= (" + enable + "); end\n" +
            "always @(" + name + "_value or " + name + "_enabled or " + name + "_ready) begin\n" +
            "  if ((" + name + "_ready === 1'b1) && (" + name + "_enabled === 1'b1) && ((^" + name + "_value) === 1'bx)) $fatal(1, \"CHDL_M31_REFUSAL|" + code + "|" + at.Id + "|%b\", " + name + "_value);\nend\n`endif\n";
    }
}
