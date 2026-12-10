using System.Numerics;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

internal static class VerilogFixedPoint
{
    internal static string Name(IrExpression expression) => "fixed_" + expression.Id;

    internal static string Function(IrExpression expression, IrType operand)
    {
        var options = expression.FixedPoint!;
        var result = expression.Type;
        bool multiply = expression.Op == IrOp.FixedMultiply;
        bool subtract = expression.Op == IrOp.FixedSubtract;
        bool conversion = expression.Op == IrOp.FixedConvert;
        bool signed = operand.Signed || subtract;
        int raw = options.IntermediateWidth(expression.Op, operand.Width);
        int width = Math.Max(raw + 1, result.Width + 1);
        int shift = options.FractionShift(expression.Op);
        string name = Name(expression);
        var text = new StringBuilder();
        void Line(FormattableString line) => text.Append(line.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        string Expand(string variable)
        {
            string msb = operand.Signed ? $"{variable}[{operand.Width - 1}]" : "1'b0";
            return "{{" + (raw - operand.Width) + "{" + msb + "}}, " + variable + "}";
        }
        string Operand(string variable)
        {
            if (multiply) return operand.Signed ? "$signed(" + variable + ")" : variable;
            string extended = Expand(variable);
            return signed ? "$signed(" + extended + ")" : extended;
        }
        string exact = conversion ? Operand("a") : Operand("a") + (multiply ? " * " : subtract ? " - " : " + ") + Operand("b");
        Line($"function [{result.Width - 1}:0] {name};");
        Line($"  input [{operand.Width - 1}:0] a;");
        if (!conversion) Line($"  input [{operand.Width - 1}:0] b;");
        Line($"  reg {(signed ? "signed " : "")}[{raw - 1}:0] raw;");
        Line($"  reg signed [{width - 1}:0] scaled;");
        if (shift > 0) Line($"  reg [{width - 1}:0] magnitude, whole;");
        Line($"  begin");
        Line($"    raw = {exact};");
        string extendedRaw = signed ? "$signed(raw)" : "$signed({1'b0, raw})";
        Line($"    scaled = {extendedRaw};");
        if (shift < 0) Line($"    scaled = scaled <<< {-shift};");
        if (shift > 0)
        {
            Line($"    magnitude = scaled[{width - 1}] ? -scaled : scaled;");
            Line($"    whole = magnitude >> {shift};");
            if (options.Rounding == IrFixedRounding.NearestEven)
            {
                BigInteger half = BigInteger.One << (shift - 1);
                Line($"    if ((magnitude[{shift - 1}:0] > {shift}'d{half}) || ((magnitude[{shift - 1}:0] == {shift}'d{half}) && whole[0]))");
                Line($"      whole = whole + {width}'d1;");
            }
            Line($"    scaled = scaled[{width - 1}] ? -$signed(whole) : $signed(whole);");
        }
        string unknown = conversion ? "(^a === 1'bx)" : "((^a === 1'bx) || (^b === 1'bx))";
        Line($"    if {unknown} {name} = {{{result.Width}{{1'bx}}}};");
        if (options.Overflow == IrFixedOverflow.Saturate)
        {
            BigInteger half = BigInteger.One << (result.Width - 1);
            BigInteger high = (result.Signed ? half : half * 2) - 1;
            string low = result.Signed ? FormattableString.Invariant($"-{width}'sd{half}") : FormattableString.Invariant($"{width}'sd0");
            Line($"    else if (scaled < {low}) {name} = {result.Width}'d{(result.Signed ? half : 0)};");
            Line($"    else if (scaled > {width}'sd{high}) {name} = {result.Width}'d{high};");
        }
        Line($"    else {name} = scaled[{result.Width - 1}:0];");
        Line($"  end");
        Line($"endfunction");
        return text.ToString();
    }
}
