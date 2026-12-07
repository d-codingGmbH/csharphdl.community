using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CSharpHDL.Verification;

internal static class FifoContract
{
    internal static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() }, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static readonly string Text = Read();
    internal static readonly string ContractHash = CSharpHDL.Model.IrIdentity.Hash(Text);
    internal static readonly JsonElement Document = JsonDocument.Parse(Text).RootElement.Clone();
    internal static readonly string[] Properties = Document.GetProperty("properties").EnumerateArray().Select(p => p.GetProperty("id").GetString()!).ToArray();
    internal static readonly string[] Covers = Document.GetProperty("witnesses").EnumerateArray().Select(p => p.GetProperty("id").GetString()!).ToArray();
    internal static readonly uint[] Seeds = [8705, 8707, 8711, 8715];
    internal static readonly string CheckIdentity = Hash(new { profile = FifoVerification.ProfileId, ContractHash, implementation = typeof(FifoContract).Assembly.ManifestModule.ModuleVersionId });
    internal static readonly string DenominatorIdentity = Hash(Document.GetProperty("witnesses"));
    private static string Read()
    {
        using var stream = typeof(FifoContract).Assembly.GetManifestResourceStream("CSharpHDL.Verification.FifoContract") ?? throw new InvalidOperationException("Embedded FIFO contract missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8, true); return reader.ReadToEnd();
    }
    internal static string Hash(object value)
    {
        using var bytes = new MemoryStream(); using (var writer = new Utf8JsonWriter(bytes, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) Write(writer, JsonSerializer.SerializeToElement(value, Json));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.ToArray())).ToLowerInvariant();
    }
    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object) { writer.WriteStartObject(); foreach (var p in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)) { writer.WritePropertyName(p.Name); Write(writer, p.Value); } writer.WriteEndObject(); }
        else if (value.ValueKind == JsonValueKind.Array) { writer.WriteStartArray(); foreach (var item in value.EnumerateArray()) Write(writer, item); writer.WriteEndArray(); }
        else value.WriteTo(writer);
    }
    internal static void Require(bool condition, string code, string message, int? edge = null)
    { if (!condition) throw new FifoVerificationException(code, message, edge); }
}
