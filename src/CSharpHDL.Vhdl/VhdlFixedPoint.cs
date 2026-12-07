using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

internal static class VhdlFixedPoint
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
        string Operand(string variable)
        {
            string word = operand.Signed ? "signed(" + variable + ")" : "unsigned(" + variable + ")";
            if (multiply) return word;
            string extended = FormattableString.Invariant($"resize({word}, {raw})");
            return subtract && !operand.Signed ? "signed(" + extended + ")" : extended;
        }
        string exact = conversion ? Operand("a") : Operand("a") + (multiply ? " * " : subtract ? " - " : " + ") + Operand("b");
        string unknown = conversion ? "is_x(a)" : "is_x(a) or is_x(b)";
        Line($"  function {name}({(conversion ? "a" : "a, b")}: std_ulogic_vector) return std_ulogic_vector is");
        Line($"    variable raw: {(signed ? "signed" : "unsigned")}({raw - 1} downto 0);");
        Line($"    variable scaled: signed({width - 1} downto 0);");
        Line($"    variable result_bits: std_ulogic_vector({result.Width - 1} downto 0);");
        if (shift > 0) Line($"    variable magnitude, whole: unsigned({width - 1} downto 0);");
        Line($"  begin");
        Line($"    if {unknown} then result_bits := (others => 'X'); return result_bits; end if;");
        Line($"    raw := {exact};");
        Line($"    scaled := {(signed ? FormattableString.Invariant($"resize(raw, {width})") : FormattableString.Invariant($"signed(resize(raw, {width}))"))};");
        if (shift < 0) Line($"    scaled := shift_left(scaled, {-shift});");
        if (shift > 0)
        {
            Line($"    if scaled({width - 1}) = '1' then magnitude := unsigned(-scaled); else magnitude := unsigned(scaled); end if;");
            Line($"    whole := shift_right(magnitude, {shift});");
            if (options.Rounding == IrFixedRounding.NearestEven)
            {
                string half = "\"1" + new string('0', shift - 1) + "\"";
                Line($"    if magnitude({shift - 1} downto 0) > unsigned'({half}) or (magnitude({shift - 1} downto 0) = unsigned'({half}) and whole(0) = '1') then");
                Line($"      whole := whole + 1;");
                Line($"    end if;");
            }
            Line($"    if scaled({width - 1}) = '1' then scaled := -signed(whole); else scaled := signed(whole); end if;");
        }
        if (options.Overflow == IrFixedOverflow.Saturate)
        {
            string low = result.Signed ? "1" + new string('0', result.Width - 1) : new string('0', result.Width);
            string high = result.Signed ? "0" + new string('1', result.Width - 1) : new string('1', result.Width);
            string lowExtended = new string(low[0], width - result.Width) + low;
            string highExtended = new string('0', width - result.Width) + high;
            Line($"    if scaled < signed'(\"{lowExtended}\") then return std_ulogic_vector'(\"{low}\"); end if;");
            Line($"    if scaled > signed'(\"{highExtended}\") then return std_ulogic_vector'(\"{high}\"); end if;");
        }
        Line($"    return std_ulogic_vector(scaled({result.Width - 1} downto 0));");
        Line($"  end function;");
        return text.ToString();
    }
}
