using System.Text;
using System.Text.RegularExpressions;

namespace CSharpHDL.Vhdl;

public sealed record VhdlHelperRegion(string Function, string File, string Hash, int StartByte, int LengthBytes, int Line, int Column);

/// <summary>Compiled immutable versioned native helper text. Loading it launches no tools.</summary>
public static class VhdlHelpers
{
    public const string Version = "m09-vhdl-native-rules-v1";
    public static GeneratedVhdlFile File { get; } = Read();
    public static string Text => Encoding.UTF8.GetString(File.GetBytes());
    public static IReadOnlyList<VhdlHelperRegion> Regions { get; } = Describe();
    private static GeneratedVhdlFile Read()
    {
        using var stream = typeof(VhdlHelpers).Assembly.GetManifestResourceStream("CSharpHDL.Vhdl.Rules.v1.vhd") ?? throw new InvalidOperationException("Compiled VHDL helper resource missing.");
        if (stream.Length > 65536) throw new InvalidOperationException("VHDL helper resource cap.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes); return new("rtl/chdl_rules.vhd", bytes.ToArray());
    }
    private static IReadOnlyList<VhdlHelperRegion> Describe()
    {
        string text = Text; int body = text.IndexOf("package body chdl_rules is", StringComparison.Ordinal);
        var rows = new List<VhdlHelperRegion>();
        foreach (Match m in Regex.Matches(text[body..], @"(?m)^  function (chdl_[a-z_]+)\("))
        {
            int start = body + m.Index, end = text.IndexOf("end function;", start, StringComparison.Ordinal) + "end function;".Length;
            if (end < start) throw new InvalidOperationException("Incomplete compiled VHDL helper.");
            rows.Add(new(m.Groups[1].Value, File.Path, File.Hash, Encoding.UTF8.GetByteCount(text[..start]), Encoding.UTF8.GetByteCount(text[start..end]), text[..start].Count(c => c == '\n') + 1, 1));
        }
        return Array.AsReadOnly(rows.ToArray());
    }
}
