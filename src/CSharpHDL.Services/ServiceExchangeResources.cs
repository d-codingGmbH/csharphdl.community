using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed record ServiceImportRegistration(string ResourceId, string Format, string Path, string ExpectedHash,
    string? SidecarPath = null, string? SidecarHash = null);

/// <summary>Explicit bounded exchange over trusted file registrations. Projections never attest native execution.</summary>
public static class ServiceExchangeResources
{
    private const int FileLimit = 2097152, CallLimit = 16;
    private const string ExportFileDirection = "native-window-to-fst-file";
    private const string ImportFileDirection = "fst-file-to-imported-recording";
    private static bool IsFileDirection(string direction) => direction is ExportFileDirection or ImportFileDirection;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static void Register(ServiceApplication app, ServiceTraceIndex index, string workRoot, ServiceFormatToolsOptions? tools,
        IReadOnlyList<ServiceImportRegistration> inputs, Action<IDisposable> own)
    {
        var session = new Session(app, index, workRoot, tools, inputs, own);
        session.Register(); own(session);
    }
    private sealed record Imported(ServiceTraceIndex Index, bool MetadataRestored, IReadOnlyList<string> Losses, string Origin, object? Tool);
    private sealed class Session : IDisposable
    {
        private readonly ServiceApplication app;
        private readonly ServiceTraceIndex source;
        private readonly string root;
        private readonly ServiceFormatTools? tools;
        private readonly ServiceImportRegistration[] inputs;
        private readonly Action<IDisposable> own;
        private readonly Dictionary<string, Imported> imported = new(StringComparer.Ordinal);
        private readonly object gate = new();
        private int calls;
        private bool disposed;
        internal Session(ServiceApplication app, ServiceTraceIndex source, string workRoot, ServiceFormatToolsOptions? configuredTools,
            IReadOnlyList<ServiceImportRegistration> inputs, Action<IDisposable> own)
        {
            this.app = app; this.source = source; this.own = own; this.inputs = inputs.ToArray();
            Need(Path.IsPathFullyQualified(workRoot), "ExchangeConfiguration", "Trusted absolute exchange work root required.");
            root = Path.Combine(workRoot, "exchange"); TraceFileBoundary.RejectLinks(root);
            Need(this.inputs.Length <= CallLimit && this.inputs.Select(i => i.ResourceId).Distinct(StringComparer.Ordinal).Count() == this.inputs.Length,
                "ExchangeConfiguration", "At most sixteen uniquely identified imports are allowed.");
            string[] resourceIds = this.inputs.SelectMany(i => new[] { i.ResourceId, i.ResourceId + "/recording", i.ResourceId + "/file-recording" })
                .Append(source.Context.Identity.ResourceId).Append(source.Context.Identity.ResourceId + "-exchange").ToArray();
            Need(resourceIds.Distinct(StringComparer.Ordinal).Count() == resourceIds.Length, "ExchangeConfiguration", "Exchange/input/recording resources must remain distinct.");
            foreach (var input in this.inputs)
            {
                Need(input.Format is "vcd" or "fst" && Path.IsPathFullyQualified(input.Path) && TraceWire.IsHash(input.ExpectedHash) &&
                    (input.SidecarPath == null) == (input.SidecarHash == null) && (input.SidecarPath == null || Path.IsPathFullyQualified(input.SidecarPath)) &&
                    (input.SidecarHash == null || TraceWire.IsHash(input.SidecarHash)),
                    "ExchangeConfiguration", "Exact format/input hash and balanced optional sidecar commitment required.");
                TraceFileBoundary.RejectLinks(input.Path);
                if (input.SidecarPath != null) TraceFileBoundary.RejectLinks(input.SidecarPath);
                var context = InputContext(input);
                _ = ServiceWire.ContextJson(context with { Identity = context.Identity with { ResourceId = input.ResourceId + "/recording" } });
                if (input.Format == "fst")
                    _ = ServiceWire.ContextJson(context with { Identity = context.Identity with { ResourceId = input.ResourceId + "/file-recording" } });
            }
            if (configuredTools != null)
                tools = new ServiceFormatTools(new ServiceFormatToolsOptions { Root = Path.Combine(root, "tools"), ToolRoot = configuredTools.ToolRoot,
                    PythonPath = configuredTools.PythonPath, LimiterPath = configuredTools.LimiterPath, LimiterHash = configuredTools.LimiterHash,
                    ExpectedHashes = configuredTools.ExpectedHashes, FileLimiterPath = configuredTools.FileLimiterPath,
                    FileLimiterHash = configuredTools.FileLimiterHash });
        }
        private static string Identity(object value) => CanonicalJson.Hash(JsonSerializer.SerializeToElement(value, Json));
        private ServiceContext InputContext(ServiceImportRegistration input)
        {
            string commitment = Identity(new { input.ResourceId, input.Format, input.ExpectedHash, input.SidecarHash });
            var identity = new ServiceIdentity("exchanges", input.ResourceId, commitment, "external-" + input.Format, input.ExpectedHash,
                input.SidecarHash ?? input.ExpectedHash, input.SidecarHash ?? input.ExpectedHash, "1", null, null, input.ExpectedHash, input.SidecarHash, commitment);
            return new("m24-exchange-v1", identity, "historical", new[] { "trace.open", "trace.exchange" }, source.Context.Limits);
        }
        internal void Register()
        {
            string id = source.Context.Identity.ResourceId + "-exchange";
            var context = source.Context with { ProfileId = "m24-exchange-v1", Identity = source.Context.Identity with { ResourceId = id },
                Capabilities = new[] { "trace.open", "trace.exchange" } };
            app.Register(Resource(context, null));
            foreach (var input in inputs) app.Register(Resource(InputContext(input), input));
        }
        private ServiceResource Resource(ServiceContext context, ServiceImportRegistration? input) => new(context,
            new Dictionary<string, ServiceHandler>
            {
                ["trace.open"] = (request, current, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    Need(!disposed, "DisposedHandle", "Exchange host is disposed.", TraceOperationResult.Unavailable);
                    return new(new { profile = "m24-exchange-v1", inputResourceId = input?.ResourceId, format = input?.Format,
                        directions = input == null ? (source.Header.IsWide ? [] : new[] { "native-window-to-vcd", "native-window-to-fst-via-vcd" }) :
                            new[] { input.Format == "vcd" ? "vcd-to-imported-recording" : "fst-to-imported-recording-via-vcd" },
                        fileDirections = tools?.SupportsFileTransfer != true ? Array.Empty<string>() :
                            input == null ? new[] { ExportFileDirection } :
                            input.Format == "fst" && input.SidecarPath == null ? new[] { ImportFileDirection } : Array.Empty<string>(),
                        externalConvertersConfigured = tools != null, limits = new { exchangeCalls = CallLimit, imports = CallLimit, fileBytes = FileLimit,
                            transferFileBytes = tools?.SupportsFileTransfer == true ? ServiceFormatTools.MaximumTransferFileBytes : 0,
                            responseBytes = current.Limits.MaxResponseBytes, queryRecords = 256, querySignals = 32 },
                        importWithoutSidecar = "Origin0; imported/signal-N follows VCD declaration order; synthetic source witness only.",
                        nativeAuthority = false, nativeLossless = false, acknowledgeLossRequired = true });
                },
                ["trace.exchange"] = (request, current, token) => Exchange(request, current, input, token)
            });
        private ServiceResult Exchange(ServiceRequest request, ServiceContext context, ServiceImportRegistration? input, CancellationToken token)
        {
            lock (gate)
            {
                Need(!disposed, "DisposedHandle", "Exchange host is disposed.", TraceOperationResult.Unavailable);
                Need(calls < CallLimit, "ExchangeCallLimit", "The sixteen-call exchange allocation is exhausted.", TraceOperationResult.ResourceLimit); calls++;
                token.ThrowIfCancellationRequested(); var p = request.Parameters;
                Need(p.GetProperty("acknowledgeLoss").GetBoolean(), "LossAcknowledgement", "Exchange requires explicit loss acknowledgement.");
                string direction = p.GetProperty("direction").GetString()!, from = p.GetProperty("from").GetString()!, to = p.GetProperty("to").GetString()!;
                string[] signals = p.GetProperty("signalIds").EnumerateArray().Select(s => s.GetString()!).ToArray();
                string? origin = p.GetProperty("originTime").ValueKind == JsonValueKind.Null ? null : p.GetProperty("originTime").GetString();
                string directory = Path.Combine(root, "call-" + Guid.NewGuid().ToString("N"));
                TraceFileBoundary.RejectLinks(directory); Directory.CreateDirectory(directory);
                bool completed = false;
                try
                {
                    object data = input == null ? Export(direction, from, to, signals, origin, directory, token) :
                        Import(input, direction, from, to, signals, origin, directory, request, context, token);
                    Fits(request, context, data);
                    if (direction != ImportFileDirection) RecordExchange(directory, direction, from, to, signals, origin);
                    completed = true;
                    return new(data);
                }
                catch (ProtocolContractException error) { throw new ServiceContractException(error.Code, error.Message, TraceOperationResult.InvalidRequest); }
                catch (DecoderFallbackException) { throw new ServiceContractException("ExchangeEncoding", "Exchange text requires valid UTF8."); }
                finally
                {
                    if (!completed && IsFileDirection(direction) && Directory.Exists(directory))
                        Directory.Delete(directory, recursive: true);
                }
            }
        }
        private static void RecordExchange(string directory, string direction, string from, string to, string[] signals, string? origin)
            => File.WriteAllText(Path.Combine(directory, "exchange.json"), JsonSerializer.Serialize(new
            {
                direction, from, to, signalIds = signals, originTime = origin,
                outcome = "Succeeded", nativeAuthority = false
            }, Json));

        private object Export(string direction, string from, string to, string[] signals, string? origin, string directory, CancellationToken token)
        {
            Need(direction is "native-window-to-vcd" or "native-window-to-fst-via-vcd" or ExportFileDirection,
                "ExchangeDirection", "This resource exports only its registered recording.");
            Need(origin != null, "ProjectionOrigin", "Export requires an explicit exact time origin.");
            if (direction == ExportFileDirection) return ExportFstFile(from, to, signals, origin!, directory, token);
            token.ThrowIfCancellationRequested(); var projection = ServiceVcd.Export(source, new(from, to, signals), origin!, true);
            token.ThrowIfCancellationRequested();
            string format = direction == "native-window-to-vcd" ? "vcd" : "fst", encoding = format == "vcd" ? "utf8" : "base64";
            byte[] content = Utf8.GetBytes(projection.Vcd); object? tool = null;
            if (format == "fst")
            {
                Need(tools != null, "ToolUnavailable", "Trusted external converters are not configured.", TraceOperationResult.Unavailable);
                string temporary = Path.Combine(directory, "projection.vcd"); File.WriteAllBytes(temporary, content);
                try { var result = tools!.Convert("vcd-to-fst", temporary, token); content = ReadPinned(result.OutputPath, result.OutputHash, token); tool = Tool(result); }
                finally { File.Delete(temporary); }
            }
            var sidecar = CanonicalJson.Parse(projection.SidecarJson, FileLimit);
            return new { direction, format, encoding, content = format == "vcd" ? projection.Vcd : Convert.ToBase64String(content), contentHash = Hash(content), contentBytes = content.Length,
                sidecar = new { json = projection.SidecarJson, hash = projection.SidecarHash },
                projection = new { from, to, signalIds = signals, originTime = origin, comparison = "FinalPerTimestamp", nativeAuthority = false, nativeLossless = false },
                losses = sidecar.GetProperty("losses"), tool };
        }
        private object ExportFstFile(string from, string to, string[] signals, string origin, string directory, CancellationToken token)
        {
            Need(tools?.SupportsFileTransfer == true, "ToolUnavailable", "The pinned file-transfer converters are unavailable.", TraceOperationResult.Unavailable);
            string intermediate = Path.Combine(directory, "projection.vcd");
            try
            {
                var projection = ServiceVcd.ExportFile(source, new(from, to, signals), origin, intermediate, true,
                    ServiceFormatTools.MaximumTransferFileBytes, token);
                var result = tools!.ConvertFile("vcd-to-fst", intermediate, projection.ContentHash, token);
                string target = Path.Combine(directory, "projection.fst");
                File.Move(result.OutputPath, target);
                token.ThrowIfCancellationRequested();
                return new { direction = ExportFileDirection, format = "fst",
                    artifact = new { path = Path.GetRelativePath(root, target).Replace('\\', '/'), sha256 = result.OutputHash, bytes = result.OutputBytes },
                    intermediate = new { sha256 = projection.ContentHash, bytes = projection.ContentBytes },
                    projection = new { projection.From, projection.To, projection.Frames, projection.Samples, projection.SignalBindings, signalIds = signals, originTime = origin,
                        comparison = "FinalPerTimestamp", nativeAuthority = false, nativeLossless = false },
                    losses = projection.Losses, tool = Tool(result) };
            }
            finally { File.Delete(intermediate); }
        }
        private object Import(ServiceImportRegistration input, string direction, string from, string to, string[] signals, string? requestedOrigin,
            string directory, ServiceRequest request, ServiceContext context, CancellationToken token)
        {
            if (direction == ImportFileDirection)
                return ImportFstFile(input, from, to, signals, requestedOrigin, directory, request, context, token);
            Need(direction == (input.Format == "vcd" ? "vcd-to-imported-recording" : "fst-to-imported-recording-via-vcd"),
                "ExchangeDirection", "Import direction must match this trusted registered input.");
            byte[] raw = ReadPinned(input.Path, input.ExpectedHash, token);
            string? sidecar = input.SidecarPath == null ? null : Utf8.GetString(ReadPinned(input.SidecarPath, input.SidecarHash!, token));
            bool reused = imported.TryGetValue(input.ResourceId + "/recording", out var recording);
            ServiceTraceIndex? candidate = null;
            try
            {
                if (!reused)
                {
                    object? tool = null; string vcd;
                    if (input.Format == "fst")
                    {
                        Need(tools != null, "ToolUnavailable", "Trusted external converters are not configured.", TraceOperationResult.Unavailable);
                        var result = tools!.Convert("fst-to-vcd", input.Path, token); vcd = Utf8.GetString(ReadPinned(result.OutputPath, result.OutputHash, token)); tool = Tool(result);
                    }
                    else vcd = Utf8.GetString(raw);
                    var converted = ServiceVcd.Import(vcd, sidecar, input.SidecarHash, true);
                    token.ThrowIfCancellationRequested();
                    string origin = sidecar == null ? "0" : CanonicalJson.Parse(sidecar, FileLimit).GetProperty("origin").GetString()!;
                    Need(requestedOrigin == null || requestedOrigin == origin, "OriginMismatch", "Requested import origin differs from the verified sidecar or default0.");
                    string temporary = Path.Combine(directory, "import.ndjson"); File.WriteAllText(temporary, converted.Ndjson, Utf8);
                    try
                    {
                        candidate = ServiceTraceIndex.Build(new ServiceTraceIndexOptions { Root = Path.Combine(directory, "recording"), SourcePath = temporary,
                            ResourceId = input.ResourceId + "/recording", ExpectedTraceHash = converted.TraceHash, MaxStoreBytes = 8388608,
                            MaxIndexBytes = 1048576, MaxCacheBytes = Math.Min(FileLimit, source.Context.Limits.MaxCacheBytes),
                            MaxReadBytes = source.Context.Limits.MaxReadBytes }, token);
                    }
                    finally { File.Delete(temporary); }
                    recording = new(candidate, converted.MetadataRestored, converted.Losses, origin, tool);
                }
                var ready = recording!;
                Need(requestedOrigin == null || requestedOrigin == ready.Origin, "OriginMismatch", "Requested import origin differs from the verified sidecar or default0.");
                var window = ready.Index.Query(new(from, to, signals), token);
                VerifyPin(input.Path, input.ExpectedHash, token);
                if (input.SidecarPath != null) VerifyPin(input.SidecarPath, input.SidecarHash!, token);
                object data = new { direction, resourceId = ready.Index.Context.Identity.ResourceId,
                    context = CanonicalJson.Parse(ServiceWire.ContextJson(ready.Index.Context), 262144), header = ready.Index.Header.Data, window,
                    ready.MetadataRestored, originTime = ready.Origin, ready.Losses, ready.Tool, reused, nativeAuthority = false };
                Fits(request, context, data);
                if (!reused)
                {
                    token.ThrowIfCancellationRequested();
                    app.Register(ready.Index.CreateResource()); own(ready.Index); imported.Add(input.ResourceId + "/recording", ready); candidate = null;
                }
                return data;
            }
            finally { candidate?.Dispose(); }
        }
        private object ImportFstFile(ServiceImportRegistration input, string from, string to, string[] signals, string? requestedOrigin,
            string directory, ServiceRequest request, ServiceContext context, CancellationToken token)
        {
            Need(input.Format == "fst" && input.SidecarPath == null, "ExchangeDirection",
                "File import accepts a registered FST and an explicit time origin, without an inline metadata sidecar.");
            Need(tools?.SupportsFileTransfer == true, "ToolUnavailable", "The pinned file-transfer converters are unavailable.", TraceOperationResult.Unavailable);
            string id = input.ResourceId + "/file-recording";
            bool reused = imported.TryGetValue(id, out var recording);
            string origin = requestedOrigin ?? recording?.Origin ?? "0";
            ServiceTraceIndex? candidate = null;
            try
            {
                if (!reused)
                {
                    string temporary = Path.Combine(directory, "import.ndjson");
                    var converted = tools!.ConvertFile("fst-to-vcd", input.Path, input.ExpectedHash, token);
                    try
                    {
                        var receipt = ServiceVcd.ImportFile(converted.OutputPath, converted.OutputHash, temporary, origin, true, token);
                        candidate = ServiceTraceIndex.Build(new ServiceTraceIndexOptions { Root = Path.Combine(directory, "recording"), SourcePath = temporary,
                            ResourceId = id, ExpectedTraceHash = receipt.ContentHash, MaxReadBytes = source.Context.Limits.MaxReadBytes,
                            MaxCacheBytes = source.Context.Limits.MaxCacheBytes }, token);
                        recording = new(candidate, false, receipt.Losses, origin, new { converter = Tool(converted),
                            intermediateSha256 = converted.OutputHash, intermediateBytes = converted.OutputBytes, receipt.Frames, receipt.Samples, receipt.From, receipt.To, receipt.SignalBindings });
                    }
                    finally { File.Delete(temporary); File.Delete(converted.OutputPath); }
                }
                var ready = recording!;
                Need(origin == ready.Origin, "OriginMismatch", "The registered index has a different physical time origin.");
                var window = ready.Index.Query(new(from, to, signals), token);
                var verified = ServiceFormatTools.HashFile(input.Path, ServiceFormatTools.MaximumTransferFileBytes, "FormatLimit", token);
                Need(verified.Hash == input.ExpectedHash, "ExchangePin", "The input differs from its registered hash.", TraceOperationResult.IntegrityMismatch);
                object data = new { direction = ImportFileDirection, resourceId = id,
                    context = CanonicalJson.Parse(ServiceWire.ContextJson(ready.Index.Context), 262144), header = ready.Index.Header.Data,
                    window, ready.MetadataRestored, originTime = ready.Origin, ready.Losses, ready.Tool, reused, nativeAuthority = false,
                    original = new { sha256 = verified.Hash, bytes = verified.Bytes } };
                Fits(request, context, data);
                RecordExchange(directory, ImportFileDirection, from, to, signals, origin);
                if (!reused)
                {
                    token.ThrowIfCancellationRequested();
                    app.Register(ready.Index.CreateResource()); own(ready.Index); imported.Add(id, ready); candidate = null;
                }
                return data;
            }
            finally { candidate?.Dispose(); }
        }

        public void Dispose() { lock (gate) { disposed = true; imported.Clear(); } }
    }
    private static object Tool(ServiceFormatToolResult result) => new
    { result.CallId, elapsedMilliseconds = checked((long)Math.Ceiling(result.Seconds * 1000)), result.ExitCode, result.Stopped };
    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Fits(ServiceRequest request, ServiceContext context, object data)
    {
        byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.services.reply.v1", requestId = request.RequestId, resourceId = request.ResourceId,
            contextId = context.ContextId, outcome = "Succeeded", underlyingOutcome = "NotEvaluated", data, continuation = (string?)null, error = (object?)null }, Json);
        Need(reply.Length <= context.Limits.MaxResponseBytes, "ResponseLimit", "Exchange content exceeds the bounded response envelope.", TraceOperationResult.ResourceLimit);
    }
    private static byte[] ReadPinned(string path, string expectedHash, CancellationToken token)
    {
        TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); long length = file.Length;
        Need(length is > 0 and <= FileLimit, "FormatLimit", "Pinned format input/output must fit2MiB.", TraceOperationResult.ResourceLimit);
        byte[] bytes = new byte[checked((int)length) + 1]; int count = 0, read;
        while (count < bytes.Length && (read = file.Read(bytes, count, bytes.Length - count)) != 0) { token.ThrowIfCancellationRequested(); count += read; }
        Need(count == length && file.Length == length && new FileInfo(path).Length == length && Hash(bytes.AsSpan(0, count)) == expectedHash,
            "ExchangePin", "Pinned input/output changed or differs from its exact registration.", TraceOperationResult.IntegrityMismatch);
        return bytes.AsSpan(0, count).ToArray();
    }
    private static void VerifyPin(string path, string expectedHash, CancellationToken token)
    {
        TraceFileBoundary.RejectLinks(path); using var file = File.OpenRead(path); long length = file.Length;
        Need(length is > 0 and <= FileLimit, "FormatLimit", "Pinned exchange file exceeds2MiB.", TraceOperationResult.ResourceLimit);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); Span<byte> bytes = stackalloc byte[8192]; long count = 0; int read;
        while (count <= length && (read = file.Read(bytes[..(int)Math.Min(bytes.Length, length + 1 - count)])) != 0)
        { token.ThrowIfCancellationRequested(); hash.AppendData(bytes[..read]); count += read; }
        Need(count == length && file.Length == length && new FileInfo(path).Length == length && Convert.ToHexStringLower(hash.GetHashAndReset()) == expectedHash,
            "ExchangePin", "Pinned exchange file changed during the operation.", TraceOperationResult.IntegrityMismatch);
    }
    private static void Need(bool value, string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest)
        => ServiceWire.Require(value, code, message, outcome);
}
