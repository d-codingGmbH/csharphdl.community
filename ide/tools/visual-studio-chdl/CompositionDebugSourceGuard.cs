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
    // Owned by the native debug context, independent of whether the composition window is visible.
    internal sealed class CompositionDebugSourceGuard : IDisposable
    {
        private readonly IServiceProvider services;
        private readonly Dictionary<string, string> inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly EnvDTE.Project project;
        private readonly string configuration;
        private HardwareProtocol owner;
        private DispatcherTimer monitor;
        private EnvDTE.TextEditorEvents editorEvents;
        private EnvDTE.DocumentEvents documentEvents;
        private bool retired, stopping;
        internal string StopFailure { get; private set; }
        internal bool Retired { get { return retired; } }
        internal CompositionDebugSourceGuard(IServiceProvider services, string workspace, string projectRegistration, string adapterRegistration, string outerRegistration)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); this.services = services;
            using (var document = ProjectWire.Parse(ProjectFiles.Read(projectRegistration, 65536), 65536))
            {
                var value = document.RootElement;
                string projectPath = ProjectFiles.InWorkspace(workspace, ProjectWire.Text(value, "projectPath", 1024));
                var dte = Dte(); project = Find(dte.Solution.Projects.Cast<EnvDTE.Project>(), projectPath);
                ProjectWire.Need(project != null && project.Saved, "Load the exact saved composition project before debugging.");
                configuration = project.ConfigurationManager.ActiveConfiguration.ConfigurationName;
                var files = value.GetProperty("sourceFiles");
                ProjectWire.Need(files.ValueKind == System.Text.Json.JsonValueKind.Array && files.GetArrayLength() > 0 && files.GetArrayLength() <= 16, "Finite composition source roster required.");
                foreach (var file in files.EnumerateArray()) Add(ProjectFiles.InWorkspace(workspace, file.GetString()));
                Add(projectPath); Add(projectRegistration); Add(adapterRegistration); Add(outerRegistration);
            }
            ProjectWire.Need(Current(), "Save the exact composition source/project buffers before native launch.");
        }
        private void Add(string file) { ProjectWire.Need(!inputs.ContainsKey(file), "Distinct composition source/configuration paths required."); inputs.Add(file, ProjectFiles.Hash(file)); }
        private EnvDTE.DTE Dte()
        { ThreadHelper.ThrowIfNotOnUIThread(); var dte = services.GetService(typeof(SDTE)) as EnvDTE.DTE; ProjectWire.Need(dte != null, "The current IDE is unavailable."); return dte; }
        private static EnvDTE.Project Find(IEnumerable<EnvDTE.Project> projects, string file)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var item in projects)
            {
                if (!string.IsNullOrEmpty(item.FullName) && string.Equals(Path.GetFullPath(item.FullName), file, StringComparison.OrdinalIgnoreCase)) return item;
                if (item.Kind == "{66A26720-8FB5-11D2-AA7E-00C04F688DDE}")
                {
                    var nested = new List<EnvDTE.Project>(); foreach (EnvDTE.ProjectItem child in item.ProjectItems) if (child.SubProject != null) nested.Add(child.SubProject);
                    var found = Find(nested, file); if (found != null) return found;
                }
            }
            return null;
        }
        internal bool Owns(HardwareProtocol context) { return context != null && ReferenceEquals(owner, context); }
        internal bool Current()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (retired || !Dte().Solution.IsOpen || !project.Saved || project.ConfigurationManager.ActiveConfiguration.ConfigurationName != configuration) return false;
                int count = 0;
                foreach (EnvDTE.Document document in Dte().Documents)
                { if (++count > 2048) return false; if (!document.Saved && inputs.ContainsKey(document.FullName)) return false; }
                return inputs.All(pair => ProjectFiles.Hash(pair.Key) == pair.Value);
            }
            catch { return false; }
        }
        internal async Task AttachAsync(HardwareProtocol context)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (context.HasEnded || retired) return; owner = context;
            var events = Dte().Events; editorEvents = events.TextEditorEvents; documentEvents = events.DocumentEvents;
            editorEvents.LineChanged += Changed; documentEvents.DocumentSaved += Saved;
            monitor = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) }; monitor.Tick += Tick; monitor.Start();
        }
        private void Changed(EnvDTE.TextPoint first, EnvDTE.TextPoint last, int hint) { Check(); }
        private void Saved(EnvDTE.Document document) { Check(); }
        private void Tick(object sender, EventArgs args) { Check(); }
        private void Check()
        {
            ThreadHelper.ThrowIfNotOnUIThread(); if (stopping || retired || owner == null) return;
            if (owner.HasEnded) { Dispose(); return; }
            if (Current()) return;
            retired = true; stopping = true; monitor?.Stop();
            var task = ThreadHelper.JoinableTaskFactory.RunAsync(async () => {
                try
                {
                    if (!owner.HasEnded)
                    {
                        Task cancel = owner.RequestAsync("cancel", new Newtonsoft.Json.Linq.JObject());
                        if (await Task.WhenAny(cancel, Task.Delay(1500)) != cancel)
                        {
                            _ = cancel.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                            throw new TimeoutException("The owned composition cancellation did not confirm within its deadline.");
                        }
                        await cancel;
                    }
                }
                catch (InvalidOperationException) when (owner.HasEnded) { }
                catch (Exception error) { StopFailure = error.Message; }
                finally
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (!owner.HasEnded && ReferenceEquals(HardwareProtocol.Active, owner))
                    {
                        try { Dte().Debugger.Stop(false); }
                        catch (Exception error) { StopFailure = "StopUnconfirmed: " + error.Message; }
                    }
                }
            });
        }
        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread(); retired = true; monitor?.Stop();
            if (editorEvents != null) { editorEvents.LineChanged -= Changed; editorEvents = null; }
            if (documentEvents != null) { documentEvents.DocumentSaved -= Saved; documentEvents = null; }
        }
    }
}
