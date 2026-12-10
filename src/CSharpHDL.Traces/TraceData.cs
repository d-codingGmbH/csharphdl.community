using System.Globalization;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Traces;

public enum TraceOperationResult
{
    Succeeded, InvalidRequest, Stale, Unsupported, NotFound, NotCaptured, Incomplete,
    ResourceLimit, Canceled, Unavailable, ForeignContext, IntegrityMismatch
}

public sealed class TraceContractException : Exception
{
    public TraceContractException(string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest) : base(message)
    { Code = code; Outcome = outcome; }
    public string Code { get; }
    public TraceOperationResult Outcome { get; }
}

/// <summary>Exact canonical unsigned femtoseconds. Never passes through double/decimal.</summary>
public readonly record struct TraceTime(UInt128 Femtoseconds) : IComparable<TraceTime>
{
    public static TraceTime Parse(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 39 || text.Length > 1 && text[0] == '0' ||
            text.Any(c => c is < '0' or > '9') || !UInt128.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw new TraceContractException("InvalidTime", "Canonical UInt128 decimal femtoseconds required.");
        return new(value);
    }
    public int CompareTo(TraceTime other) => Femtoseconds.CompareTo(other.Femtoseconds);
    public override string ToString() => Femtoseconds.ToString(CultureInfo.InvariantCulture);
}

public sealed record TraceValue
{
    public TraceValue(int width, bool signed, string domain, string bits)
    {
        if (width is < 1 or > 4096 || bits is null || bits.Length != width || bits.Any(c => c is not ('0' or '1' or 'X' or 'Z')) ||
            domain is not ("Bits4" or "Logic4" or "Predicate") || domain is "Logic4" or "Predicate" && (width != 1 || signed) ||
            domain == "Predicate" && bits.Any(c => c is not ('0' or '1')))
            throw new TraceContractException("ValueType", "Exact width/sign/domain/01XZ value required.");
        Width = width; Signed = signed; Domain = domain; Bits = bits;
    }
    public int Width { get; }
    public bool Signed { get; }
    public string Domain { get; }
    public string Bits { get; }
    public static TraceValue FromJson(JsonElement v) => new(v.GetProperty("width").GetInt32(), v.GetProperty("signed").GetBoolean(), v.GetProperty("domain").GetString()!, v.GetProperty("bits").GetString()!);
}

public sealed record TraceSourceSpan
{
    public TraceSourceSpan(string path, string hash, int sourceUtf16Length, int start, int length)
        : this(path, hash, sourceUtf16Length, start, length, 1048576) { }

    private TraceSourceSpan(string path, string hash, int sourceUtf16Length, int start, int length, int maximumSourceUtf16Length)
    {
        TraceWire.CheckPath(path);
        if (maximumSourceUtf16Length is < 1 or > 8388608 || !TraceWire.IsHash(hash) ||
            sourceUtf16Length < 0 || sourceUtf16Length > maximumSourceUtf16Length || start < 0 || length < 0 ||
            start > sourceUtf16Length || length > sourceUtf16Length - start)
            throw new TraceContractException("SourceSpan", "Exact logical source hash and bounded UTF-16 span required.");
        Path = path; Hash = hash; SourceUtf16Length = sourceUtf16Length; Start = start; Length = length;
    }
    public string Path { get; }
    public string Hash { get; }
    public int SourceUtf16Length { get; }
    public int Start { get; }
    public int Length { get; }
    public static TraceSourceSpan FromJson(JsonElement v) => new(v.GetProperty("path").GetString()!, v.GetProperty("hash").GetString()!, v.GetProperty("sourceUtf16Length").GetInt32(), v.GetProperty("start").GetInt32(), v.GetProperty("length").GetInt32());
    public static TraceSourceSpan FromJson(JsonElement v, int maximumSourceUtf16Length)
        => new(v.GetProperty("path").GetString()!, v.GetProperty("hash").GetString()!, v.GetProperty("sourceUtf16Length").GetInt32(),
            v.GetProperty("start").GetInt32(), v.GetProperty("length").GetInt32(), maximumSourceUtf16Length);
}

/// <summary>Immutable validated data; parsing/sealing alone grants no owned artifact authority.</summary>
public sealed class TraceDocument
{
    internal TraceDocument(string schema, JsonElement value) { Schema = schema; Data = value.Clone(); Identity = CanonicalJson.Hash(Data); }
    public string Schema { get; }
    public JsonElement Data { get; }
    public string Identity { get; }
    public string Json => CanonicalJson.Canonical(Data);
}
