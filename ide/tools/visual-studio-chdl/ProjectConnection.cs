using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Chdl.VisualStudio
{
    // Each client owns one fixed service process. Project inspection stays passive;
    // only the explicitly constructed test adapter can request native test work.
    internal sealed class ProjectConnection
    {
        private readonly Process process;
        private readonly string directory, statePath, configurationPath, owner;
        private readonly LocalRegistration registration;
        private readonly bool testsEnabled;
        private readonly SemaphoreSlim sending = new SemaphoreSlim(1, 1);
        private readonly byte[] chunk = new byte[4096];
        private readonly MemoryStream frame = new MemoryStream();
        private int next, count, sequence, stopping, diagnosticBytes, processId;
        private Task stoppingTask;
        private readonly object stopGate = new object();
        private readonly object replyGate = new object();
        private TaskCompletionSource<byte[]> pending;
        private string pendingId;
        internal event Action Failed;
        internal int ProcessId { get { return processId; } }
        internal int Requests { get { return sequence; } }
        internal bool ExitObserved { get; private set; }
        internal int? ObservedExitCode { get; private set; }
        internal string LastFailure { get; private set; }
        internal string LifecycleReceiptPath { get; private set; }
        internal bool IsAlive { get { return Volatile.Read(ref stopping) == 0 && !process.HasExited; } }
        internal ProjectConnection(LocalRegistration registration, string owner, long generation, bool testsEnabled = false)
        {
            this.registration = registration; this.owner = owner; this.testsEnabled = testsEnabled;
            directory = ProjectFiles.Physical(Path.Combine(registration.WorkRoot, "m27-" + Guid.NewGuid().ToString("N")));
            ProjectWire.Need(!Directory.Exists(directory), "The private service directory already exists."); Directory.CreateDirectory(directory);
            statePath = Path.Combine(directory, "workspace-state.json"); configurationPath = Path.Combine(directory, "service.json");
            WriteState(generation, false);
            ProjectFiles.WriteJson(configurationPath, new { workspaceRoot = registration.Workspace, projectPath = registration.Project, currentRoot = registration.Current,
                oraclePath = registration.Oracle, freezePath = registration.Freeze, workspaceStatePath = statePath });
            string arguments = "\"" + registration.Service + "\" --config \"" + configurationPath + "\"";
            if (testsEnabled)
            {
                LifecycleReceiptPath = ProjectFiles.Physical(Path.Combine(registration.WorkRoot, "vstest-service-" + Guid.NewGuid().ToString("N") + ".json"));
                arguments += " --lifecycle-receipt \"" + LifecycleReceiptPath + "\"";
            }
            var start = new ProcessStartInfo(registration.Dotnet, arguments)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = registration.Workspace };
            start.EnvironmentVariables["DOTNET_ROOT"] = Path.GetDirectoryName(registration.Dotnet);
            start.EnvironmentVariables["DOTNET_ROOT_X64"] = Path.GetDirectoryName(registration.Dotnet);
            start.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            process = new Process { StartInfo = start };
            try
            {
                ProjectWire.Need(process.Start(), "The local project service did not start."); processId = process.Id;
                Observe(ReadRepliesAsync()); Observe(DrainDiagnosticsAsync());
                // VSTest can start its host BelowNormal. The fixed compiler
                // service uses the same normal priority as the ordinary CLI,
                // so its bounded admission is not inherited background work.
                try { process.PriorityClass = ProcessPriorityClass.Normal; }
                catch (InvalidOperationException) when (ExitObserved || Volatile.Read(ref stopping) != 0 || process.HasExited) { /* Preserve the pipe reader's original startup failure. */ }
                catch (System.ComponentModel.Win32Exception) when (ExitObserved || Volatile.Read(ref stopping) != 0 || process.HasExited) { /* An already exited peer needs no scheduling change. */ }
            }
            catch
            {
                // Bootstrap must join its child before throwing. This cleanup
                // only drains owned streams/processes and never awaits IDE work.
#pragma warning disable VSTHRD002
                if (processId != 0) StopAsync().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
                else { CleanupFiles(); process.Dispose(); }
                throw;
            }
        }
        internal void WriteState(long generation, bool dirty)
        {
            ProjectWire.Need(generation > 0, "The source generation is invalid.");
            ProjectFiles.WriteJson(statePath, new { schema = "chdl.services.r1.workspace-state.v1", ownerId = owner, generation, dirty });
        }
        private void Observe(Task task)
        { var observation = task.ContinueWith(t => { var ignored = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); }
        private async Task FailAsync(string code, Exception error)
        {
            LastFailure = LastFailure ?? code;
            lock (replyGate) { if (pending != null) { pending.TrySetException(error); pending = null; pendingId = null; } }
            try { var callback = Failed; if (callback != null) callback(); }
            finally { await StopAsync().ConfigureAwait(false); }
        }
        private async Task DrainDiagnosticsAsync()
        {
            try
            {
                var buffer = new byte[4096]; int read;
                while ((read = await process.StandardError.BaseStream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
                {
                    if (Interlocked.Add(ref diagnosticBytes, read) > 1048576)
                    { await FailAsync("ServiceOutputLimit", new InvalidDataException("The project service exceeded its diagnostic limit.")).ConfigureAwait(false); return; }
                }
            }
            catch (Exception error) when (error is IOException || error is ObjectDisposedException || error is InvalidOperationException)
            { if (Volatile.Read(ref stopping) == 0) await FailAsync("ServiceDiagnosticStream", error).ConfigureAwait(false); }
        }
        private async Task ReadRepliesAsync()
        {
            try
            {
                while (Volatile.Read(ref stopping) == 0)
                {
                    byte[] raw = await ReadLineAsync().ConfigureAwait(false);
                    if (Volatile.Read(ref stopping) != 0) return;
                    ProjectWire.Need(raw != null, "The project service ended its response stream.");
                    using (var document = ProjectWire.Parse(raw, 262144))
                    {
                        var reply = document.RootElement; ProjectWire.Closed(reply, "schema", "requestId", "outcome", "contextId", "data", "error");
                        ProjectWire.Need(ProjectWire.Text(reply, "schema") == "chdl.services.r1.reply.v1", "Unsupported project reply version.");
                        if (reply.GetProperty("requestId").ValueKind == JsonValueKind.Null)
                        {
                            ProjectWire.Need(ProjectWire.Text(reply, "outcome") != "Succeeded" && reply.GetProperty("contextId").ValueKind == JsonValueKind.Null &&
                                reply.GetProperty("data").ValueKind == JsonValueKind.Null, "An uncorrelated reply cannot publish project data.");
                            var error = reply.GetProperty("error"); ProjectWire.Closed(error, "code", "message");
                            LastFailure = ProjectWire.Text(error, "code"); ProjectWire.Text(error, "message", 1024);
                            throw new InvalidDataException("The local project service could not open its current inputs (" + LastFailure + "). Save, build and refresh before retrying.");
                        }
                        lock (replyGate)
                        {
                            ProjectWire.Need(pending != null && ProjectWire.Text(reply, "requestId") == pendingId, "Unexpected or late project response.");
                            pending.TrySetResult(raw); pending = null; pendingId = null;
                        }
                    }
                }
            }
            catch (Exception error)
            { if (Volatile.Read(ref stopping) == 0) await FailAsync("ServiceProtocol", error).ConfigureAwait(false); }
        }
        internal async Task<ProjectView> DiscoverAsync(string expectedContext, int timeoutMilliseconds = 60000)
        {
            try
            {
                var reply = await RequestAsync("r1.discover", expectedContext, new Dictionary<string, object>(), timeoutMilliseconds).ConfigureAwait(false);
                var result = new ProjectView(reply);
                ProjectWire.Need(expectedContext == null || result.ContextId == expectedContext, "Discovery changed its expected context.");
                return result;
            }
            catch { LastFailure = LastFailure ?? "ServiceProtocol"; await StopAsync().ConfigureAwait(false); throw; }
        }
        internal async Task<JsonElement> RequestAsync(string operationName, string expectedContext, object parameters, int timeoutMilliseconds = 60000)
        {
            ProjectWire.Need(operationName == "r1.discover" || testsEnabled && new[] { "r1.test.start", "r1.test.status", "r1.test.cancel", "r1.test.release" }.Contains(operationName), "This connection does not admit that operation.");
            ProjectWire.Need(operationName == "r1.discover" || expectedContext != null, "Test work requires a discovered current context.");
            ProjectWire.Need(timeoutMilliseconds > 0 && timeoutMilliseconds <= 120000, "The query timeout exceeds its two-minute maximum.");
            ProjectWire.Need(await sending.WaitAsync(0).ConfigureAwait(false), "A project query is already running.");
            try
            {
                ProjectWire.Need(Volatile.Read(ref stopping) == 0 && !process.HasExited && ++sequence <= 512, "The owned project service is unavailable or its request budget is exhausted.");
                string requestId = owner + "/" + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.services.r1.request.v1", requestId, operation = operationName,
                    resourceId = ProjectWire.Resource, expectedContextId = expectedContext, parameters });
                ProjectWire.Need(bytes.Length < 65536, "Project request exceeds 64 KiB.");
                var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (replyGate) { ProjectWire.Need(pending == null && Volatile.Read(ref stopping) == 0, "The project request was retired."); pending = completion; pendingId = requestId; }
                var operation = ExchangeAsync(bytes, completion.Task);
                if (await Task.WhenAny(operation, Task.Delay(timeoutMilliseconds)).ConfigureAwait(false) != operation)
                {
                    LastFailure = "QueryTimeout";
                    Observe(operation);
                    await StopAsync().ConfigureAwait(false); throw new TimeoutException("Project inspection timed out. Build explicitly if needed, then refresh.");
                }
                byte[] raw = await operation.ConfigureAwait(false);
                ProjectWire.Need(raw != null, "The project service ended before replying.");
                using (var document = ProjectWire.Parse(raw, 262144))
                {
                    var reply = document.RootElement; ProjectWire.Closed(reply, "schema", "requestId", "outcome", "contextId", "data", "error");
                    ProjectWire.Need(ProjectWire.Text(reply, "schema") == "chdl.services.r1.reply.v1" && ProjectWire.Text(reply, "requestId") == requestId, "The project response belongs to another request.");
                    if (ProjectWire.Text(reply, "outcome") != "Succeeded")
                    {
                        ProjectWire.Need(reply.GetProperty("data").ValueKind == JsonValueKind.Null, "A failed query published project data.");
                        var error = reply.GetProperty("error"); ProjectWire.Closed(error, "code", "message"); LastFailure = ProjectWire.Text(error, "code");
                        throw new InvalidDataException("The current project is unavailable or stale. Save sources, build explicitly if needed, then refresh.");
                    }
                    ProjectWire.Need(reply.GetProperty("error").ValueKind == JsonValueKind.Null, "A successful query contains an error.");
                    ProjectWire.Need(expectedContext == null || ProjectWire.Hash(reply, "contextId") == expectedContext, "The response changed its expected context."); return reply.Clone();
                }
            }
            catch { LastFailure = LastFailure ?? "ServiceProtocol"; await StopAsync().ConfigureAwait(false); throw; }
            finally { sending.Release(); }
        }
        private async Task<byte[]> ExchangeAsync(byte[] bytes, Task<byte[]> reading)
        {
            var input = process.StandardInput.BaseStream;
            await input.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false); await input.WriteAsync(new byte[] { 10 }, 0, 1).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
            // Completion is supplied solely by this connection's independent pipe reader.
#pragma warning disable VSTHRD003
            return await reading.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        private async Task<byte[]> ReadLineAsync()
        {
            while (true)
            {
                while (next < count)
                {
                    byte value = chunk[next++];
                    if (value == 10) { byte[] bytes = frame.ToArray(); frame.SetLength(0); return bytes; }
                    ProjectWire.Need(frame.Length < 262144, "Project response exceeds 256 KiB."); frame.WriteByte(value);
                }
                next = 0; count = await process.StandardOutput.BaseStream.ReadAsync(chunk, 0, chunk.Length).ConfigureAwait(false);
                if (count == 0) { ProjectWire.Need(frame.Length == 0, "The project response was truncated."); return null; }
            }
        }
        internal Task StopAsync()
        {
            lock (stopGate)
            {
                if (stoppingTask == null || stoppingTask.IsFaulted && !ExitObserved)
                {
                    Interlocked.Exchange(ref stopping, 1);
                    lock (replyGate) { if (pending != null) { pending.TrySetException(new OperationCanceledException("The owned project request was retired.")); pending = null; pendingId = null; } }
                    stoppingTask = StopCoreAsync();
                }
                return stoppingTask;
            }
        }
        private async Task StopCoreAsync()
        {
            try
            {
                try { process.StandardInput.BaseStream.Close(); }
                catch (Exception error) when (error is InvalidOperationException || error is IOException) { /* A peer may already have closed its pipe; still join the owned process. */ }
                bool stopped = await StopOwnedProcessAsync(process.WaitForExit, process.Kill).ConfigureAwait(false);
                ProjectWire.Need(stopped, "The owned service stop is unconfirmed; keep its recovery directory.");
                ExitObserved = true; ObservedExitCode = process.ExitCode;
                process.StandardOutput.BaseStream.Close(); process.StandardError.BaseStream.Close(); CleanupFiles();
            }
            finally { if (ExitObserved) process.Dispose(); }
        }
        internal static async Task<bool> StopOwnedProcessAsync(Func<int, bool> waitForExit, Action kill)
        {
            if (await Task.Run(() => waitForExit(5000)).ConfigureAwait(false)) return true;
            try { kill(); }
            catch (Exception error) when (error is InvalidOperationException || error is System.ComponentModel.Win32Exception)
            {
                // Windows can refuse termination after the owned process has
                // already started exiting. Only observed exit resolves that race.
                if (await Task.Run(() => waitForExit(2000)).ConfigureAwait(false)) return true;
                throw;
            }
            return await Task.Run(() => waitForExit(2000)).ConfigureAwait(false);
        }
        private void CleanupFiles()
        {
            ProjectFiles.Physical(directory);
            if (!Directory.Exists(directory)) return;
            // Unknown recovery material is preserved, never recursively deleted.
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                ProjectWire.Need(entry == statePath || entry == configurationPath, "Unexpected private recovery material; cleanup requires inspection.");
            if (File.Exists(statePath)) { ProjectFiles.Physical(statePath); File.Delete(statePath); }
            if (File.Exists(configurationPath)) { ProjectFiles.Physical(configurationPath); File.Delete(configurationPath); }
            Directory.Delete(directory, false);
        }
    }
}
