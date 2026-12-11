using System;
using System.ComponentModel.Design;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.3.0")]
[assembly: AssemblyInformationalVersion("1.0.3")]
namespace Chdl.VisualStudio
{
    internal static class WorkspaceCommands
    {
        internal static readonly Guid Group = new Guid("6d0bc327-3560-49ca-bc31-a042fcd85a37");
        internal const uint OpenProject = 0x1200, OpenWaveform = 0x1203;

        internal static void Post(IServiceProvider services, uint command)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var shell = services.GetService(typeof(SVsUIShell)) as IVsUIShell;
            if (shell == null) throw new InvalidOperationException("The IDE shell is unavailable.");
            Guid group = Group; object input = null;
            // VSCT display names are not guaranteed automation command names.
            // Post the same registered command used by the native menu.
            ErrorHandler.ThrowOnFailure(shell.PostExecCommand(ref group, command, 0, ref input));
        }
    }

    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("C# HDL", "Explicit hardware project inspection", "0.10.1")]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideBindingPath]
    [ProvideObject(typeof(HardwareProtocol))]
    [ProvideToolWindow(typeof(ProjectWindow), Transient = true, Style = VsDockStyle.Tabbed, Window = "3ae79031-e1bc-11d0-8f78-00a0c9110057")]
    [ProvideToolWindow(typeof(WaveformWindow), Transient = true, DocumentLikeTool = true, Style = VsDockStyle.MDI, Width = 1000, Height = 700)]
    [ProvideToolWindow(typeof(HardwareWindow), Transient = true)]
    [ProvideToolWindow(typeof(WorkflowWindow), Transient = true)]
    [ProvideToolWindow(typeof(CompositionWindow), Transient = true)]
    [Guid("a8c72ab7-550e-4e81-8afa-d4c44a20d727")]
    public sealed class ProjectPackage : AsyncPackage
    {
        private static readonly Guid Commands = WorkspaceCommands.Group;
        protected override async Task InitializeAsync(CancellationToken token, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var commands = await GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
            if (commands == null) throw new InvalidOperationException("The IDE command service is unavailable.");
            commands.AddCommand(new OleMenuCommand((s, e) => Execute(async () => { await ShowToolWindowAsync(typeof(ProjectWindow), 0, true, DisposalToken); }), new CommandID(Commands, (int)WorkspaceCommands.OpenProject)));
            var probe = new OleMenuCommand((s, e) => Execute(ProbeAsync), new CommandID(Commands, 0x1201));
            probe.BeforeQueryStatus += (s, e) => { probe.Visible = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M27_PROBE_REQUEST")); };
            commands.AddCommand(probe);
            commands.AddCommand(new OleMenuCommand((s, e) => Execute(() => { HardwareDebug.Launch(this); return Task.CompletedTask; }), new CommandID(Commands, 0x1202)));
            commands.AddCommand(new OleMenuCommand((s, e) => Execute(async () => { await ShowToolWindowAsync(typeof(WaveformWindow), 0, true, DisposalToken); }), new CommandID(Commands, (int)WorkspaceCommands.OpenWaveform)));
            var waveProbe = new OleMenuCommand((s, e) => Execute(WaveProbeAsync), new CommandID(Commands, 0x1204));
            waveProbe.BeforeQueryStatus += (s, e) => waveProbe.Visible = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_PROBE_REQUEST")); commands.AddCommand(waveProbe);
            commands.AddCommand(new OleMenuCommand((s, e) => Execute(async () => { await ShowToolWindowAsync(typeof(HardwareWindow), 0, true, DisposalToken); }), new CommandID(Commands, 0x1205)));
            commands.AddCommand(new OleMenuCommand((s, e) => Execute(async () => { await ShowToolWindowAsync(typeof(WorkflowWindow), 0, true, DisposalToken); }), new CommandID(Commands, 0x1207)));
            commands.AddCommand(new OleMenuCommand((s, e) => Execute(async () => { await ShowToolWindowAsync(typeof(CompositionWindow), 0, true, DisposalToken); }), new CommandID(Commands, 0x1208)));
            var r2Probe = new OleMenuCommand((s, e) => Execute(CompositionProbeAsync), new CommandID(Commands, 0x1209));
            r2Probe.BeforeQueryStatus += (s, e) => r2Probe.Visible = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M32_PROBE_REQUEST")); commands.AddCommand(r2Probe);
            var hardwareProbe = new OleMenuCommand((s, e) => Execute(HardwareProbeAsync), new CommandID(Commands, 0x1206));
            hardwareProbe.BeforeQueryStatus += (s, e) => hardwareProbe.Visible = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M28_DEBUG_PROBE_REQUEST")); commands.AddCommand(hardwareProbe);
        }
        private void Execute(Func<Task> action)
        {
            var work = JoinableTaskFactory.RunAsync(async () =>
            {
                try { await action(); }
                catch (Exception error) { await JoinableTaskFactory.SwitchToMainThreadAsync(); ActivityLog.LogError(nameof(ProjectPackage), error.ToString()); VsShellUtilities.ShowMessageBox(this, "Check the explicit local project-service registration and compiler diagnostics. Details are available in the Visual Studio activity log.", "C# HDL project unavailable", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST); }
            });
        }
        private async Task ProbeAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            // A pure state observation must remain available after Clean has
            // removed the service payload. Runtime operations still validate
            // artifacts through ProjectControl's ordinary registration path.
            var registration = new LocalRegistration(Environment.GetEnvironmentVariable("CHDL_M27_REGISTRATION"), false);
            string requestPath = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M27_PROBE_REQUEST"));
            string resultPath = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M27_PROBE_RESULT"));
            string prefix = registration.WorkRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            ProjectWire.Need(requestPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && resultPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.Equals(requestPath, resultPath, StringComparison.OrdinalIgnoreCase), "The explicit development probe must remain in its operator work directory.");
            using (var request = ProjectWire.Parse(ProjectFiles.Read(requestPath, 4096), 4096))
            {
                string requestId = ProjectWire.Text(request.RootElement, "requestId");
                ProjectWire.Need(requestId.Length == 32 && requestId.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f'), "A bounded fresh native request identity is required.");
                string replyPath = resultPath + "." + requestId + ".json";
                ProjectWire.Need(!File.Exists(replyPath), "Preserve the existing native request reply.");
                object data = null, error = null; string outcome = "Succeeded";
                try
                {
                    var window = FindToolWindow(typeof(ProjectWindow), 0, false) as ProjectWindow;
                    ProjectWire.Need(window != null && window.Control != null, "Open the hardware project view before probing its native state.");
                    data = await window.Control.ProbeAsync(request.RootElement);
                }
                catch (Exception failure) { outcome = "Unavailable"; error = new { code = failure.GetType().Name, message = "The actual native project observation could not complete.", developmentDetail = failure.ToString() }; }
                ProjectFiles.WriteJson(replyPath, new { schema = "chdl.services.m27.probe-reply.v1", requestId, outcome, data, error });
            }
        }
        private async Task CompositionProbeAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(); var registration = new CompositionRegistration();
            string request = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M32_PROBE_REQUEST"));
            string result = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M32_PROBE_RESULT"));
            string prefix = registration.Work.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            ProjectWire.Need(request.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.Equals(request, result, StringComparison.OrdinalIgnoreCase), "Keep the composition UI probe in its owned private work directory.");
            using (var document = ProjectWire.Parse(ProjectFiles.Read(request, 65536), 65536))
            {
                var value = document.RootElement; ProjectWire.Closed(value, "schema", "requestId", "operation", "argument");
                ProjectWire.Need(ProjectWire.Text(value, "schema") == "chdl.services.m32.vs-probe-request.v1", "Exact composition UI probe schema required.");
                string id = ProjectWire.Text(value, "requestId"); ProjectWire.Need(id.Length == 32 && id.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f'), "A fresh composition UI observation identity is required.");
                string reply = result + "." + id + ".json"; ProjectWire.Need(!File.Exists(reply), "Preserve the previous actual composition UI observation.");
                object data = null, error = null; string outcome = "Succeeded";
                try
                {
                    var window = FindToolWindow(typeof(CompositionWindow), 0, false) as CompositionWindow; ProjectWire.Need(window != null && window.Control != null, "Open the actual composition native window first.");
                    var argument = value.GetProperty("argument"); ProjectWire.Need(argument.ValueKind == JsonValueKind.Null || argument.ValueKind == JsonValueKind.Object, "Closed composition UI argument required.");
                    var observed = await window.Control.ProbeAsync(ProjectWire.Text(value, "operation"), argument.ValueKind == JsonValueKind.Null ? null : Newtonsoft.Json.Linq.JObject.Parse(argument.GetRawText()));
                    data = System.Text.Json.JsonSerializer.Deserialize<JsonElement>(observed.ToString(Newtonsoft.Json.Formatting.None));
                }
                catch (Exception failure) { outcome = "Unavailable"; error = new { code = failure.GetType().Name, message = failure.Message, developmentDetail = failure.ToString() }; }
                byte[] bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.services.m32.vs-probe-reply.v1", requestId = id, outcome, data, error });
                ProjectWire.Need(bytes.Length <= 262144, "Actual composition UI observation exceeds256KiB."); string temporary = reply + ".tmp";
                try { using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) await stream.WriteAsync(bytes, 0, bytes.Length); File.Move(temporary, reply); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
        private async Task HardwareProbeAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            string request = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M28_DEBUG_PROBE_REQUEST"));
            string result = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M28_DEBUG_PROBE_RESULT"));
            string registration = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M28_DEBUG_REGISTRATION"));
            using (var profile = ProjectWire.Parse(ProjectFiles.Read(registration, 65536), 65536))
            {
                string work = ProjectFiles.Physical(ProjectWire.Text(profile.RootElement, "workRoot", 4096));
                ProjectWire.Need(request.StartsWith(work + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && result.StartsWith(work + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && request != result, "Keep the native debug probe in its private work directory.");
            }
            using (var document = ProjectWire.Parse(ProjectFiles.Read(request, 65536), 65536))
            {
                string id = ProjectWire.Text(document.RootElement, "requestId");
                ProjectWire.Need(id.Length == 32 && id.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f'), "A fresh native debug observation identity is required.");
                string reply = result + "." + id + ".json"; ProjectWire.Need(!File.Exists(reply), "Preserve the previous native debug reply.");
                object data = null, error = null; string outcome = "Succeeded";
                try
                {
                    var window = FindToolWindow(typeof(HardwareWindow), 0, false) as HardwareWindow; ProjectWire.Need(window != null, "Open the native hardware debug window first.");
                    string operation = ProjectWire.Text(document.RootElement, "operation");
                    var parameters = document.RootElement.TryGetProperty("parameters", out var value) ? Newtonsoft.Json.Linq.JObject.Parse(value.GetRawText()) : new Newtonsoft.Json.Linq.JObject();
                    var observed = await window.Control.ProbeAsync(operation, parameters);
                    data = System.Text.Json.JsonSerializer.Deserialize<JsonElement>(observed.ToString(Newtonsoft.Json.Formatting.None));
                }
                catch (Exception failure) { outcome = "Unavailable"; error = new { code = failure.GetType().Name, message = failure.Message, developmentDetail = failure.ToString() }; }
                byte[] bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.services.m28.hardware-probe-reply.v1", requestId = id, outcome, data, error });
                ProjectWire.Need(bytes.Length <= 262144, "Native debug observation exceeds its bound."); string temporary = reply + ".tmp";
                try { using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) await stream.WriteAsync(bytes, 0, bytes.Length); File.Move(temporary, reply); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
        private async Task WaveProbeAsync()
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var registration = new WaveRegistration();
            string request = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_PROBE_REQUEST"));
            string result = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_PROBE_RESULT"));
            string prefix = registration.Work.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            ProjectWire.Need(request.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && request != result, "Keep the explicit waveform probe in its private operator directory.");
            using (var document = ProjectWire.Parse(ProjectFiles.Read(request, 65536), 65536))
            {
                string id = ProjectWire.Text(document.RootElement, "requestId");
                ProjectWire.Need(id.Length == 32 && id.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f'), "A fresh native observation identity is required.");
                string reply = result + "." + id + ".json"; ProjectWire.Need(!File.Exists(reply), "Preserve the previous native waveform reply.");
                object data = null, error = null; string outcome = "Succeeded";
                try { var window = FindToolWindow(typeof(WaveformWindow), 0, false) as WaveformWindow; ProjectWire.Need(window != null, "Open the actual native waveform window first."); data = await window.Control.ProbeAsync(document.RootElement); }
                catch (Exception failure) { outcome = "Unavailable"; error = new { code = failure.GetType().Name, message = failure.Message, developmentDetail = failure.ToString() }; }
                byte[] bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.services.m28.wave-probe-reply.v1", requestId = id, outcome, data, error });
                ProjectWire.Need(bytes.Length <= 262144, "The bounded native waveform observation exceeds 256 KiB.");
                string temporary = reply + ".tmp";
                try { using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) await stream.WriteAsync(bytes, 0, bytes.Length); File.Move(temporary, reply); }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
    }
    [Guid("fa392c51-a3b2-401a-9d9f-fda108e62722")]
    public sealed class ProjectWindow : ToolWindowPane
    {
        public ProjectWindow() : base(null)
        { Caption = "C# HDL Project"; Content = new ProjectControl(() => ((AsyncPackage)Package).JoinableTaskFactory, () => (IServiceProvider)Package); }
        internal ProjectControl Control { get { return Content as ProjectControl; } }
        protected override void Dispose(bool disposing)
        { ThreadHelper.ThrowIfNotOnUIThread(); if (disposing && Control != null) Control.Dispose(); base.Dispose(disposing); }
    }
}
