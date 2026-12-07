using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public sealed class ResolvedLogicConversionLoss
{
    internal ResolvedLogicConversionLoss(int index, int width, char source, char target)
    { StringIndex = index; BitIndex = width - 1 - index; SourceSymbol = source; TargetSymbol = target; }
    public int StringIndex { get; }
    public int BitIndex { get; }
    public char SourceSymbol { get; }
    public char TargetSymbol { get; }
    public string Reason => "InformationNotRepresentableInTarget";
}

public sealed class ResolvedLogicConversionFailure
{
    internal ResolvedLogicConversionFailure(string code, string message, int? index, int width, char? symbol)
    { Code = code; Message = message; FirstStringIndex = index; BitIndex = index is null ? null : width - 1 - index; Symbol = symbol; }
    public string Code { get; }
    public string Message { get; }
    public int? FirstStringIndex { get; }
    public int? BitIndex { get; }
    public char? Symbol { get; }
}

/// <summary>Pure checked value data. This result grants no source admission or
/// consent to a lossy source boundary.</summary>
public sealed class ResolvedLogicConversionResult
{
    internal ResolvedLogicConversionResult(IrType sourceType, string rawBits, IrType targetType, ResolvedLogicConversionMode mode, string? xmap,
        RuntimeValue? value, IEnumerable<ResolvedLogicConversionLoss>? losses = null, ResolvedLogicConversionFailure? failure = null)
    {
        if (failure is null && value is null || failure is not null && value is not null)
            throw new ArgumentException("A conversion result has either a complete value or one refusal, never both or neither.");
        SourceType = sourceType; RawBits = rawBits; TargetType = targetType; Mode = mode; Xmap = xmap;
        Value = failure is null ? value : null; Failure = failure;
        Losses = Array.AsReadOnly(failure is null ? (losses ?? []).ToArray() : []);
    }
    public string Status => IsSuccess ? "Succeeded" : "Rejected";
    public bool IsSuccess => Failure is null;
    public IrType SourceType { get; }
    public string RawBits { get; }
    public IrType TargetType { get; }
    public ResolvedLogicConversionMode Mode { get; }
    public string? Xmap { get; }
    public RuntimeValue? Value { get; }
    public IReadOnlyList<ResolvedLogicConversionLoss> Losses { get; }
    public ResolvedLogicConversionFailure? Failure { get; }
    internal long StoredBits => RawBits.Length + (Value?.Type.Width ?? 0) + Losses.Count * 66L;
}

public static partial class RuntimeValues
{
    public static ResolvedLogicConversionResult ConvertM31(RuntimeValue raw, IrType targetType, ResolvedLogicConversionMode mode,
        string? xmap = null, RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return ConvertM31(raw.Type, raw.Bits, targetType, mode, xmap, limits, cancellationToken);
    }

    public static ResolvedLogicConversionResult ConvertM31(IrType sourceType, string rawBits, IrType targetType, ResolvedLogicConversionMode mode,
        string? xmap = null, RuntimeLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceType); ArgumentNullException.ThrowIfNull(rawBits); ArgumentNullException.ThrowIfNull(targetType);
        limits ??= RuntimeLimits.ForM31(); CheckCancellation(cancellationToken);
        if (rawBits.Length > limits.MaxWidth || rawBits.Length + 2L * Math.Max(0, targetType.Width) > limits.MaxStoredBits || rawBits.Length + 2L * Math.Max(0, targetType.Width) > limits.MaxWork)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Checked boundary input/result exceeds its finite value budget.");
        ResolvedLogicConversionResult Reject(string code, string message, int? index = null, char? symbol = null)
            => new(sourceType, rawBits, targetType, mode, xmap, null, failure: new(code, message, index, rawBits.Length, symbol));
        if (sourceType.Width is < 1 or > 8 || targetType.Width is < 1 or > 8) return Reject("WidthLimit", "Named conversion widths are1..8.");
        if (sourceType.Width != targetType.Width || rawBits.Length != sourceType.Width) return Reject("WidthMismatch", "Conversion preserves exact width and MSB-first order.");
        if (sourceType.Signed || targetType.Signed) return Reject("SignedConversionUnsupported", "Named M31 conversions do not change or admit signed values.");
        string Alphabet(IrType type) => type.Domain switch
        { IrDomain.Binary2 => "01", IrDomain.Logic4 or IrDomain.Bits4 => "01XZ", IrDomain.StdLogic9 => "UX01ZWLH-", _ => "" };
        string source = Alphabet(sourceType), target = Alphabet(targetType);
        if (source.Length == 0 || target.Length == 0 || source == target || sourceType.Domain == IrDomain.Logic4 && sourceType.Width != 1 || targetType.Domain == IrDomain.Logic4 && targetType.Width != 1)
            return Reject("UnsupportedConversion", "Select one of the six explicit two/four/nine-state directions.");
        if (mode is not (ResolvedLogicConversionMode.Strict or ResolvedLogicConversionMode.Lossy)) return Reject("UnsupportedConversionMode", "Explicit Strict or Lossy mode is required.");
        if (mode == ResolvedLogicConversionMode.Lossy && targetType.Domain == IrDomain.Binary2)
        { if (xmap is not ("0" or "1")) return Reject("ExplicitXmapRequired", "Lossy binary conversion requires caller-selected xmap0 or xmap1."); }
        else if (xmap is not null) return Reject("UnexpectedXmap", "This explicit conversion mode forbids xmap.");
        var output = new char[rawBits.Length]; var losses = new List<ResolvedLogicConversionLoss>();
        for (int index = 0; index < rawBits.Length; index++)
        {
            CheckCancellation(cancellationToken); char symbol = rawBits[index];
            if (source.IndexOf(symbol) < 0) return Reject("InvalidSymbol", "Raw input contains a symbol outside its exact source domain.", index, symbol);
            char mapped;
            if (target.IndexOf(symbol) >= 0) mapped = symbol;
            else if (mode == ResolvedLogicConversionMode.Strict) return Reject("UnrepresentableSymbol", "Strict conversion refuses the first nonrepresentable source symbol.", index, symbol);
            else if (targetType.Domain == IrDomain.Binary2) mapped = symbol == 'L' ? '0' : symbol == 'H' ? '1' : xmap![0];
            else mapped = "XX01ZX01X"["UX01ZWLH-".IndexOf(symbol)];
            output[index] = mapped;
            if (mapped != symbol) losses.Add(new(index, rawBits.Length, symbol, mapped));
        }
        if (rawBits.Length + (long)output.Length + losses.Count * 66L > limits.MaxStoredBits || rawBits.Length + (long)output.Length + losses.Count > limits.MaxWork)
            throw new RuntimeException(RuntimeFailure.ResourceLimit, "Complete conversion/loss receipt exceeds its finite value budget.");
        CheckCancellation(cancellationToken);
        return new(sourceType, rawBits, targetType, mode, xmap, RuntimeValue.CreateM31(targetType, new string(output), limits, cancellationToken), losses);
    }
}
