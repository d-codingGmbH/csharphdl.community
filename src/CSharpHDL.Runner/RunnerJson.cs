using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Runner;

public sealed class RunnerContractException : Exception
{
    public RunnerContractException(string code, string message) : base(message) => Code = code;
    public string Code { get; }
}

/// <summary>Compatible M06 facade over the single neutral canonical implementation.</summary>
public static class RunnerJson
{
    private static T Compatible<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (ProtocolContractException e) { throw Error(e.Code, e.Message); }
    }
    public static JsonElement Parse(ReadOnlyMemory<byte> utf8, int maxBytes = 1_048_576)
        => Compatible(() => CanonicalJson.Parse(utf8, maxBytes));
    public static JsonElement Parse(string json, int maxBytes = 1_048_576)
        => Compatible(() => CanonicalJson.Parse(json, maxBytes));
    public static string Canonical(JsonElement value, string? omitRootField = null)
        => Compatible(() => CanonicalJson.Canonical(value, omitRootField));
    public static string Hash(JsonElement value, string? omitRootField = null)
        => Compatible(() => CanonicalJson.Hash(value, omitRootField));
    public static JsonElement Seal(JsonElement payload) => Compatible(() => CanonicalJson.Seal(payload));
    public static void VerifyIntegrity(JsonElement value)
        => Compatible(() => { CanonicalJson.VerifyIntegrity(value); return true; });
    public static string Quote(string text) => Compatible(() => CanonicalJson.Quote(text));
    internal static RunnerContractException Error(string code, string text) => new(code, text);
}
