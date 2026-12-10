using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Services;
using CSharpHDL.Services.Projects;
using CSharpHDL.Traces;

internal static class Program
{
    private const int RequestLimit = 65536, ReplyLimit = 262144;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private sealed class OutputUnavailableException : Exception { }
    private sealed record OwnedTest(string ContextId, string ResourceId, string JobId, string RequestIdentity);
    public static async Task<int> Main(string[] args)
    {
        if (args.Length is not (2 or 4) || args[0] != "--config" || args.Length == 4 && args[2] != "--lifecycle-receipt")
        { Console.Error.WriteLine("Use --config TRUSTED_CONFIG.json [--lifecycle-receipt PRIVATE_RECEIPT.json]; requests use bounded NDJSON stdin."); return 2; }
        using var stop = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        using var input = new BufferedStream(Console.OpenStandardInput(), 8192); using var output = Console.OpenStandardOutput();
        try
        {
            string? lifecyclePath = args.Length == 4 ? args[3] : null;
            if (lifecyclePath != null)
            {
                ServiceWire.Require(Path.IsPathRooted(lifecyclePath), "LifecycleReceipt", "An absolute trusted private receipt path is required.");
                lifecyclePath = Path.GetFullPath(lifecyclePath); TraceFileBoundary.RejectLinks(lifecyclePath);
                ServiceWire.Require(!File.Exists(lifecyclePath) && Directory.Exists(Path.GetDirectoryName(lifecyclePath)), "LifecycleReceipt", "Use a fresh private receipt path in an existing directory.");
            }
            var ownedTests = new Dictionary<string, OwnedTest>(StringComparer.Ordinal);
            string path = Path.GetFullPath(args[1]); TraceFileBoundary.RejectLinks(path);
            byte[] bytes = ReadConfig(path); var raw = CanonicalJson.Parse(bytes, RequestLimit);
            string[] required = ["workspaceRoot", "projectPath", "currentRoot", "oraclePath"];
            ServiceWire.Require(raw.ValueKind == JsonValueKind.Object && required.All(p => raw.TryGetProperty(p, out _)) &&
                raw.EnumerateObject().All(p => required.Contains(p.Name, StringComparer.Ordinal) ||
                    p.Name is "freezePath" or "sdkProject" or "rootMetadataName" or "workspaceStatePath" or "waveforms" or "live"), "Configuration", "Closed complete trusted configuration required.");
            var options = JsonSerializer.Deserialize<ProjectOptions>(bytes, Json) ?? throw ServiceWire.Error("Configuration", "Trusted configuration required.");
            using var catalog = ProjectCatalog.Open(options, stop.Token);
            Task canceled = Task.Delay(Timeout.Infinite, stop.Token);
            try
            {
            while (!stop.IsCancellationRequested)
            {
                Task<byte[]?> reading = ReadLine(input, stop.Token);
                if (await Task.WhenAny(reading, canceled).ConfigureAwait(false) != reading) break;
                byte[]? line;
                try { line = await reading.ConfigureAwait(false); }
                catch (ServiceContractException error) { await Write(output, Failure(error.Code, error.Outcome), stop.Token); return 2; }
                catch (IOException) when (lifecyclePath != null)
                { RetireTransport(catalog, ownedTests.Values, lifecyclePath, "InputUnavailable"); return 0; }
                if (line == null)
                {
                    if (lifecyclePath != null)
                    {
                        // A native test platform can abort its testhost without
                        // calling the adapter's Cancel callback. EOF still owns
                        // exactly this catalog's jobs, never another client's.
                        RetireTransport(catalog, ownedTests.Values, lifecyclePath, "InputClosed");
                    }
                    return 0;
                }
                string request;
                try { request = Utf8.GetString(line); }
                catch (DecoderFallbackException) { await Write(output, Failure("MalformedJson", TraceOperationResult.InvalidRequest), stop.Token); continue; }
                string reply = catalog.Dispatch(request, stop.Token);
                if (lifecyclePath != null) TrackOwnedTest(request, reply, ownedTests);
                await Write(output, reply, stop.Token);
            }
            return 3;
            }
            catch (OutputUnavailableException) when (lifecyclePath != null && !stop.IsCancellationRequested)
            { RetireTransport(catalog, ownedTests.Values, lifecyclePath, "OutputClosed"); return 0; }
        }
        catch (OutputUnavailableException) { return stop.IsCancellationRequested ? 3 : 1; }
        catch (OperationCanceledException) { await TryWrite(output, Failure("Canceled", TraceOperationResult.Canceled)); return 3; }
        catch (Exception error) when (error is ServiceContractException or ProtocolContractException or TraceContractException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or BadImageFormatException)
        {
            string code = error switch { ServiceContractException e => e.Code, ProtocolContractException e => e.Code, TraceContractException e => e.Code, _ => "Unavailable" };
            var outcome = error switch { ServiceContractException e => e.Outcome, TraceContractException e => e.Outcome, ProtocolContractException e when e.Code == "PayloadLimit" => TraceOperationResult.ResourceLimit, _ => TraceOperationResult.Unavailable };
            await TryWrite(output, Failure(code, outcome)); return 1;
        }
    }
    private static void RetireTransport(ProjectCatalog catalog, IEnumerable<OwnedTest> owned, string path, string reason)
    {
        object[] closed = CloseOwnedTests(catalog, owned);
        catalog.Dispose();
        WriteLifecycle(path, new { schema = "chdl.services.r1.transport-cleanup.v1", reason,
            processId = Environment.ProcessId, catalogStopped = true, jobs = closed });
    }
    private static void TrackOwnedTest(string request, string reply, Dictionary<string, OwnedTest> owned)
    {
        using var result = JsonDocument.Parse(reply); var response = result.RootElement;
        if (response.GetProperty("outcome").GetString() != "Succeeded") return;
        // Failed malformed requests must retain the ordinary bounded error
        // reply; only an application-accepted request can own a test job.
        using var input = JsonDocument.Parse(request); var envelope = input.RootElement;
        if (!envelope.TryGetProperty("operation", out var operation) || operation.ValueKind != JsonValueKind.String ||
            operation.GetString() is not ("r1.test.start" or "r1.test.release")) return;
        var job = response.GetProperty("data").GetProperty("job"); string id = job.GetProperty("jobId").GetString()!;
        if (operation.GetString() == "r1.test.release") { owned.Remove(id); return; }
        ServiceWire.Require(owned.ContainsKey(id) || owned.Count < 16, "LifecycleLimit", "Owned transport cleanup is bounded to sixteen jobs.", TraceOperationResult.ResourceLimit);
        owned[id] = new(response.GetProperty("contextId").GetString()!, envelope.GetProperty("resourceId").GetString()!, id, job.GetProperty("requestIdentity").GetString()!);
    }
    private static object[] CloseOwnedTests(ProjectCatalog catalog, IEnumerable<OwnedTest> owned)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var records = new List<object>(); int sequence = 0;
        JsonElement Send(OwnedTest item, string operation)
        {
            deadline.Token.ThrowIfCancellationRequested();
            string request = JsonSerializer.Serialize(new { schema = "chdl.services.r1.request.v1", requestId = "transport-close-" + ++sequence,
                operation, resourceId = item.ResourceId, expectedContextId = item.ContextId, parameters = new { jobId = item.JobId } }, Json);
            using var document = JsonDocument.Parse(catalog.Dispatch(request, deadline.Token)); var reply = document.RootElement;
            ServiceWire.Require(reply.GetProperty("outcome").GetString() == "Succeeded", "OwnedCleanup", "The shared application did not acknowledge owned transport cleanup.", TraceOperationResult.Unavailable);
            return reply.Clone();
        }
        foreach (var item in owned)
        {
            var cancel = Send(item, "r1.test.cancel"); var terminal = cancel.GetProperty("data").GetProperty("job").Clone();
            while (terminal.GetProperty("state").GetString() is "Queued" or "Running" or "Canceling")
            { deadline.Token.ThrowIfCancellationRequested(); Thread.Sleep(20); terminal = Send(item, "r1.test.status").GetProperty("data").GetProperty("job").Clone(); }
            var release = Send(item, "r1.test.release");
            ServiceWire.Require(release.GetProperty("data").GetProperty("job").GetProperty("state").GetString() == "Released", "OwnedCleanup", "The shared application did not release its owned job.");
            records.Add(new { contextId = item.ContextId, jobId = item.JobId, requestIdentity = item.RequestIdentity, cancel, terminal, release });
        }
        return records.ToArray();
    }
    private static void WriteLifecycle(string path, object value)
    {
        TraceFileBoundary.RejectLinks(path); byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        ServiceWire.Require(bytes.Length <= 1048576, "LifecycleLimit", "Owned cleanup receipt exceeds one MiB.", TraceOperationResult.ResourceLimit);
        string temporary = path + ".pending";
        try
        {
            TraceFileBoundary.RejectLinks(temporary);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(true); }
            File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static byte[] ReadConfig(string path)
    {
        using var stream = File.OpenRead(path); long length = stream.Length;
        ServiceWire.Require(length is > 0 and <= RequestLimit, "ConfigurationLimit", "Trusted configuration exceeds64KiB.", TraceOperationResult.ResourceLimit);
        byte[] bytes = new byte[(int)length + 1]; int at = 0, read;
        while (at < bytes.Length && (read = stream.Read(bytes, at, bytes.Length - at)) != 0) at += read;
        ServiceWire.Require(at == length && stream.Length == length, "ConfigurationChanged", "Trusted configuration changed during read.", TraceOperationResult.Stale);
        return bytes.AsSpan(0, at).ToArray();
    }
    private static async Task<byte[]?> ReadLine(Stream input, CancellationToken cancellation)
    {
        byte[] bytes = new byte[RequestLimit + 1], one = new byte[1]; int count = 0;
        while (await input.ReadAsync(one, cancellation).ConfigureAwait(false) != 0)
        {
            if (one[0] == 10) return bytes.AsSpan(0, count > 0 && bytes[count - 1] == 13 ? count - 1 : count).ToArray();
            ServiceWire.Require(count < RequestLimit, "RequestLimit", "NDJSON exceeds64KiB; host closes without an unbounded drain.", TraceOperationResult.ResourceLimit);
            bytes[count++] = one[0];
        }
        return count == 0 ? null : bytes.AsSpan(0, count).ToArray();
    }
    private static string Failure(string code, TraceOperationResult outcome) => JsonSerializer.Serialize(new { schema = "chdl.services.r1.reply.v1", requestId = (string?)null,
        outcome = outcome.ToString(), contextId = (string?)null, data = (object?)null, error = new { code, message = "Trusted discovery host could not complete its bounded operation." } }, Json);
    private static async Task Write(Stream output, string value, CancellationToken cancellation = default, int milliseconds = 5000)
    {
        byte[] bytes = Utf8.GetBytes(value); ServiceWire.Require(bytes.Length <= ReplyLimit, "ResponseLimit", "Reply exceeds256KiB.", TraceOperationResult.ResourceLimit);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation); deadline.CancelAfter(milliseconds); CancellationToken token = deadline.Token;
        Task writing = Task.Run(async () => { await output.WriteAsync(bytes, token); await output.WriteAsync(new byte[] { 10 }, token); await output.FlushAsync(token); });
        try { await writing.WaitAsync(token); }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { throw new OutputUnavailableException(); }
    }
    private static async Task TryWrite(Stream output, string value) { try { await Write(output, value, milliseconds: 250); } catch (OutputUnavailableException) { } }
}
