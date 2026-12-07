using System.Text;
using System.Text.RegularExpressions;
using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

/// <summary>Separate immutable M15 helper package; the accepted schema-1 helper stays unchanged.</summary>
public static class VhdlStructuredHelpers
{
    public const string Version = "m15-vhdl-native-rules-v1";
    public static GeneratedVhdlFile File { get; } = Read();
    public static string Text => Encoding.UTF8.GetString(File.GetBytes());
    public static IReadOnlyList<VhdlHelperRegion> Regions { get; } = Describe();

    private static GeneratedVhdlFile Read()
    {
        using var stream = typeof(VhdlStructuredHelpers).Assembly.GetManifestResourceStream("CSharpHDL.Vhdl.Structured.Rules.v1.vhd")
            ?? throw new InvalidOperationException("Compiled M15 VHDL helper resource missing.");
        if (stream.Length > 65536) throw new InvalidOperationException("M15 VHDL helper resource cap.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes);
        return new("rtl/chdl_m15_rules.vhd", bytes.ToArray());
    }
    private static IReadOnlyList<VhdlHelperRegion> Describe()
    {
        string text = Text; int body = text.IndexOf("package body chdl_m15_rules is", StringComparison.Ordinal);
        if (body < 0) throw new InvalidOperationException("Compiled M15 helper body missing.");
        var rows = new List<VhdlHelperRegion>();
        foreach (Match match in Regex.Matches(text[body..], @"(?m)^  function (chdl_[a-z0-9_]+)\("))
        {
            int start = body + match.Index, end = text.IndexOf("end function;", start, StringComparison.Ordinal);
            if (end < start) throw new InvalidOperationException("Incomplete compiled M15 VHDL helper.");
            end += "end function;".Length;
            rows.Add(new(match.Groups[1].Value, File.Path, File.Hash, Encoding.UTF8.GetByteCount(text[..start]),
                Encoding.UTF8.GetByteCount(text[start..end]), text[..start].Count(c => c == '\n') + 1, 1));
        }
        return Array.AsReadOnly(rows.ToArray());
    }
    internal static IEnumerable<VhdlHelperRegion> ForOperation(IrOp operation)
    {
        string[] names = operation switch
        {
            IrOp.MultiplyFull => ["chdl_m15_multiply_full", "chdl_m15_binary"],
            IrOp.MultiplyNarrow => ["chdl_m15_multiply_narrow", "chdl_m15_multiply_full", "chdl_m15_binary"],
            IrOp.ShiftLeft => ["chdl_m15_shift_left", "chdl_m15_distance", "chdl_m15_binary"],
            IrOp.LogicalShiftRight => ["chdl_m15_logical_shift_right", "chdl_m15_distance", "chdl_m15_binary"],
            IrOp.ArithmeticShiftRight => ["chdl_m15_arithmetic_shift_right", "chdl_m15_distance", "chdl_m15_binary"],
            _ => []
        };
        return Regions.Where(region => names.Contains(region.Function, StringComparer.Ordinal));
    }
}
