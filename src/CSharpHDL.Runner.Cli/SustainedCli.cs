using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Runner;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner.Cli;

internal static class SustainedCli
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static int ReadTrace(string[] args)
    {
        try
        {
            var flags = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length || args[i] is not ("--input" or "--from-fs" or "--to-fs")
                    || !flags.TryAdd(args[i], args[i + 1]))
                    throw new FormatException("Invalid or repeated trace-read option.");
            }
            if (!flags.TryGetValue("--input", out string? path)) throw new FormatException("Missing trace --input.");
            RuntimeTime? from = flags.TryGetValue("--from-fs", out string? low) ? RuntimeTime.Parse(low) : null;
            RuntimeTime? to = flags.TryGetValue("--to-fs", out string? high) ? RuntimeTime.Parse(high) : null;
            if (from is { } start && to is { } end && start.CompareTo(end) > 0) throw new FormatException("Reversed trace window.");
            using var input = File.OpenRead(path);
            var coverage = SustainedTraceReader.Read(input, header => Console.WriteLine(JsonSerializer.Serialize(header, Json)),
                episode =>
                {
                    if (from is null && to is null) return;
                    var time = RuntimeTime.Parse(episode.TimeFs);
                    if ((from is null || time.CompareTo(from.Value) >= 0) && (to is null || time.CompareTo(to.Value) <= 0))
                        Console.WriteLine(JsonSerializer.Serialize(episode, Json));
                });
            string requestedRangeStatus = "RecordedRange";
            if (coverage.EvictedEpisodes != 0 && from is { } requestedStart && coverage.OldestFs is { } oldest
                && requestedStart.CompareTo(RuntimeTime.Parse(oldest)) < 0)
                requestedRangeStatus = "IncludesEvictedHistory";
            else if (to is { } requestedEnd && (coverage.NewestFs is null
                || requestedEnd.CompareTo(RuntimeTime.Parse(coverage.NewestFs)) > 0))
                requestedRangeStatus = "IncludesUnrecordedHistory";
            Console.WriteLine(JsonSerializer.Serialize(new { kind = "coverage", coverage, requestedRangeStatus }, Json));
            return coverage.Complete && requestedRangeStatus == "RecordedRange" ? 0 : RunnerCli.Exit("Incomplete");
        }
        catch (Exception error) when (error is IOException or JsonException or FormatException or RuntimeException
            or ArgumentException or InvalidOperationException or KeyNotFoundException or NullReferenceException or OverflowException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { kind = "coverage", status = "Incomplete", code = "InvalidTrace" }, Json));
            return RunnerCli.Exit("Incomplete");
        }
    }

    internal static int Run(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        SustainedRunResult result;
        string? modelHash = null;
        try
        {
            var flags = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length || args[i] is not ("--model" or "--model-sha256" or "--inputs"
                    or "--until-fs" or "--deadline-ms" or "--seeds" or "--final-signals"
                    or "--clock-half-period-fs" or "--clock-first-rising-fs"
                    or "--trace" or "--trace-file" or "--trace-window" or "--trace-signals") || !flags.TryAdd(args[i], args[i + 1]))
                    throw new FormatException("Invalid or repeated simulation option.");
            }
            string Require(string flag) => flags.TryGetValue(flag, out string? value) ? value
                : throw new FormatException($"Missing required simulation option {flag}.");
            var model = RuntimeLoader.LoadCanonicalFrozen(File.ReadAllText(Require("--model"), new UTF8Encoding(false, true)),
                Require("--model-sha256"), cancellationToken: cancel.Token);
            modelHash = model.ContentHash;
            var seeds = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal);
            if (flags.TryGetValue("--seeds", out string? seedPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(seedPath));
                foreach (var item in document.RootElement.EnumerateObject())
                    seeds.Add(item.Name, Value(model, item.Name, item.Value.GetString(), cancel.Token));
            }
            RuntimeTime? until = flags.TryGetValue("--until-fs", out string? time) ? RuntimeTime.Parse(time) : null;
            TimeSpan? deadline = flags.TryGetValue("--deadline-ms", out string? ms)
                ? TimeSpan.FromMilliseconds(uint.Parse(ms, NumberStyles.None, CultureInfo.InvariantCulture)) : null;
            string[]? signals = flags.TryGetValue("--final-signals", out string? ids) ? ids.Split(',') : null;
            SustainedClockOptions? clock = flags.TryGetValue("--clock-half-period-fs", out string? half)
                ? new(RuntimeTime.Parse(half), flags.TryGetValue("--clock-first-rising-fs", out string? first) ? RuntimeTime.Parse(first) : null)
                : null;
            if (clock == null && flags.ContainsKey("--clock-first-rising-fs"))
                throw new FormatException("A first rising time requires a clock half period.");
            var sourcePath = clock != null ? flags.GetValueOrDefault("--inputs") : Require("--inputs");
            string mode = flags.GetValueOrDefault("--trace", "none");
            if (mode is not ("none" or "full" or "window")
                || (mode == "none") == flags.ContainsKey("--trace-file")
                || (mode == "window") != flags.ContainsKey("--trace-window")
                || (mode == "window") != flags.ContainsKey("--trace-signals"))
                throw new FormatException("Trace mode must be none, full with a trace file, or window with a trace file, size and signal IDs.");
            int windowSize = mode == "window" ? int.Parse(Require("--trace-window"), NumberStyles.None, CultureInfo.InvariantCulture) : 0;
            if (mode == "window" && windowSize == 0) throw new FormatException("Trace window size must be positive.");
            using var trace = mode == "none" ? null : OpenTrace(Require("--trace-file"));
            SustainedTraceRecorder? recording = mode switch
            {
                "full" => SustainedTraceRecorder.Full(trace!),
                "window" => SustainedTraceRecorder.SelectedWindow(trace!, windowSize, Require("--trace-signals").Split(',')),
                _ => null
            };
            SustainedRunResult Execute(Func<CancellationToken, IEnumerable<IReadOnlyList<RuntimeInputEvent>>>? timestamps)
            {
                if (clock != null)
                    return SustainedRunner.RunFixedClock(model, clock, timestamps, seeds, signals, until, deadline, cancel.Token, recording);
                return SustainedRunner.Run(model, timestamps!, seeds, signals, until, deadline, cancel.Token, recording);
            }
            if (sourcePath == null) result = Execute(null);
            else if (sourcePath == "-")
            {
                // A redirected console read can block even after the runner is canceled.
                // The CLI owns the process and waits only while the caller still wants input.
                result = Execute(token => ReadTimestamps(
                    ct => Task.Run(Console.ReadLine, ct).WaitAsync(ct).GetAwaiter().GetResult(), model, token));
            }
            else
            {
                using var reader = new StreamReader(sourcePath, new UTF8Encoding(false, true));
                result = Execute(token => ReadTimestamps(
                    ct => reader.ReadLineAsync(ct).AsTask().GetAwaiter().GetResult(), model, token));
            }
        }
        catch (RuntimeException error) when (error.Failure == RuntimeFailure.Canceled && cancel.IsCancellationRequested)
        { result = Error("Canceled", "CallerCancel", error.Message); }
        catch (RuntimeException error)
        { result = Error(error.Failure == RuntimeFailure.ResourceLimit ? "ResourceLimit" : "Rejected", error.Diagnostic.Code, error.Message); }
        catch (TraceOpenException error) { result = Error("Incomplete", "RecordingIo", error.Message); }
        catch (IOException error) { result = Error("Incomplete", "InputReadFailed", error.Message); }
        catch (OutOfMemoryException) { result = Error("ResourceLimit", "AllocationFailed", "Unable to allocate live simulation state."); }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException or InvalidOperationException or OverflowException)
        { result = Error("Rejected", "InvalidOptions", error.Message); }
        finally { Console.CancelKeyPress -= handler; }

        Console.WriteLine(JsonSerializer.Serialize(new { schema = "chdl.runner.sustained-result.v1",
            profile = "sustained-v1", modelHash, result }, Json));
        return result.Status == "Completed" ? 0 : RunnerCli.Exit(result.Status);
    }

    private static SustainedRunResult Error(string status, string code, string message) =>
        new(status, code, message, null, null, null, 0, new Dictionary<string, string>());

    private static FileStream OpenTrace(string path)
    {
        try { return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new TraceOpenException(error); }
    }

    private sealed class TraceOpenException(Exception inner) : IOException("Unable to create the requested trace file.", inner);

    private static IEnumerable<IReadOnlyList<RuntimeInputEvent>> ReadTimestamps(Func<CancellationToken, string?> readLine, LoadedModel model,
        CancellationToken token)
    {
        while (readLine(token) is { } line)
            yield return ParseTimestamp(line, model, token);
    }

    private static IReadOnlyList<RuntimeInputEvent> ParseTimestamp(string line, LoadedModel model, CancellationToken token)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var row = Fields(document.RootElement, "timeFs", "writes");
            var time = RuntimeTime.Parse(row["timeFs"].GetString()!, cancellationToken: token);
            var events = new List<RuntimeInputEvent>();
            foreach (var item in row["writes"].EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                var write = Fields(item, "id", "signal", "bits");
                string signal = write["signal"].GetString()!;
                events.Add(new RuntimeInputEvent(write["id"].GetString()!, time, signal,
                    Value(model, signal, write["bits"].GetString(), token)));
            }
            return events;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException
            or KeyNotFoundException)
        { throw new RuntimeException(RuntimeFailure.InvalidValue, "Expected one complete timestamp and exact typed writes per input line."); }
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement element, params string[] names)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in element.EnumerateObject())
            if (!names.Contains(item.Name, StringComparer.Ordinal) || !fields.TryAdd(item.Name, item.Value))
                throw new FormatException("Unexpected or duplicate field.");
        if (fields.Count != names.Length) throw new FormatException("Required input field is missing.");
        return fields;
    }

    private static RuntimeValue Value(LoadedModel model, string id, string? bits, CancellationToken token)
    {
        if (bits is null || !model.Bindings.TryGetValue(id, out var port) || port.OwnerKind != RuntimeOwnerKind.ExternalInput)
            throw new RuntimeException(RuntimeFailure.InvalidValue, "Input write must identify an admitted external input and exact bits.");
        return IrProfile.IsM31(model.Model.Profile)
            ? RuntimeValue.CreateM31(port.Storage.Type, bits, model.Limits, token)
            : new RuntimeValue(port.Storage.Type, bits, model.Limits, token);
    }
}
