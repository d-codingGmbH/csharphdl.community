using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Services;
using CSharpHDL.Services.Composition;
using CSharpHDL.Traces;

internal static class Program
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || args[0] != "--config")
        { Console.Error.WriteLine("Use --config TRUSTED_CONFIG.json; the additive M32 service uses bounded NDJSON stdin/stdout."); return 2; }
        using var stop = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        using var input = Console.OpenStandardInput(); using var output = Console.OpenStandardOutput();
        try
        {
            string path = Path.GetFullPath(args[1]); TraceFileBoundary.RejectLinks(path);
            byte[] bytes = ReadConfig(path); var value = CanonicalJson.Parse(bytes, 65536);
            string[] fields = ["workspaceRoot", "projectPath", "selectionBundlePath", "compilerInputsPath", "scenarioCatalogPath", "workspaceStatePath", "selectionKind"];
            ServiceWire.Require(value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == fields.Length && fields.All(f => value.TryGetProperty(f, out _)),
                "Configuration", "Exact trusted M32 configuration fields are required.");
            var options = JsonSerializer.Deserialize<CompositionProjectOptions>(bytes, Json) ?? throw ServiceWire.Error("Configuration", "Trusted M32 registration required.");
            using var app = CompositionServiceApplication.Open(options, stop.Token);
            while (!stop.IsCancellationRequested)
            {
                byte[]? line = await ReadLine(input, stop.Token); if (line is null) return 0;
                string request;
                try { request = Utf8.GetString(line); }
                catch (DecoderFallbackException) { await Write(output, Failure("MalformedUtf8", TraceOperationResult.InvalidRequest), stop.Token); continue; }
                await Write(output, app.Dispatch(request, stop.Token), stop.Token);
            }
            return 3;
        }
        catch (OperationCanceledException) { return 3; }
        catch (Exception error) when (error is ServiceContractException or ProtocolContractException or TraceContractException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or BadImageFormatException)
        {
            string code = error switch { ServiceContractException e => e.Code, ProtocolContractException e => e.Code, TraceContractException e => e.Code, _ => "Unavailable" };
            var outcome = error switch { ServiceContractException e => e.Outcome, TraceContractException e => e.Outcome, ProtocolContractException e when e.Code == "PayloadLimit" => TraceOperationResult.ResourceLimit, _ => TraceOperationResult.Unavailable };
            try { await Write(output, Failure(code, outcome), CancellationToken.None); } catch (Exception) { }
            return 1;
        }
    }
    private static byte[] ReadConfig(string path)
    {
        using var file = File.OpenRead(path); long count = file.Length;
        ServiceWire.Require(count is > 0 and <= 65536, "ConfigurationLimit", "Trusted config is bounded to64KiB.", TraceOperationResult.ResourceLimit);
        var bytes = new byte[(int)count + 1]; int length = 0, read;
        while (length < bytes.Length && (read = file.Read(bytes, length, bytes.Length - length)) != 0) length += read;
        ServiceWire.Require(length == count && file.Length == count && new FileInfo(path).Length == count, "ConfigurationChanged", "Trusted configuration changed during read.", TraceOperationResult.Stale);
        return bytes.AsSpan(0, length).ToArray();
    }
    private static async Task<byte[]?> ReadLine(Stream stream, CancellationToken token)
    {
        byte[] bytes = new byte[65537], one = new byte[1]; int count = 0;
        while (await stream.ReadAsync(one, token) != 0)
        {
            if (one[0] == 10) return bytes.AsSpan(0, count > 0 && bytes[count - 1] == 13 ? count - 1 : count).ToArray();
            ServiceWire.Require(count < 65536, "RequestLimit", "NDJSON input exceeds64KiB; the owner closes without an unbounded drain.", TraceOperationResult.ResourceLimit);
            bytes[count++] = one[0];
        }
        return count == 0 ? null : bytes.AsSpan(0, count).ToArray();
    }
    private static async Task Write(Stream output, string text, CancellationToken token)
    {
        byte[] bytes = Utf8.GetBytes(text); ServiceWire.Require(bytes.Length <= 262144, "ResponseLimit", "Reply exceeds256KiB.", TraceOperationResult.ResourceLimit);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(5000);
        await output.WriteAsync(bytes, deadline.Token); await output.WriteAsync(new byte[] { 10 }, deadline.Token); await output.FlushAsync(deadline.Token);
    }
    private static string Failure(string code, TraceOperationResult outcome) => JsonSerializer.Serialize(new { schema = CompositionServiceApplication.ReplySchema,
        requestId = (string?)null, resourceId = CompositionServiceApplication.ResourceId, contextId = (string?)null, outcome = outcome.ToString(), underlyingOutcome = "NotEvaluated",
        data = (object?)null, error = new { code, message = "The trusted M32 service could not complete its bounded operation." } }, Json);
}
