using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Chdl.VisualStudio
{
    // Native debug admission and each hardware action observe the actual IDE
    // configuration and relevant saved buffers. The backend independently checks
    // compiled source and producer identities before every native operation.
    internal sealed class HardwareSourceGuard : IDisposable
    {
        private readonly IServiceProvider services;
        private readonly LocalRegistration registration;
        private readonly EnvDTE.Project project;
        private readonly string configuration;
        private readonly Dictionary<string, string> hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private DispatcherTimer monitor;
        private bool retired;
        private HardwareProtocol owner;
        internal string StopFailure { get; private set; }
        internal HardwareSourceGuard(IServiceProvider services, string registrationPath, string workspace)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); this.services = services;
            registration = new LocalRegistration(registrationPath);
            ProjectWire.Need(string.Equals(registration.Workspace.TrimEnd(Path.DirectorySeparatorChar), workspace.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase), "The current project and native adapter must share the registered workspace.");
            var dte = services.GetService(typeof(SDTE)) as EnvDTE.DTE;
            if (dte == null) throw new InvalidOperationException("The native project service is unavailable.");
            ProjectWire.Need(dte.Solution.IsOpen, "Open the current hardware solution first.");
            project = Find(dte.Solution.Projects.Cast<EnvDTE.Project>(), ProjectFiles.InWorkspace(registration.Workspace, registration.Project));
            ProjectWire.Need(project != null, "The registered hardware Carrier project is not loaded.");
            configuration = ProjectWire.Utf8.GetString(ProjectFiles.Read(Path.Combine(registration.Current, "configuration.txt"), 256)).TrimStart('\uFEFF').Trim();
            string sources = ProjectWire.Utf8.GetString(ProjectFiles.Read(Path.Combine(registration.Current, "sources.txt"), 65536));
            var selected = sources.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Concat(new[] {
                registration.Project, registration.Oracle, registration.Freeze, "specs/services/m26/live-oracle-v1.json", "specs/services/m26/host-profile-v1.json" });
            foreach (string raw in selected)
            {
                string name = raw.TrimStart('\uFEFF'); string path = Path.IsPathRooted(name) ? ProjectFiles.Physical(name) : ProjectFiles.InWorkspace(registration.Workspace, name);
                ProjectWire.Need(path.StartsWith(registration.Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "The selected hardware source escapes its workspace."); hashes[path] = ProjectFiles.Hash(path);
            }
            hashes[Path.Combine(registration.Current, "configuration.txt")] = ProjectFiles.Hash(Path.Combine(registration.Current, "configuration.txt"));
            ProjectWire.Need(hashes.Count <= 64 && Current(), "Save the current hardware sources and select their compiled configuration before debugging.");
        }
        private static EnvDTE.Project Find(IEnumerable<EnvDTE.Project> projects, string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var candidate in projects)
            {
                if (!string.IsNullOrEmpty(candidate.FullName) && string.Equals(Path.GetFullPath(candidate.FullName), path, StringComparison.OrdinalIgnoreCase)) return candidate;
                if (string.Equals(candidate.Kind, "{66A26720-8FB5-11D2-AA7E-00C04F688DDE}", StringComparison.OrdinalIgnoreCase))
                {
                    var nested = new List<EnvDTE.Project>(); foreach (EnvDTE.ProjectItem item in candidate.ProjectItems) if (item.SubProject != null) nested.Add(item.SubProject);
                    var result = Find(nested, path); if (result != null) return result;
                }
            }
            return null;
        }
        internal bool Current()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var dte = services.GetService(typeof(SDTE)) as EnvDTE.DTE;
                if (dte == null) return false;
                return !retired && dte.Solution.IsOpen && string.Equals(project.ConfigurationManager.ActiveConfiguration.ConfigurationName, configuration, StringComparison.OrdinalIgnoreCase) &&
                    !CurrentSource.AnyDirty(services, registration, hashes.Keys) && hashes.All(pair => ProjectFiles.Hash(pair.Key) == pair.Value);
            }
            catch { return false; }
        }
        internal async Task AttachAsync(HardwareProtocol value)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (value.HasEnded) return;
            owner = value;
            monitor = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            monitor.Tick += OnMonitorTick;
            monitor.Start();
        }
        // DispatcherTimer requires a void callback; this named handler contains
        // the complete exception sink and reports an unconfirmed owned stop.
#pragma warning disable VSTHRD100
        private async void OnMonitorTick(object sender, EventArgs args)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (owner.HasEnded) { monitor.Stop(); return; }
                if (Current()) return;
                retired = true; monitor.Stop();
                try { await owner.RequestAsync("cancel", new Newtonsoft.Json.Linq.JObject()); }
                catch (InvalidOperationException) when (owner.HasEnded) { /* This exact context already retired. */ }
            }
            catch (Exception error) { StopFailure = error.Message; }
        }
#pragma warning restore VSTHRD100
        public void Dispose() { ThreadHelper.ThrowIfNotOnUIThread(); monitor?.Stop(); retired = true; }
    }
}
