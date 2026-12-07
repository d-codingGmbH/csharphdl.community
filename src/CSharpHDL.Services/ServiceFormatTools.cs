using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed class ServiceFormatToolsOptions
{
    public required string Root { get; init; }
    public required string ToolRoot { get; init; }
    public required string PythonPath { get; init; }
    public required string LimiterPath { get; init; }
    public required string LimiterHash { get; init; }
    public required IReadOnlyDictionary<string, string> ExpectedHashes { get; init; }
}
public sealed record ServiceFormatToolResult(string OutputPath, string OutputHash, long OutputBytes,
    double Seconds, int ExitCode, bool Stopped, string CallId);

/// <summary>Bounded external user-supplied converters; this grants no native execution or source authority.</summary>
public sealed class ServiceFormatTools
{
    private const int FileLimit = 2097152, StreamLimit = 1048576;
    private static readonly string[] Pins = ["bin/vcd2fst", "bin/fst2vcd", "libexec/vcd2fst", "libexec/fst2vcd", "libexec/realpath",
        "lib/libfst.1.dylib", "lib/libz.1.3.2.dylib", "license/LICENSE.gtkwave", "share/yosys/include/libs/fst/fstapi.h"];
    private readonly ServiceFormatToolsOptions options;
    private readonly Dictionary<string, string> expected;
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SignalGroup(int pid, int signal);
    private static bool GroupExists(int ownedPid) => SignalGroup(-ownedPid, 0) == 0 || Marshal.GetLastPInvokeError() != 3;
    public ServiceFormatTools(ServiceFormatToolsOptions options)
    {
        ServiceWire.Require(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "UnsupportedFormatHost",
            "This pinned converter profile requires its POSIX host.", TraceOperationResult.Unsupported);
        this.options = options;
        foreach (string path in new[] { options.Root, options.ToolRoot, options.PythonPath, options.LimiterPath }) TraceFileBoundary.RejectLinks(path);
        expected = options.ExpectedHashes.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        ServiceWire.Require(expected.Count == Pins.Length && Pins.All(p => expected.TryGetValue(p, out string? hash) && TraceWire.IsHash(hash)) &&
            TraceWire.IsHash(options.LimiterHash), "ToolPinMismatch", "Exact nine tool pins and limiter hash required.", TraceOperationResult.IntegrityMismatch);
    }
    public ServiceFormatToolResult Convert(string direction, string input, CancellationToken cancellation = default)
        => ConvertAsync(direction, input, cancellation).GetAwaiter().GetResult();

    private async Task<ServiceFormatToolResult> ConvertAsync(string direction, string input, CancellationToken cancellation)
    {
        string id = Guid.NewGuid().ToString("N"), directory = Path.Combine(options.Root, id);
        string stdoutPath = Path.Combine(directory, "stdout"), stderrPath = Path.Combine(directory, "stderr");
        var watch = Stopwatch.StartNew(); Process? process = null; int? exitCode = null; bool stopped = true, checkedBefore = false;
        int ownedPid = 0;
        long stdoutBytes = 0, stderrBytes = 0; string? inputHash = null; object? before = null, after = null;
        ServiceFormatToolResult? result = null; ServiceContractException? failure = null;
        var flood = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task drains = Task.CompletedTask;
        int Remaining(int seconds) => (int)Math.Clamp(seconds * 1000 - watch.ElapsedMilliseconds, 0, seconds * 1000);
        bool Alive() => ownedPid != 0 && (!process!.HasExited || GroupExists(ownedPid));
        async Task StopOwned()
        {
            if (ownedPid == 0) return;
            if (GroupExists(ownedPid)) SignalGroup(-ownedPid, 15);
            else if (!process!.HasExited) try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            int grace = Math.Min(200, Remaining(35));
            if (Alive() && grace > 0) await Task.Delay(grace).ConfigureAwait(false);
            if (GroupExists(ownedPid)) SignalGroup(-ownedPid, 9);
            if (!process!.HasExited) try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            while (Alive() && Remaining(35) > 0) await Task.Delay(Math.Min(25, Remaining(35))).ConfigureAwait(false);
        }
        async Task Drain(Stream source, string path, Action<long> observed)
        {
            await using var target = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            byte[] buffer = new byte[8192]; long count = 0;
            try
            {
                int read;
                while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) != 0)
                {
                    int retained = (int)Math.Min(read, Math.Max(0, StreamLimit - count));
                    if (retained > 0) await target.WriteAsync(buffer.AsMemory(0, retained)).ConfigureAwait(false);
                    count += read; observed(count); if (count > StreamLimit) flood.TrySetResult();
                }
            }
            catch (ObjectDisposedException) { }
        }
        try
        {
            TraceFileBoundary.RejectLinks(directory); Directory.CreateDirectory(directory);
            File.WriteAllBytes(stdoutPath, []); File.WriteAllBytes(stderrPath, []);
            ServiceWire.Require(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(), "ToolUnavailable", "The external converter requires POSIX process groups.", TraceOperationResult.Unavailable);
            cancellation.ThrowIfCancellationRequested();
            ServiceWire.Require(direction is "vcd-to-fst" or "fst-to-vcd", "MalformedToolResult", "Exact supported conversion direction required.");
            byte[] source = ReadBounded(input, "FormatInputLimit"); inputHash = Hash(source);
            before = CheckPins(); checkedBefore = true;
            ServiceWire.Require(File.Exists(options.PythonPath), "ToolUnavailable", "Configured Python host is unavailable.", TraceOperationResult.Unavailable);
            bool toFst = direction == "vcd-to-fst";
            string snapshot = Path.Combine(directory, toFst ? "input.vcd" : "input.fst"), output = Path.Combine(directory, toFst ? "output.fst" : "output.vcd");
            File.WriteAllBytes(snapshot, source);
            var start = new ProcessStartInfo(options.PythonPath) { UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = directory };
            foreach (string argument in new[] { options.LimiterPath, "--max-file-bytes", FileLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), "--",
                Path.Combine(options.ToolRoot, toFst ? "bin/vcd2fst" : "bin/fst2vcd") }) start.ArgumentList.Add(argument);
            if (!toFst) start.ArgumentList.Add("-f"); start.ArgumentList.Add(snapshot);
            if (!toFst) start.ArgumentList.Add("-o"); start.ArgumentList.Add(output);
            process = new Process { StartInfo = start }; process.Start(); ownedPid = process.Id; stopped = false;
            drains = Task.WhenAll(Drain(process.StandardOutput.BaseStream, stdoutPath, n => Interlocked.Exchange(ref stdoutBytes, n)),
                Drain(process.StandardError.BaseStream, stderrPath, n => Interlocked.Exchange(ref stderrBytes, n)));
            Task exited = process.WaitForExitAsync(), timeout = Task.Delay(Remaining(30)), canceled = Task.Delay(Timeout.Infinite, cancellation);
            Task reason = await Task.WhenAny(exited, timeout, canceled, flood.Task).ConfigureAwait(false);
            if (reason != exited)
            {
                string code = reason == flood.Task ? "ToolOutputLimit" : reason == canceled ? "Canceled" : "TimedOut";
                failure = new(code, "External converter stopped within its finite envelope.", code == "Canceled" ? TraceOperationResult.Canceled :
                    code == "TimedOut" ? TraceOperationResult.Incomplete : TraceOperationResult.ResourceLimit);
                await StopOwned().ConfigureAwait(false);
            }
            await Task.WhenAny(exited, Task.Delay(Remaining(35))).ConfigureAwait(false);
            if (GroupExists(ownedPid))
            {
                failure ??= new("MalformedToolResult", "Converter left surviving owned descendants.");
                await StopOwned().ConfigureAwait(false);
            }
            stopped = process.HasExited && !GroupExists(ownedPid); exitCode = process.HasExited ? process.ExitCode : null;
            await Task.WhenAny(drains, Task.Delay(Remaining(35))).ConfigureAwait(false);
            ServiceWire.Require(stopped && drains.IsCompletedSuccessfully, "ToolUnavailable", "Owned converter streams/process did not stop.", TraceOperationResult.Unavailable);
            if (failure is not null) throw failure;
            ServiceWire.Require(stdoutBytes <= StreamLimit && stderrBytes <= StreamLimit, "ToolOutputLimit", "Converter stream limit exceeded.", TraceOperationResult.ResourceLimit);
            if (exitCode != 0 && File.Exists(output))
                ServiceWire.Require(new FileInfo(output).Length < FileLimit, "ToolOutputLimit", "Converter reached its physical output ceiling.", TraceOperationResult.ResourceLimit);
            ServiceWire.Require(exitCode == 0, "MalformedToolResult", "Converter did not return success.");
            ServiceWire.Require(File.Exists(output) && new FileInfo(output).Length > 0, "MalformedToolResult", "Converter output is missing or empty.");
            byte[] converted = ReadBounded(output, "ToolOutputLimit");
            ServiceWire.Require(converted.Length > 0, "MalformedToolResult", "Converter output is empty.");
            result = new(output, Hash(converted), converted.LongLength, watch.Elapsed.TotalSeconds, exitCode.GetValueOrDefault(-1), stopped, id);
        }
        catch (OperationCanceledException) { failure = new("Canceled", "Conversion canceled.", TraceOperationResult.Canceled); }
        catch (ServiceContractException error) { failure = error; }
        catch (TraceContractException error) { failure = new("ToolUnavailable", error.Message, error.Outcome); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        { failure = new("ToolUnavailable", "Configured converter or owned files are unavailable.", TraceOperationResult.Unavailable); }
        finally
        {
            if (process is not null)
            {
                if (ownedPid != 0)
                {
                    try { if (Alive()) await StopOwned().ConfigureAwait(false); }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    stopped = !Alive(); if (process.HasExited) exitCode = process.ExitCode;
                    if (!stopped) failure ??= new("ToolUnavailable", "Owned converter group did not stop.", TraceOperationResult.Unavailable);
                }
                if (!drains.IsCompleted) await Task.WhenAny(drains, Task.Delay(Remaining(35))).ConfigureAwait(false);
                process.Dispose();
            }
            if (checkedBefore)
            {
                try { after = CheckPins(); }
                catch (ServiceContractException error) { failure ??= error; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or TraceContractException)
                { failure ??= new("ToolUnavailable", "Tool pins could not be rechecked.", TraceOperationResult.Unavailable); }
            }
            try
            {
                TraceFileBoundary.RejectLinks(Path.Combine(directory, "call.json"));
                File.WriteAllText(Path.Combine(directory, "call.json"), JsonSerializer.Serialize(new
            {
                schema = "chdl.services.m24.format-tool-call.v1", callId = id, direction, inputHash,
                outcome = failure is null ? "Pass" : "Fail", code = failure?.Code, exitCode, stopped,
                seconds = watch.Elapsed.TotalSeconds, stdoutBytes, stderrBytes, streamLimit = StreamLimit, fileLimit = FileLimit,
                before, after, output = failure is null ? result : null,
                packaging = "External user-supplied converters; no redistribution or native-goal claim."
                }));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or TraceContractException)
            { failure ??= new("ToolUnavailable", "Owned call evidence could not be written.", TraceOperationResult.Unavailable); }
        }
        if (failure is not null) throw failure;
        return result!;
    }
    private object CheckPins()
    {
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in Pins)
        {
            string hash = Hash(ReadBounded(Path.Combine(options.ToolRoot, name), "ToolPinMismatch")); actual.Add(name, hash);
            ServiceWire.Require(hash == expected[name], "ToolPinMismatch", "External converter closure changed.", TraceOperationResult.IntegrityMismatch);
        }
        string limiter = Hash(ReadBounded(options.LimiterPath, "ToolPinMismatch"));
        ServiceWire.Require(limiter == options.LimiterHash, "ToolPinMismatch", "Configured file limiter changed.", TraceOperationResult.IntegrityMismatch);
        return new { files = actual, limiter };
    }
    private static byte[] ReadBounded(string path, string limitCode)
    {
        TraceFileBoundary.RejectLinks(path);
        ServiceWire.Require(File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.Directory), "ToolUnavailable", "Ordinary absolute local file required.", TraceOperationResult.Unavailable);
        // Trusted host configuration selects ordinary files; no arbitrary wire path is accepted here.
        long declared = new FileInfo(path).Length;
        ServiceWire.Require(declared > 0 && declared <= FileLimit, limitCode, "Nonempty bounded trusted ordinary file required.", TraceOperationResult.ResourceLimit);
        using var source = File.OpenRead(path); byte[] bytes = new byte[FileLimit + 1]; int length = 0, read;
        while (length < bytes.Length && (read = source.Read(bytes, length, bytes.Length - length)) != 0) length += read;
        ServiceWire.Require(length > 0 && length <= FileLimit && new FileInfo(path).Length == length, limitCode,
            "Converter input/output or pin exceeds its finite byte ceiling or changed while reading.", TraceOperationResult.ResourceLimit);
        return bytes.AsSpan(0, length).ToArray();
    }
    private static string Hash(byte[] bytes) => System.Convert.ToHexStringLower(SHA256.HashData(bytes));
}
