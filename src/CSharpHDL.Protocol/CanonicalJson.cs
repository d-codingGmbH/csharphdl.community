using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CSharpHDL.Protocol;

public sealed class ProtocolContractException : Exception
{
    public ProtocolContractException(string code, string message) : base(message) => Code = code;
    public string Code { get; }
}

/// <summary>Bounded immutable JSON and portable canonical identity; never executes serialized code.</summary>
public static class CanonicalJson
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static JsonElement Parse(ReadOnlyMemory<byte> utf8, int maxBytes = 1_048_576)
        => Parse(utf8, maxBytes, CancellationToken.None);

    public static JsonElement Parse(ReadOnlyMemory<byte> utf8, int maxBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxBytes < 1 || utf8.Length > maxBytes) throw Error("PayloadLimit", "JSON payload exceeds its explicit byte budget.");
        try
        {
            var reader = new Utf8JsonReader(utf8.Span, new JsonReaderOptions { MaxDepth = 32 });
            var objects = new Stack<HashSet<string>>();
            int tokens = 0;
            while (reader.Read())
            {
                if ((++tokens & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (reader.TokenType == JsonTokenType.StartObject) objects.Push(new(StringComparer.Ordinal));
                else if (reader.TokenType == JsonTokenType.EndObject) objects.Pop();
                else if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    string name = reader.GetString()!;
                    _ = StrictUtf8.GetByteCount(name);
                    if (!objects.Peek().Add(name)) throw Error("DuplicateField", "Duplicate JSON fields are not admitted.");
                }
                else if (reader.TokenType == JsonTokenType.String) _ = StrictUtf8.GetByteCount(reader.GetString()!);
                else if (reader.TokenType == JsonTokenType.Number)
                {
                    if (!reader.TryGetInt64(out long number) || reader.GetRawNumber() != number.ToString(CultureInfo.InvariantCulture))
                        throw Error("NumberEncoding", "Only canonical bounded integer JSON numbers are admitted; exact times/seeds use strings.");
                }
            }
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 32 });
            cancellationToken.ThrowIfCancellationRequested();
            return document.RootElement.Clone();
        }
        catch (ProtocolContractException) { throw; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or EncoderFallbackException or DecoderFallbackException or ArgumentException)
        { throw Error("MalformedJson", "Malformed JSON/Unicode payload."); }
    }

    public static JsonElement Parse(string json, int maxBytes = 1_048_576)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > maxBytes) throw Error("PayloadLimit", "JSON payload exceeds its explicit byte budget.");
        try { return Parse(StrictUtf8.GetBytes(json), maxBytes); }
        catch (EncoderFallbackException) { throw Error("MalformedJson", "Malformed JSON/Unicode payload."); }
    }

    public static string Canonical(JsonElement value, string? omitRootField = null)
    {
        var output = new StringBuilder();
        Write(value, output, omitRootField);
        return output.ToString();
    }

    public static string Hash(JsonElement value, string? omitRootField = null)
        => Hash(value, omitRootField, CancellationToken.None);

    public static string Hash(JsonElement value, string? omitRootField, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> bytes = stackalloc byte[8192];
        var output = new Utf8Sink(hash, null, bytes, cancellationToken);
        WriteCanonicalBytes(value, ref output, omitRootField); output.Flush();
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>Write exact canonical ASCII/UTF8 bytes without flushing or closing the caller's stream.</summary>
    public static void WriteCanonicalUtf8(JsonElement value, Stream stream, string? omitRootField = null)
        => WriteCanonicalUtf8(value, stream, omitRootField, CancellationToken.None);

    public static void WriteCanonicalUtf8(JsonElement value, Stream stream, string? omitRootField, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> bytes = stackalloc byte[8192];
        var output = new Utf8Sink(null, stream, bytes, cancellationToken);
        WriteCanonicalBytes(value, ref output, omitRootField); output.Flush();
    }

    public static long CountCanonicalUtf8(JsonElement value)
        => CountCanonicalUtf8(value, CancellationToken.None);

    public static long CountCanonicalUtf8(JsonElement value, CancellationToken cancellationToken)
    {
        Span<byte> bytes = stackalloc byte[8192];
        var output = new Utf8Sink(null, null, bytes, cancellationToken);
        WriteCanonicalBytes(value, ref output, null);
        output.Flush();
        return output.BytesWritten;
    }

    // Canonical/Quote remain the independent compatibility oracle for both streaming destinations.
    private ref struct Utf8Sink
    {
        private readonly IncrementalHash? hash;
        private readonly Stream? stream;
        private readonly Span<byte> buffer;
        private readonly CancellationToken cancellationToken;
        private int length;
        internal long BytesWritten { get; private set; }
        internal Utf8Sink(IncrementalHash? hash, Stream? stream, Span<byte> buffer, CancellationToken cancellationToken)
        { this.hash = hash; this.stream = stream; this.buffer = buffer; this.cancellationToken = cancellationToken; length = 0; }
        internal void Append(char ascii)
        {
            if (length == buffer.Length) Flush();
            buffer[length++] = (byte)ascii;
        }
        internal void Ascii(scoped ReadOnlySpan<char> text)
        { foreach (char value in text) Append(value); }
        internal void Flush()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (length == 0) return;
            if (hash is not null) hash.AppendData(buffer[..length]);
            else stream?.Write(buffer[..length]);
            BytesWritten += length;
            length = 0;
        }
        internal void Quoted(string text)
        {
            _ = StrictUtf8.GetByteCount(text);
            Append('"');
            foreach (char value in text)
            {
                switch (value)
                {
                    case '"': Ascii("\\\""); break;
                    case '\\': Ascii("\\\\"); break;
                    case '\b': Ascii("\\b"); break;
                    case '\f': Ascii("\\f"); break;
                    case '\n': Ascii("\\n"); break;
                    case '\r': Ascii("\\r"); break;
                    case '\t': Ascii("\\t"); break;
                    default:
                        if (value is < ' ' or > '~')
                        {
                            const string digits = "0123456789abcdef";
                            Ascii("\\u"); Append(digits[(value >> 12) & 15]); Append(digits[(value >> 8) & 15]);
                            Append(digits[(value >> 4) & 15]); Append(digits[value & 15]);
                        }
                        else Append(value);
                        break;
                }
            }
            Append('"');
        }
    }

    private static void WriteCanonicalBytes(JsonElement value, ref Utf8Sink output, string? omit)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                output.Append('{'); bool first = true;
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (property.Name == omit) continue;
                    if (!first) output.Append(','); first = false;
                    output.Quoted(property.Name); output.Append(':'); WriteCanonicalBytes(property.Value, ref output, null);
                }
                output.Append('}'); break;
            case JsonValueKind.Array:
                output.Append('['); bool itemFirst = true;
                foreach (var item in value.EnumerateArray())
                { if (!itemFirst) output.Append(','); itemFirst = false; WriteCanonicalBytes(item, ref output, null); }
                output.Append(']'); break;
            case JsonValueKind.String: output.Quoted(value.GetString()!); break;
            case JsonValueKind.Number:
                if (!value.TryGetInt64(out long integer)) throw Error("NumberEncoding", "Canonical integer required.");
                Span<char> number = stackalloc char[20];
                integer.TryFormat(number, out int written, provider: CultureInfo.InvariantCulture);
                output.Ascii(number[..written]); break;
            case JsonValueKind.True: output.Ascii("true"); break;
            case JsonValueKind.False: output.Ascii("false"); break;
            case JsonValueKind.Null: output.Ascii("null"); break;
            default: throw Error("MalformedJson", "Undefined JSON data is not admitted.");
        }
    }

    public static JsonElement Seal(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || payload.TryGetProperty("recordIntegrity", out _))
            throw Error("Integrity", "Seal requires an object without an existing integrity field.");
        var fields = payload.EnumerateObject().Select(p => Quote(p.Name) + ":" + Canonical(p.Value)).ToList();
        fields.Add("\"recordIntegrity\":{\"algorithm\":\"sha256\",\"payloadHash\":\"" + Hash(payload) + "\"}");
        return Parse("{" + string.Join(',', fields) + "}");
    }

    public static void VerifyIntegrity(JsonElement value)
        => VerifyIntegrity(value, CancellationToken.None);

    public static void VerifyIntegrity(JsonElement value, CancellationToken cancellationToken)
    {
        if (!value.TryGetProperty("recordIntegrity", out var integrity) || integrity.GetProperty("algorithm").GetString() != "sha256" ||
            integrity.GetProperty("payloadHash").GetString() != Hash(value, "recordIntegrity", cancellationToken))
            throw Error("Integrity", "Record content identity does not match its complete payload.");
    }

    public static string Quote(string text)
    {
        _ = StrictUtf8.GetByteCount(text);
        var b = new StringBuilder("\"");
        foreach (char c in text)
        {
            b.Append(c switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\b' => "\\b", '\f' => "\\f", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t",
                _ when c is < ' ' or > '~' => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
                _ => c.ToString()
            });
        }
        return b.Append('"').ToString();
    }

    private static void Write(JsonElement value, StringBuilder output, string? omit)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                output.Append('{'); bool first = true;
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (property.Name == omit) continue;
                    if (!first) output.Append(','); first = false;
                    output.Append(Quote(property.Name)).Append(':'); Write(property.Value, output, null);
                }
                output.Append('}'); break;
            case JsonValueKind.Array:
                output.Append('['); bool itemFirst = true;
                foreach (var item in value.EnumerateArray()) { if (!itemFirst) output.Append(','); itemFirst = false; Write(item, output, null); }
                output.Append(']'); break;
            case JsonValueKind.String: output.Append(Quote(value.GetString()!)); break;
            case JsonValueKind.Number:
                if (!value.TryGetInt64(out long integer)) throw Error("NumberEncoding", "Canonical integer required.");
                output.Append(integer.ToString(CultureInfo.InvariantCulture)); break;
            case JsonValueKind.True: output.Append("true"); break;
            case JsonValueKind.False: output.Append("false"); break;
            case JsonValueKind.Null: output.Append("null"); break;
            default: throw Error("MalformedJson", "Undefined JSON data is not admitted.");
        }
    }

    internal static ProtocolContractException Error(string code, string text) => new(code, text);
}

internal static class ReaderNumber
{
    internal static string GetRawNumber(this ref Utf8JsonReader reader)
        => Encoding.UTF8.GetString(reader.ValueSpan);
}
