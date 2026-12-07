using System.Globalization;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

/// <summary>Basic lowercase ASCII identifiers, never escaped VHDL or a display-name binding.</summary>
internal static class VhdlNames
{
    internal static string Stem(string input)
    {
        var text = new StringBuilder();
        foreach (char c in input)
        {
            string part = c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c.ToString() :
                c is >= 'A' and <= 'Z' ? ((char)(c + ('a' - 'A'))).ToString() : "u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture);
            if (text.Length + part.Length > 40) break;
            text.Append(part);
        }
        return text.Length == 0 ? "node" : text.ToString();
    }
    internal static string For(string kind, IrElement element) => kind + "_" + Stem(element.Instance + "_" + element.Key.Split('.').Last()) + "_" + element.Id;
}

/// <summary>Native type and canonical descending bit significance; no bounded integer representation.</summary>
public sealed record VhdlTypePlan
{
    internal VhdlTypePlan(IrType type, bool m31 = false)
    {
        Width = type.Width; Signed = type.Signed; Domain = type.Domain;
        Declaration = m31 && type.Domain == IrDomain.StdLogic9 ? "std_logic_vector(" + (Width - 1).ToString(CultureInfo.InvariantCulture) + " downto 0)" : type.Domain switch { IrDomain.Logic4 => "std_ulogic", IrDomain.Predicate => "boolean", _ => "std_ulogic_vector(" + (Width - 1).ToString(CultureInfo.InvariantCulture) + " downto 0)" };
    }
    public int Width { get; }
    public bool Signed { get; }
    public IrDomain Domain { get; }
    public string Declaration { get; }
    public int Left => Width - 1;
    public int Right => 0;
    public string Direction => "downto";
    public string NumericView => Signed ? "signed" : "unsigned";
}

public sealed record VhdlDesignUnit(string File, string Name, string Kind);
