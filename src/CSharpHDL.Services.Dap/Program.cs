using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;
using CSharpHDL.Services;
using CSharpHDL.Traces;

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || args[0] != "--index-config") return 2;
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            TraceFileBoundary.RejectLinks(args[1]);
            using var config = File.OpenRead(args[1]);
            if (config.Length is <= 0 or > 65536) throw Error("ConfigurationLimit", "Bounded trusted index configuration required.", TraceOperationResult.ResourceLimit);
            byte[] bytes = new byte[checked((int)config.Length)]; config.ReadExactly(bytes);
            _ = CanonicalJson.Parse(bytes, 65536);
            var options = JsonSerializer.Deserialize<ServiceTraceIndexOptions>(bytes, Json) ?? throw Error("Configuration", "Index configuration required.");
            using var index = ServiceTraceIndex.Open(options);
            var debug = new ServiceRecordedDebug(index); var app = new ServiceApplication();
            app.Register(index.CreateResource()); app.Register(debug.CreateResource());
            return await new RecordedAdapter(index, debug, app, Console.OpenStandardInput(), Console.OpenStandardOutput(), stop.Token).Run();
        }
        catch (Exception e) when (e is ServiceContractException or TraceContractException or ProtocolContractException or IOException or
            UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or OverflowException or OperationCanceledException)
        { Console.Error.WriteLine(e is ServiceContractException s ? s.Code : "RecordedDapUnavailable"); return 1; }
    }
    internal static ServiceContractException Error(string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest) => new(code, message, outcome);
    internal static void Require(bool condition, string code, string message)
    { if (!condition) throw Error(code, message); }
}

internal sealed class RecordedAdapter(ServiceTraceIndex index, ServiceRecordedDebug debug, ServiceApplication app,
    Stream input, Stream output, CancellationToken cancellation)
{
    private int sequence, generation; private bool initialized, extensions, configured, exiting, terminated;
    private string? session; private JsonElement position;
    private readonly JsonElement[] sources = index.Header.Data.GetProperty("sources").EnumerateArray().ToArray();
    private sealed record SharedReply(JsonElement Value);
    private static string Text(JsonElement value, string name)
    { Need(value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String, "Schema", "String field required."); return item.GetString()!; }
    private static void Need(bool condition, string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest)
    { if (!condition) throw Program.Error(code, message, outcome); }
    private static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value, Program.Json);
    private static void Closed(JsonElement value, string[] required, params string[] optional)
    {
        Need(value.ValueKind == JsonValueKind.Object && required.All(n => value.TryGetProperty(n, out _)) &&
            value.EnumerateObject().All(p => required.Contains(p.Name) || optional.Contains(p.Name)), "Schema", "Closed complete DAP arguments required.");
    }
    private static int Integer(JsonElement value, string name)
    {
        Need(value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out _), "Schema", "Small integer handle required.");
        return value.GetProperty(name).GetInt32();
    }
    private JsonElement Call(string operation, object parameters)
    {
        string json = JsonSerializer.Serialize(new { schema = ServiceWire.RequestSchema, requestId = "dap/" + sequence,
            operation, resourceId = debug.Context.Identity.ResourceId, expectedContextId = debug.Context.ContextId, parameters }, Program.Json);
        var reply = CanonicalJson.Parse(app.Dispatch(json, cancellation), 262144);
        if (Text(reply, "outcome") != "Succeeded")
        {
            var error = reply.GetProperty("error"); string code = error.ValueKind == JsonValueKind.Object ? Text(error, "code") : Text(reply, "outcome");
            string message = error.ValueKind == JsonValueKind.Object ? Text(error, "message") : "Recorded operation did not succeed.";
            _ = Enum.TryParse<TraceOperationResult>(Text(reply, "outcome"), out var outcome);
            throw Program.Error(code, message, outcome);
        }
        return reply.GetProperty("data").Clone();
    }
    private void Active() => Need(session != null, "ClosedDebugSession", "Launch a recorded session before this operation.", TraceOperationResult.NotFound);
    private IEnumerable<string> FrameSignals()
    {
        Active(); string instance = Text(position, "instanceId"), domain = Text(position, "clockDomainId"), clock = Text(position, "clockId");
        return index.Header.Signals.Where(s => s.InstanceId == instance && s.ClockDomainId == domain && s.ClockId == clock).Select(s => s.SignalId);
    }
    private JsonElement Inspect()
    {
        Active();
        return Inspect([Text(position, "signalId")]);
    }
    private JsonElement Inspect(string[] ids)
    {
        var data = Call("debug.inspect", new { sessionId = session, signalIds = ids }); position = data.GetProperty("position").Clone(); return data;
    }
    private void Renew(JsonElement data)
    {
        Need(generation < 1000000, "HandleLimit", "Recorded handle generation exhausted.", TraceOperationResult.ResourceLimit);
        session = Text(data, "sessionId"); position = data.GetProperty("position").Clone(); generation++;
    }
    private object SourceDescriptor(string path)
    {
        int reference = Array.FindIndex(sources, s => Text(s, "path") == path) + 1;
        Need(reference > 0, "UnknownSource", "Retained source witness is unavailable.");
        return new { name = path.Split('/')[^1], path, sourceReference = reference, origin = "retained historical source" };
    }
    private static (int Line, int Column) Coordinates(string text, int offset)
    {
        Need(offset >= 0 && offset <= text.Length, "SourceSpan", "UTF16 source offset is outside its retained witness.");
        int line = 1, column = 1;
        for (int i = 0; i < offset; i++)
        {
            if (text[i] == '\r') { line++; column = 1; if (i + 1 < offset && text[i + 1] == '\n') i++; }
            else if (text[i] is '\n' or '\u0085' or '\u2028' or '\u2029') { line++; column = 1; } else column++;
        }
        return (line, column);
    }
    private object Handle(string command, JsonElement args)
    {
        if (command == "initialize")
        {
            Need(!initialized, "AlreadyInitialized", "DAP adapter is already initialized.");
            Closed(args, ["adapterID"], "chdlExtensionVersion", "clientID", "clientName", "locale", "linesStartAt1", "columnsStartAt1", "pathFormat",
                "supportsVariableType", "supportsVariablePaging", "supportsRunInTerminalRequest", "supportsMemoryReferences", "supportsProgressReporting", "supportsInvalidatedEvent", "supportsMemoryEvent", "supportsStartDebuggingRequest");
            Need(Text(args, "adapterID") == "chdl-m24-recorded", "WrongAdapter", "The recorded adapter ID is required.", TraceOperationResult.Unsupported);
            if (args.TryGetProperty("chdlExtensionVersion", out var version))
            { Need(version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int n) && n == 1, "UnsupportedVersion", "Only extension version 1 is supported.", TraceOperationResult.Unsupported); extensions = true; }
            foreach (string name in new[] { "linesStartAt1", "columnsStartAt1" })
                if (args.TryGetProperty(name, out var one)) Need(one.ValueKind == JsonValueKind.True, "UnsupportedCoordinates", "This profile uses one-based UTF16 source coordinates.");
            if (args.TryGetProperty("pathFormat", out var format)) Need(format.GetString() == "path", "UnsupportedCoordinates", "Logical source paths are required.");
            initialized = true;
            return new { supportsConfigurationDoneRequest = true, supportsTerminateRequest = true, supportsCancelRequest = false,
                supportsStepBack = false, supportsEvaluateForHovers = false, chdl = new { extensionVersion = extensions ? (int?)1 : null,
                    extensions = !extensions ? [] : index.Header.IsWide
                        ? new[] { "chdl/recordedSelect", "chdl/recordedInspect", "chdl/traceWindow", "chdl/source" }
                        : new[] { "chdl/recordedSelect", "chdl/traceWindow", "chdl/source" },
                    indexContextId = index.Context.ContextId, debugContextId = debug.Context.ContextId,
                    indexContext = CanonicalJson.Parse(ServiceWire.ContextJson(index.Context)), debugContext = CanonicalJson.Parse(ServiceWire.ContextJson(debug.Context)),
                    recorded = true, executionOccurred = false, underlyingOutcome = "NotEvaluated" } };
        }
        Need(initialized, "NotInitialized", "Initialize the recorded adapter first.");
        if (command.StartsWith("chdl/", StringComparison.Ordinal))
        {
            Need(extensions, "ExtensionNotNegotiated", "Negotiate CHDL extension version 1 first.", TraceOperationResult.Unsupported);
            if (command == "chdl/recordedSelect")
            {
                Active(); Closed(args, ["ordinal", "instanceId", "clockDomainId", "clockId"]);
                var data = Call("debug.select", new { sessionId = session, ordinal = Text(args, "ordinal"), instanceId = Text(args, "instanceId"), clockDomainId = Text(args, "clockDomainId"), clockId = Text(args, "clockId") });
                Renew(data); return data;
            }
            if (command == "chdl/recordedInspect" && index.Header.IsWide)
            {
                Active(); Closed(args, ["signalId", "bitOffset", "bitCount"]);
                return Call("debug.inspect", new { sessionId = session, signalIds = new[] { Text(args, "signalId") },
                    bitOffset = Integer(args, "bitOffset"), bitCount = Integer(args, "bitCount") });
            }
            Need(command is "chdl/traceWindow" or "chdl/source", "Unsupported", "Unknown recorded extension.", TraceOperationResult.Unsupported);
            var request = ServiceWire.ParseRequest(args.GetRawText());
            Need(request.Operation == (command == "chdl/traceWindow" ? "trace.window" : "source.resolve") && request.ResourceId == index.Context.Identity.ResourceId,
                "ForeignContext", "Extension must select its exact shared index operation/resource.", TraceOperationResult.ForeignContext);
            return new SharedReply(CanonicalJson.Parse(app.Dispatch(args.GetRawText(), cancellation), 262144));
        }
        switch (command)
        {
            case "launch":
                Need(session == null, "ActiveDebugSession", "A recorded session is already open.");
                Closed(args, ["ordinal", "instanceId", "clockDomainId", "clockId"], "type", "name", "request", "noDebug", "__sessionId");
                if (args.TryGetProperty("type", out var adapterType)) Need(adapterType.GetString() == "chdl-m24-recorded", "WrongAdapter", "Recorded adapter type required.");
                if (args.TryGetProperty("request", out var requestKind)) Need(requestKind.GetString() == "launch", "Unsupported", "Only recorded launch is supported.");
                if (args.TryGetProperty("noDebug", out var noDebug)) Need(noDebug.ValueKind == JsonValueKind.False, "Unsupported", "The recorded profile supplies inspection rather than an execution launch.");
                var opened = Call("debug.open", new { ordinal = Text(args, "ordinal"), instanceId = Text(args, "instanceId"), clockDomainId = Text(args, "clockDomainId"), clockId = Text(args, "clockId") });
                Renew(opened); return opened;
            case "configurationDone":
                Closed(args, []); _ = Inspect(); configured = true;
                return new { recorded = true, executionOccurred = false };
            case "threads":
                Closed(args, []); _ = Inspect();
                return new { threads = new[] { new { id = 1, name = "Retained recording" } } };
            case "stackTrace":
                Closed(args, ["threadId"], "startFrame", "levels", "format"); Need(Integer(args, "threadId") == 1, "UnknownThread", "Unknown recorded thread.");
                if (args.TryGetProperty("startFrame", out var start)) Need(start.GetInt32() == 0, "FrameLimit", "Only the selected recorded frame exists.");
                if (args.TryGetProperty("levels", out var levels)) Need(levels.GetInt32() >= 0, "FrameLimit", "Nonnegative frame limit required.");
                _ = Inspect(); var span = position.GetProperty("source"); string path = Text(span, "path");
                string sourceText = Text(sources.Single(s => Text(s, "path") == path), "text");
                var first = Coordinates(sourceText, span.GetProperty("start").GetInt32());
                var end = Coordinates(sourceText, checked(span.GetProperty("start").GetInt32() + span.GetProperty("length").GetInt32()));
                return new { stackFrames = new[] { new { id = generation, name = Text(position, "instanceId") + " @ " + Text(position, "phase"),
                    source = SourceDescriptor(path), line = first.Line, column = first.Column, endLine = end.Line, endColumn = end.Column, chdlSample = position } }, totalFrames = 1 };
            case "scopes":
                Closed(args, ["frameId"]); Active(); Need(Integer(args, "frameId") == generation, "StaleFrame", "Frame handle belongs to another recorded selection.", TraceOperationResult.Stale); _ = Inspect();
                if (index.Header.IsWide)
                    return new { scopes = new[] { new { name = "Recorded values", variablesReference = 1000000 + generation, namedVariables = FrameSignals().Count(), expensive = false } } };
                return new { scopes = new[] { new { name = "Recorded values", variablesReference = 1000000 + generation, expensive = false } } };
            case "variables":
                Closed(args, ["variablesReference"], index.Header.IsWide ? ["start", "count", "filter"] : []);
                Active(); Need(Integer(args, "variablesReference") == 1000000 + generation, "StaleVariables", "Variable handle belongs to another recorded selection.", TraceOperationResult.Stale);
                IEnumerable<string> ids = FrameSignals();
                if (index.Header.IsWide)
                {
                    int offset = args.TryGetProperty("start", out _) ? Integer(args, "start") : 0;
                    int count = args.TryGetProperty("count", out _) ? Integer(args, "count") : 0;
                    Need(offset >= 0 && count >= 0, "VariableRange", "Variable paging requires nonnegative positions and counts.");
                    string? filter = args.TryGetProperty("filter", out _) ? Text(args, "filter") : null;
                    Need(filter is null or "indexed" or "named", "VariableFilter", "Unknown variable filter.");
                    int limit = index.Context.Limits.MaxSignals;
                    ids = filter == "indexed" ? [] : ids.Skip(offset).Take(count == 0 ? limit : Math.Min(count, limit));
                }
                var selected = ids.ToArray();
                if (selected.Length == 0)
                    return new { variables = Array.Empty<object>(), missingSignalIds = Array.Empty<string>(), recorded = true, executionOccurred = false };
                var inspected = Inspect(selected);
                return new { variables = inspected.GetProperty("values").EnumerateArray().Select(record =>
                {
                    var sample = record.GetProperty("sample"); var value = sample.GetProperty("value"); string bits = Text(value, "bits");
                    string? label = record.GetProperty("enumLabel").ValueKind == JsonValueKind.String ? Text(record, "enumLabel") : null;
                    return new { name = Text(sample, "signalId"), value = label == null ? bits : label + " (" + bits + ")", type = Text(sample, "typeId"), variablesReference = 0,
                        chdlSample = sample, canonicalCellId = Text(record, "canonicalCellId"), enumLabel = label };
                }).ToArray(), missingSignalIds = inspected.GetProperty("missingSignalIds"), recorded = true, executionOccurred = false };
            case "source":
                Closed(args, ["sourceReference"], "source"); _ = Inspect(); int reference = Integer(args, "sourceReference");
                Need(reference > 0 && reference <= sources.Length, "UnknownSourceReference", "Source reference is not a retained witness.");
                return new { content = Text(sources[reference - 1], "text"), mimeType = "text/x-csharp", chdl = new { hash = Text(sources[reference - 1], "hash"), sourceMode = "historical" } };
            case "disconnect": case "terminate":
                Closed(args, [], "restart", "terminateDebuggee", "suspendDebuggee");
                if (args.TryGetProperty("restart", out var restart)) Need(restart.ValueKind == JsonValueKind.False, "Unsupported", "Recorded sessions cannot restart execution.");
                Close(); exiting = true; return new { recorded = true, executionOccurred = false };
            default: throw Program.Error("Unsupported", "Command is unavailable in the read-only recorded profile.", TraceOperationResult.Unsupported);
        }
    }
    private void Close()
    {
        if (session != null) { try { _ = Call("debug.close", new { sessionId = session }); } catch (ServiceContractException) { } session = null; }
    }
    public async Task<int> Run()
    {
        try
        {
            while (!exiting)
            {
                byte[]? raw;
                try { raw = await ReadFrame(); }
                catch (ServiceContractException e) { await Failure(0, "unknown", e); return 1; }
                if (raw == null) break;
                int requestSeq = 0; string command = "unknown";
                try
                {
                    var request = CanonicalJson.Parse(raw, 65536);
                    requestSeq = Integer(request, "seq"); command = Text(request, "command");
                    Closed(request, ["seq", "type", "command"], "arguments");
                    Need(requestSeq > 0 && Text(request, "type") == "request" && command.Length is > 0 and <= 128, "Schema", "Bounded DAP request required.");
                    var args = request.TryGetProperty("arguments", out var parameters) ? parameters : Element(new { });
                    Need(args.ValueKind == JsonValueKind.Object, "Schema", "DAP arguments must be an object.");
                    object body = Handle(command, args);
                    if (body is SharedReply shared)
                    {
                        bool success = Text(shared.Value, "outcome") == "Succeeded";
                        await Send(new { seq = ++sequence, type = "response", request_seq = requestSeq, command, success, body = shared.Value,
                            message = success ? null : Text(shared.Value, "outcome") });
                    }
                    else await Send(new { seq = ++sequence, type = "response", request_seq = requestSeq, command, success = true, body });
                    if (command == "initialize") await Event("initialized", new { });
                    if (command == "configurationDone" || command == "chdl/recordedSelect" && configured)
                        await Event("stopped", new { reason = command == "configurationDone" ? "entry" : "pause", threadId = 1, allThreadsStopped = true,
                            description = "Recorded position; no execution occurred", chdl = new { recorded = true, executionOccurred = false } });
                }
                catch (ServiceContractException e) { await Failure(requestSeq, command, e); }
                catch (OperationCanceledException) { await Failure(requestSeq, command, Program.Error("Canceled", "Recorded request canceled.", TraceOperationResult.Canceled)); return 3; }
                catch (Exception e) when (e is JsonException or ProtocolContractException or InvalidOperationException or ArgumentException or KeyNotFoundException or OverflowException or NullReferenceException)
                { await Failure(requestSeq, command, Program.Error("Schema", "Malformed bounded DAP request.")); }
            }
            return 0;
        }
        finally
        {
            Close();
            try { if (!terminated) { terminated = true; await Event("terminated", new { chdl = new { recorded = true, executionOccurred = false } }); } }
            catch (IOException) { }
        }
    }
    private Task Failure(int requestSeq, string command, ServiceContractException error) => Send(new
    {
        seq = ++sequence, type = "response", request_seq = requestSeq, command, success = false, message = error.Code,
        body = new { error = new { id = 1, format = error.Message, showUser = true }, chdl = new { code = error.Code, outcome = error.Outcome.ToString(), recorded = true, executionOccurred = false, underlyingOutcome = "NotEvaluated" } }
    });
    private Task Event(string name, object body) => Send(new { seq = ++sequence, type = "event", @event = name, body });
    private async Task Send(object value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Program.Json);
        Need(bytes.Length <= 262144, "ResponseLimit", "DAP response exceeds 256 KiB.");
        await output.WriteAsync(Encoding.ASCII.GetBytes("Content-Length: " + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n"));
        await output.WriteAsync(bytes); await output.FlushAsync();
    }
    private async Task<byte[]?> ReadFrame()
    {
        var header = new List<byte>(); byte[] one = new byte[1];
        while (true)
        {
            int count = await input.ReadAsync(one, cancellation);
            if (count == 0) { Need(header.Count == 0, "TruncatedFrame", "DAP header ended prematurely."); return null; }
            Need(one[0] is > 0 and <= 127 && header.Count < 4096, "HeaderLimit", "Bounded ASCII DAP header required.", TraceOperationResult.ResourceLimit); header.Add(one[0]);
            if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
        }
        int length = -1;
        foreach (string line in Encoding.ASCII.GetString(header.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = line.IndexOf(':'); Need(colon > 0, "FrameHeader", "Header field required."); string name = line[..colon], value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                Need(length == -1 && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int _) && value.Length > 0 && value[0] != '0', "FrameHeader", "One canonical Content-Length required.");
                length = int.Parse(value, CultureInfo.InvariantCulture);
            }
            else Need(name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase), "FrameHeader", "Unknown DAP header field.");
        }
        Need(length is > 0 and <= 65536, "RequestLimit", "DAP request exceeds 64 KiB.", TraceOperationResult.ResourceLimit);
        byte[] body = new byte[length];
        try { await input.ReadExactlyAsync(body, cancellation); } catch (EndOfStreamException) { throw Program.Error("TruncatedFrame", "DAP body ended prematurely.", TraceOperationResult.Incomplete); }
        return body;
    }
}
