using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Services;
using CSharpHDL.Traces;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly string[] Fields = ["root", "sourcePath", "expectedTraceHash", "sourceGeneration", "maxCacheBytes",
        "maxReadBytes", "maxStoreBytes", "maxIndexBytes", "maxBuildSeconds"];

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 5 || args[0] != "build") return 2;
        string config = args[1], cancel = args[2], progress = args[3], result = args[4];
        try
        {
            foreach (string path in args.Skip(1))
            {
                TraceFileBoundary.RejectLinks(path);
                if (!Path.IsPathFullyQualified(path) || Path.GetDirectoryName(Path.GetFullPath(path)) != Path.GetDirectoryName(Path.GetFullPath(config)))
                    throw new InvalidOperationException("Owned job files must share one absolute local directory.");
            }
            var info = new FileInfo(config);
            if (!info.Exists || info.Length > 65536) throw new InvalidOperationException("Bounded trusted configuration required.");
            byte[] bytes = ReadBounded(config);
            using var document = JsonDocument.Parse(bytes);
            var names = document.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
            var expected = document.RootElement.TryGetProperty("resourceId", out _) ? Fields.Append("resourceId").ToArray() : Fields;
            if (names.Length != expected.Length || !names.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
                throw new InvalidOperationException("Exact trusted build configuration required.");
            var options = JsonSerializer.Deserialize<ServiceTraceIndexOptions>(bytes, Json) ?? throw new InvalidOperationException("Configuration missing.");
            if (options.MaxBuildSeconds is < 1 or > 180) throw new InvalidOperationException("Finite build deadline required.");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(options.MaxBuildSeconds));
            using var monitorStop = new CancellationTokenSource();
            Task monitor = Task.Run(async () =>
            {
                try
                {
                    while (!monitorStop.IsCancellationRequested)
                    {
                        if (File.Exists(cancel)) { stop.Cancel(); return; }
                        await Task.Delay(50, monitorStop.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
            });
            try
            {
                var watch = Stopwatch.StartNew(); long lastReport = -100;
                using var index = ServiceTraceIndex.Build(options, stop.Token, (sourceBytes, rows) =>
                {
                    if (watch.ElapsedMilliseconds - lastReport < 100) return;
                    lastReport = watch.ElapsedMilliseconds; Write(progress, new { bytes = sourceBytes, rows });
                });
                Write(progress, new { bytes = index.SourceBytes, rows = index.Rows });
                Write(result, new { outcome = "Pass", indexIdentity = index.IndexIdentity, traceHash = index.TraceHash,
                    rows = index.Rows, sourceBytes = index.SourceBytes, diagnostic = (string?)null });
                return 0;
            }
            catch (OperationCanceledException)
            {
                Write(result, new { outcome = "Canceled", indexIdentity = (string?)null, traceHash = options.ExpectedTraceHash,
                    rows = 0UL, sourceBytes = 0L, diagnostic = "BuildCanceled" }); return 3;
            }
            finally { monitorStop.Cancel(); await monitor.ConfigureAwait(false); }
        }
        catch (Exception error) when (error is ServiceContractException or TraceContractException or IOException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or ArgumentException or OverflowException)
        {
            try
            {
                if (Path.IsPathFullyQualified(result) && Path.GetDirectoryName(Path.GetFullPath(result)) == Path.GetDirectoryName(Path.GetFullPath(config)))
                    Write(result, new { outcome = "Fail", indexIdentity = (string?)null, traceHash = (string?)null,
                        rows = 0UL, sourceBytes = 0L, diagnostic = error is ServiceContractException service ? service.Code :
                            error is TraceContractException trace ? trace.Code : "WorkerFailure" });
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or TraceContractException) { }
            return 1;
        }
    }

    private static void Write(string path, object value)
    {
        TraceFileBoundary.RejectLinks(path); TraceFileBoundary.RejectLinks(path + ".tmp");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > 65536) throw new InvalidOperationException("Worker report limit exceeded.");
        File.WriteAllBytes(path + ".tmp", bytes); File.Move(path + ".tmp", path, true);
    }

    private static byte[] ReadBounded(string path)
    {
        using var stream = File.OpenRead(path);
        byte[] bytes = new byte[65537]; int length = 0, read;
        while (length < bytes.Length && (read = stream.Read(bytes, length, bytes.Length - length)) != 0) length += read;
        if (length > 65536) throw new InvalidOperationException("Trusted configuration exceeds its byte bound.");
        return bytes.AsSpan(0, length).ToArray();
    }
}
