using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using CSharpHDL.Protocol;
using CSharpHDL.Services.Projects.Workflow;
using CSharpHDL.Traces;

internal static class Program
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || args[0] != "--config" || !Path.IsPathFullyQualified(args[1])) return 2;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(3600));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        using var hangup = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGHUP, signal => { signal.Cancel = true; lifetime.Cancel(); });
        using var terminate = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal => { signal.Cancel = true; lifetime.Cancel(); });
        using var input = new BufferedStream(Console.OpenStandardInput(), 8192);
        using var output = Console.OpenStandardOutput();
        try
        {
            TraceFileBoundary.RejectLinks(args[1]); using var file = File.OpenRead(args[1]);
            if (file.Length is < 1 or > 65536) throw new InvalidDataException("Bounded trusted configuration required.");
            var bytes = new byte[(int)file.Length]; file.ReadExactly(bytes);
            _ = CanonicalJson.Parse(bytes, 65536);
            var options = JsonSerializer.Deserialize<WorkflowOptions>(bytes, Json) ?? throw new InvalidDataException("Trusted configuration required.");
            await using var catalog = new WorkflowCatalog(options);
            while (await ReadLine(input, lifetime.Token).ConfigureAwait(false) is { } request)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(60));
                string reply = catalog.Dispatch(Utf8.GetString(request), deadline.Token);
                await Write(output, reply, lifetime.Token).ConfigureAwait(false);
            }
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            string code = error is CSharpHDL.Services.ServiceContractException contract ? contract.Code :
                error is OperationCanceledException ? "Canceled" : "WorkflowHostUnavailable";
            try
            {
                await Write(output, JsonSerializer.Serialize(new { schema = "chdl.services.m29.reply.v1", requestId = (string?)null,
                    resourceId = WorkflowCatalog.ResourceId, contextId = (string?)null, outcome = "Unavailable", data = (object?)null,
                    error = new { code, message = "The registered workflow host could not complete its bounded lifetime." } }, Json), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception writing) when (writing is IOException or OperationCanceledException or ObjectDisposedException) { }
            return 1;
        }
    }
    private static async Task<byte[]?> ReadLine(Stream input, CancellationToken token)
    {
        var buffer = new byte[65537]; var one = new byte[1]; int count = 0;
        while (await input.ReadAsync(one, token).ConfigureAwait(false) != 0)
        {
            if (one[0] == 10) return buffer.AsSpan(0, count > 0 && buffer[count - 1] == 13 ? count - 1 : count).ToArray();
            if (count == 65536) throw new InvalidDataException("Bounded NDJSON required.");
            buffer[count++] = one[0];
        }
        return count == 0 ? null : buffer.AsSpan(0, count).ToArray();
    }
    private static async Task Write(Stream output, string reply, CancellationToken token)
    {
        var bytes = Utf8.GetBytes(reply); if (bytes.Length > 262144) throw new InvalidDataException("Bounded response required.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await output.WriteAsync(bytes, deadline.Token).ConfigureAwait(false);
        await output.WriteAsync(new byte[] { 10 }, deadline.Token).ConfigureAwait(false);
        await output.FlushAsync(deadline.Token).ConfigureAwait(false);
    }
}
