using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Runner.Native;
using CSharpHDL.Services;
using CSharpHDL.Services.Current;
using CSharpHDL.Traces;

internal static class Program
{
    private sealed class Configuration
    {
        public required ServiceHeadlessOptions Host { get; init; }
        public string? R1SourceRoot { get; init; }
    }
    private sealed record VcdImport(string Input, string ExpectedHash, string Output, bool AcknowledgeLoss);
    private sealed record VcdExport(ServiceTraceIndexOptions Index, ServiceTraceWindowRequest Window, string Origin, string Output, bool AcknowledgeLoss);
    private static readonly JsonSerializerOptions Json = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int RequestLimit = 65536, ResponseLimit = 262144;
    private sealed class OutputUnavailableException : Exception { }

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || args[0] is not ("--config" or "--vcd-import" or "--vcd-export"))
        { Console.Error.WriteLine("Use --config TRUSTED_HOST_CONFIG.json for NDJSON requests, or --vcd-import / --vcd-export with a trusted file configuration."); return 2; }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        using var input = new BufferedStream(Console.OpenStandardInput(), 8192); using var output = Console.OpenStandardOutput();
        try
        {
            string path = Path.GetFullPath(args[1]); TraceFileBoundary.RejectLinks(path);
            byte[] config = ReadConfiguration(path); _ = CanonicalJson.Parse(config, RequestLimit);
            if (args[0] != "--config")
            {
                ServiceVcdFileReceipt receipt;
                if (args[0] == "--vcd-import")
                {
                    var import = JsonSerializer.Deserialize<VcdImport>(config, Json) ?? throw ServiceWire.Error("VcdConfiguration", "A trusted file import configuration is required.");
                    receipt = ServiceVcd.ImportFile(import.Input, import.ExpectedHash, import.Output, import.AcknowledgeLoss, stop.Token);
                }
                else
                {
                    var export = JsonSerializer.Deserialize<VcdExport>(config, Json) ?? throw ServiceWire.Error("VcdConfiguration", "A trusted file export configuration is required.");
                    using var index = ServiceTraceIndex.Open(export.Index);
                    receipt = ServiceVcd.ExportFile(index, export.Window, export.Origin, export.Output, export.AcknowledgeLoss, stop.Token);
                }
                await Write(output, JsonSerializer.Serialize(new { schema = "chdl.services.vcd-file-receipt.v1", receipt }, Json), stop.Token);
                return 0;
            }
            var options = JsonSerializer.Deserialize<Configuration>(config, Json)
                ?? throw ServiceWire.Error("HostConfiguration", "A trusted complete host configuration is required.");
            using var current = options.R1SourceRoot == null ? null : OpenR1(options.R1SourceRoot, stop.Token);
            using var host = new ServiceHeadlessHost(options.Host);
            if (current != null) host.Application.Register(current.CreateResource());
            Task canceled = Task.Delay(Timeout.Infinite, stop.Token);
            while (!stop.IsCancellationRequested)
            {
                var reading = ReadLine(input, stop.Token);
                if (await Task.WhenAny(reading, canceled) != reading) break;
                byte[]? line;
                try { line = await reading; }
                catch (ServiceContractException error)
                { await Write(output, Failure(error.Code, error.Outcome, error.Message), stop.Token); return 2; }
                if (line == null) return 0;
                string request;
                try { request = Utf8.GetString(line); }
                catch (DecoderFallbackException)
                { await Write(output, Failure("MalformedJson", TraceOperationResult.InvalidRequest, "Request requires valid UTF8."), stop.Token); continue; }
                await Write(output, host.Dispatch(request, stop.Token), stop.Token);
            }
            return 3;
        }
        catch (OutputUnavailableException) { return stop.IsCancellationRequested ? 3 : 1; }
        catch (OperationCanceledException)
        { await TryWrite(output, Failure("Canceled", TraceOperationResult.Canceled, "Owned host stopped after cancellation.")); return 3; }
        catch (Exception error) when (error is ServiceContractException or TraceContractException or ProtocolContractException or
            NativeContractException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or
            BadImageFormatException or AggregateException)
        {
            string code = error switch { ServiceContractException e => e.Code, TraceContractException e => e.Code,
                ProtocolContractException e => e.Code, NativeContractException e => e.Code, AggregateException => "OwnedCleanupFailed", _ => "HostUnavailable" };
            var outcome = error switch { ServiceContractException e => e.Outcome, TraceContractException e => e.Outcome,
                NativeContractException e => e.Outcome, _ => TraceOperationResult.Unavailable };
            await TryWrite(output, Failure(code, outcome, "Trusted local host could not complete its bounded operation.")); return 1;
        }
    }
    private static CurrentProject OpenR1(string root, CancellationToken cancellation)
    {
        string sourceRoot = Path.GetFullPath(root); TraceFileBoundary.RejectLinks(sourceRoot);
        var model = CSharpHDL.Generated.ModelCatalog.All.Single();
        var workspace = CurrentProjectHost.Create(model, sourceRoot, Path.Combine(AppContext.BaseDirectory, "Current"));
        var runner = new NativeLocalRunner(workspace); var plan = runner.Prepare(cancellation);
        return new(new CurrentProjectOptions { ProjectId = "r1-cpb4", ResourceId = "m24-r1-cpb4-v1",
            WorkspaceRoot = sourceRoot, ProjectPath = "CSharpHDL.Services.Cli.csproj", CurrentModel = workspace, InitialPlan = plan });
    }
    private static byte[] ReadConfiguration(string path)
    {
        using var stream = File.OpenRead(path); long expected = stream.Length;
        ServiceWire.Require(expected is > 0 and <= RequestLimit, "HostConfigurationLimit", "Host configuration exceeds64KiB.", TraceOperationResult.ResourceLimit);
        byte[] bytes = new byte[(int)expected + 1]; int count = 0, read;
        while (count < bytes.Length && (read = stream.Read(bytes, count, bytes.Length - count)) != 0) count += read;
        ServiceWire.Require(count == expected && stream.Length == expected, "HostConfigurationChanged", "Host configuration changed while reading.", TraceOperationResult.Stale);
        return bytes.AsSpan(0, count).ToArray();
    }
    private static async Task<byte[]?> ReadLine(Stream input, CancellationToken cancellation)
    {
        byte[] bytes = new byte[RequestLimit + 1]; int count = 0; byte[] one = new byte[1];
        while (await input.ReadAsync(one, cancellation) != 0)
        {
            if (one[0] == 10) return bytes.AsSpan(0, count > 0 && bytes[count - 1] == 13 ? count - 1 : count).ToArray();
            if (count == RequestLimit) throw ServiceWire.Error("RequestLimit", "NDJSON line exceeds64KiB; the host closes without draining an unbounded line.", TraceOperationResult.ResourceLimit);
            bytes[count++] = one[0];
        }
        return count == 0 ? null : bytes.AsSpan(0, count).ToArray();
    }
    private static string Failure(string code, TraceOperationResult outcome, string message) => JsonSerializer.Serialize(new
    {
        schema = "chdl.services.reply.v1", requestId = (string?)null, resourceId = (string?)null, contextId = (string?)null,
        outcome = outcome.ToString(), underlyingOutcome = "NotEvaluated", data = (object?)null,
        continuation = (string?)null, error = new { code, message }
    }, Json);
    private static async Task Write(Stream output, string reply, CancellationToken cancellation = default, int deadlineMilliseconds = 5000)
    {
        byte[] bytes = Utf8.GetBytes(reply);
        ServiceWire.Require(bytes.Length <= ResponseLimit, "ResponseLimit", "Reply exceeds256KiB.", TraceOperationResult.ResourceLimit);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(deadlineMilliseconds);
        CancellationToken token = deadline.Token;
        // Console streams can fall back to synchronous OS writes. Bound our await even then;
        // an unfinished pipe write must never prevent owned-job disposal on cancellation.
        Task writing = Task.Run(async () =>
        {
            await output.WriteAsync(bytes, token); await output.WriteAsync(new byte[] { 10 }, token);
            await output.FlushAsync(token);
        });
        try { await writing.WaitAsync(token); }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        { throw new OutputUnavailableException(); }
    }
    private static async Task TryWrite(Stream output, string reply)
    {
        try { await Write(output, reply, deadlineMilliseconds: 250); }
        catch (OutputUnavailableException) { }
    }
}
