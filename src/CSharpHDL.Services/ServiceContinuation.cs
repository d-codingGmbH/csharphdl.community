using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

/// <summary>Session-owned continuation; binds the complete query and immutable context.</summary>
public sealed class ServiceContinuation
{
    private readonly byte[] key;
    public ServiceContinuation() => key = RandomNumberGenerator.GetBytes(32);
    public string Create(string contextId, string queryIdentity, string nextOrdinal)
    {
        CheckHash(contextId); CheckHash(queryIdentity); CheckOrdinal(nextOrdinal);
        var payload = CanonicalJson.Parse(JsonSerializer.Serialize(new
        { schema = "chdl.services.cursor.v1", contextId, queryIdentity, nextOrdinal }));
        byte[] bytes = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(payload));
        return Encode(bytes) + "." + Convert.ToHexString(HMACSHA256.HashData(key, bytes)).ToLowerInvariant();
    }
    public string Read(string cursor, string contextId, string queryIdentity)
    {
        try
        {
            if (cursor.Length > 4096) throw Invalid();
            var parts = cursor.Split('.');
            if (parts.Length != 2 || parts[1].Length != 64 || parts[0].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) throw Invalid();
            byte[] bytes = Convert.FromBase64String(parts[0].Replace('-', '+').Replace('_', '/').PadRight((parts[0].Length + 3) / 4 * 4, '='));
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(parts[1]), HMACSHA256.HashData(key, bytes))) throw Invalid();
            var value = CanonicalJson.Parse(bytes, 4096);
            string[] names = ["schema", "contextId", "queryIdentity", "nextOrdinal"];
            if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != names.Length ||
                value.EnumerateObject().Any(p => !names.Contains(p.Name, StringComparer.Ordinal)) ||
                value.GetProperty("schema").GetString() != "chdl.services.cursor.v1" ||
                value.GetProperty("contextId").GetString() != contextId || value.GetProperty("queryIdentity").GetString() != queryIdentity) throw Invalid();
            string ordinal = value.GetProperty("nextOrdinal").GetString()!; CheckOrdinal(ordinal); return ordinal;
        }
        catch (ServiceContractException) { throw; }
        catch (Exception error) when (error is FormatException or ProtocolContractException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        { throw Invalid(); }
    }
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static void CheckOrdinal(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 1 && value[0] == '0' || value.Any(c => c is < '0' or > '9') ||
            !ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)) throw Invalid();
    }
    private static void CheckHash(string value)
    {
        if (value.Length != 64 || value.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))) throw Invalid();
    }
    private static ServiceContractException Invalid() => new("InvalidContinuation", "Continuation belongs to another context/query or is malformed.", TraceOperationResult.InvalidRequest);
}
