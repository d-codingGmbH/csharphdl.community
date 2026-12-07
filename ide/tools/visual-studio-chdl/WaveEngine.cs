using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Chdl.VisualStudio.Transport;
using Microsoft.VisualStudio.Threading;

namespace Chdl.VisualStudio
{
    internal sealed class WaveRegistration
    {
        internal readonly LocalRegistration Project;
        internal readonly string Node, Work;
        internal readonly JsonElement Recordings, MixedRecordings;
        internal WaveRegistration()
        {
            using (var document = ProjectWire.Parse(ProjectFiles.Read(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_REGISTRATION"), 65536), 65536))
            {
                var value = document.RootElement;
                bool hasMixed = value.TryGetProperty("mixedRecordings", out var mixed);
                if (hasMixed) ProjectWire.Closed(value, "schema", "projectRegistrationPath", "nodePath", "recordings", "mixedRecordings");
                else ProjectWire.Closed(value, "schema", "projectRegistrationPath", "nodePath", "recordings");
                ProjectWire.Need(ProjectWire.Text(value, "schema") == "chdl.services.m28.vs-wave-registration.v1", "Unsupported waveform registration.");
                Project = new LocalRegistration(ProjectWire.Text(value, "projectRegistrationPath", 4096));
                Node = ProjectFiles.Physical(ProjectWire.Text(value, "nodePath", 4096)); Work = Project.WorkRoot;
                Recordings = value.GetProperty("recordings").Clone();
                MixedRecordings = hasMixed ? mixed.Clone() : JsonSerializer.SerializeToElement(Array.Empty<object>());
                ProjectWire.Need(File.Exists(Node) && Recordings.ValueKind == JsonValueKind.Array && Recordings.GetArrayLength() <= 16 &&
                    MixedRecordings.ValueKind == JsonValueKind.Array && MixedRecordings.GetArrayLength() <= 32, "Registered waveform inputs are unavailable.");
            }
        }
    }
    internal sealed class WaveEngine
    {
        private readonly Process process;
        private readonly BoundedPipeReader reader;
        private readonly BoundedPipeWriter writer;
        private readonly Dictionary<string, TaskCompletionSource<JsonElement>> pending = new Dictionary<string, TaskCompletionSource<JsonElement>>();
        private readonly JoinableTaskFactory factory;
        private readonly Func<JsonElement, Task> receive;
        private readonly Task reading, errors;
        private int sequence, stopping;
        internal readonly string DirectoryPath;
        internal int ProcessId { get { return process.Id; } }
        internal WaveEngine(WaveRegistration registration, JoinableTaskFactory factory, Func<JsonElement, Task> receive)
        {
            this.factory = factory; this.receive = receive;
            DirectoryPath = ProjectFiles.Physical(Path.Combine(registration.Work, "wave-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(DirectoryPath);
            string state = Path.Combine(DirectoryPath, "workspace-state.json"), service = Path.Combine(DirectoryPath, "service.json"), config = Path.Combine(DirectoryPath, "engine.json");
            var project = registration.Project;
            ProjectFiles.WriteJson(service, new { workspaceRoot = project.Workspace, projectPath = project.Project, currentRoot = project.Current,
                oraclePath = project.Oracle, freezePath = project.Freeze, workspaceStatePath = state,
                waveforms = new { workRoot = DirectoryPath, recordings = registration.Recordings, mixedRecordings = registration.MixedRecordings } });
            ProjectFiles.WriteJson(config, new { schema = "chdl.services.m28.wave-engine.v1", dotnetPath = project.Dotnet, servicePath = project.Service,
                serviceConfigPath = service, workspaceStatePath = state, exitReceiptPath = Path.Combine(DirectoryPath, "backend-exit.json"),
                captureTransport = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_PROBE_REQUEST")) });
            string script = Path.Combine(Path.GetDirectoryName(typeof(WaveEngine).Assembly.Location), "debug/tools/services/waveforms/wave-host.cjs");
            ProjectFiles.Physical(script); ProjectWire.Need(File.Exists(script), "The installed waveform host is incomplete.");
            process = new Process { StartInfo = new ProcessStartInfo(registration.Node, "\"" + script + "\" \"" + config + "\"") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            process.StartInfo.EnvironmentVariables["DOTNET_ROOT"] = Path.GetDirectoryName(project.Dotnet);
            process.StartInfo.EnvironmentVariables["DOTNET_ROOT_X64"] = Path.GetDirectoryName(project.Dotnet);
            ProjectWire.Need(process.Start(), "The owned waveform host did not start."); var handle = process.Handle;
            ProjectFiles.WriteJson(Path.Combine(DirectoryPath, "engine-process.json"), new { processId = process.Id, startedUtc = process.StartTime.ToUniversalTime().ToString("o") });
            reader = new BoundedPipeReader(process.StandardOutput.BaseStream);
            writer = new BoundedPipeWriter(process.StandardInput.BaseStream, error => Fail(error));
            // The shared reader awaits pipe I/O. Start outside the IDE synchronization
            // context so an idle renderer frame never waits for a later command.
            reading = Task.Run(ReadAsync); errors = Task.Run(DrainAsync); Observe(reading); Observe(errors);
        }
        private void Observe(Task task) { var observed = task.ContinueWith(t => { var error = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); }
        private void Fail(Exception error)
        {
            lock (pending) { foreach (var item in pending.Values) item.TrySetException(error); pending.Clear(); }
        }
        private async Task DrainAsync()
        {
            int total = 0, count; var bytes = new byte[4096];
            while ((count = await process.StandardError.BaseStream.ReadAsync(bytes, 0, bytes.Length).ConfigureAwait(false)) != 0)
                if ((total += count) > 1048576) { Fail(new InvalidDataException("Waveform diagnostics exceed their bound.")); return; }
        }
        private async Task ReadAsync()
        {
            try
            {
                string line;
                while ((line = await reader.ReadAsync().ConfigureAwait(false)) != null)
                {
                    using (var document = ProjectWire.Parse(ProjectWire.Utf8.GetBytes(line), 262144))
                    {
                        var message = document.RootElement;
                        if (ProjectWire.Text(message, "kind") == "reply")
                        {
                            string id = ProjectWire.Text(message, "id"); TaskCompletionSource<JsonElement> completion;
                            lock (pending) { ProjectWire.Need(pending.TryGetValue(id, out completion), "Foreign or late waveform reply."); pending.Remove(id); }
                            completion.TrySetResult(message.Clone());
                        }
                        else
                        {
                            var value = message.Clone();
                            // Browser/source events must not block stdout drainage while a
                            // current editor callback is awaited by the JavaScript host.
                            var work = factory.RunAsync(async () => { await factory.SwitchToMainThreadAsync(); await receive(value); }); Observe(work.Task);
                        }
                    }
                }
                if (Volatile.Read(ref stopping) == 0) Fail(new EndOfStreamException("The owned waveform host exited."));
            }
            catch (Exception error) { Fail(error); throw; }
        }
        internal void Send(object value)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value); ProjectWire.Need(bytes.Length <= 262144, "Waveform input exceeds its bound.");
            writer.Enqueue(ProjectWire.Utf8.GetString(bytes));
        }
        internal async Task<JsonElement> RequestAsync(string operation, object parameters = null, int timeout = 65000)
        {
            string id = "command-" + Interlocked.Increment(ref sequence);
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pending) { ProjectWire.Need(pending.Count < 8 && Volatile.Read(ref stopping) == 0, "Too many pending waveform operations."); pending.Add(id, completion); }
            Send(new { kind = "command", id, operation, parameters = parameters ?? new { } });
            if (await Task.WhenAny(completion.Task, Task.Delay(timeout)).ConfigureAwait(false) != completion.Task)
            { lock (pending) pending.Remove(id); throw new TimeoutException("The waveform operation exceeded its finite deadline."); }
            var reply = await completion.Task.ConfigureAwait(false);
            if (ProjectWire.Text(reply, "outcome") != "Succeeded") throw new InvalidDataException(ProjectWire.Text(reply.GetProperty("error"), "code") + ": " + ProjectWire.Text(reply.GetProperty("error"), "message", 1024));
            return reply.GetProperty("data").Clone();
        }
        internal async Task CloseAsync()
        {
            if (Volatile.Read(ref stopping) != 0) return;
            try { await RequestAsync("close", timeout: 15000).ConfigureAwait(false); } catch (Exception) { /* EOF below still retires the owned backend. */ }
            if (Interlocked.Exchange(ref stopping, 1) != 0) return;
            writer.Stop(); writer.CloseStream();
            bool exited = await Task.Run(() => process.WaitForExit(15000)).ConfigureAwait(false);
            if (!exited) { process.Kill(); exited = await Task.Run(() => process.WaitForExit(5000)).ConfigureAwait(false); }
            ProjectFiles.WriteJson(Path.Combine(DirectoryPath, "engine-exit.json"), new { exitObserved = exited, exitCode = exited ? (int?)process.ExitCode : null });
            ProjectWire.Need(exited, "The owned waveform host stop is unconfirmed."); process.Dispose();
        }
    }
}
