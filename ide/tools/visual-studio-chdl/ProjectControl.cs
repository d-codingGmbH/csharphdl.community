using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Shell.TableControl;
using Microsoft.VisualStudio.Shell.TableManager;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;

namespace Chdl.VisualStudio
{
    internal sealed class ProjectControl : UserControl, IDisposable, IVsRunningDocTableEvents, IVsUpdateSolutionEvents, IVsSolutionEvents
    {
        private readonly Func<JoinableTaskFactory> factory;
        private readonly Func<IServiceProvider> provider;
        private readonly string owner = "m27-" + Guid.NewGuid().ToString("N");
        private readonly TextBlock status = new TextBlock { Text = "Open the registered hardware project explicitly.", Margin = new Thickness(6, 2, 6, 3), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11 };
        private readonly TreeView tree = new TreeView { Margin = new Thickness(2) };
        private SourceWatcher watcher;
        private readonly Dictionary<string, TreeViewItem> rows = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private LocalRegistration registration;
        private ProjectConnection connection, lastConnection;
        private Task retirement = Task.CompletedTask;
        private ProjectView model;
        private long generation;
        private int epoch;
        private bool disposed, started, busy;
        private uint documentCookie, buildCookie, solutionCookie;
        private string sourceStatus = "Unavailable", lastFailure, developmentFailure;
        private object lastSelection;
        internal ProjectControl(Func<JoinableTaskFactory> factory, Func<IServiceProvider> provider)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            this.factory = factory; this.provider = provider;
            status.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = status });
            WorkspaceStyles.Apply(this); WorkspaceStyles.Apply(tree);
            tree.SetResourceReference(StyleProperty, VsResourceKeys.ThemedDialogTreeViewStyleKey);
            var layout = new DockPanel(); var commands = WorkspaceStyles.Toolbar();
            Add(commands, "Refresh model", KnownMonikers.Refresh, RefreshAsync);
            Add(commands, "Go to declaration", KnownMonikers.GoToSourceCode, NavigateSelectedAsync);
            Add(commands, "Open waveform", KnownMonikers.OpenFile, OpenWaveformAsync);
            commands.Items.Add(new Separator());
            Add(commands, "Show compiler diagnostics", KnownMonikers.StatusError, async () => { await ShowCompilerDiagnosticsAsync(); });
            var more = WorkspaceStyles.Icon("Project build actions", KnownMonikers.Ellipsis); var menu = new ContextMenu();
            menu.SetResourceReference(StyleProperty, VsResourceKeys.ContextMenuStyleKey);
            foreach (var pair in new[] { new[] { "Build solution", "Build.BuildSolution" }, new[] { "Rebuild solution", "Build.RebuildSolution" }, new[] { "Clean solution", "Build.CleanSolution" } })
            { string command = pair[1]; var item = new MenuItem { Header = pair[0] }; item.Click += (sender, args) => Run(() => CommandAsync(command)); menu.Items.Add(item); }
            more.Click += (sender, args) => { menu.PlacementTarget = more; menu.IsOpen = true; }; commands.Items.Add(more);
            DockPanel.SetDock(commands, Dock.Top); layout.Children.Add(commands); DockPanel.SetDock(status, Dock.Bottom); layout.Children.Add(status); layout.Children.Add(tree); Content = layout;
            tree.MouseDoubleClick += (s, e) => Run(NavigateSelectedAsync);
            tree.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; Run(NavigateSelectedAsync); } };
            Loaded += (s, e) => { ThreadHelper.ThrowIfNotOnUIThread(); if (!started) { started = true; Attach(); Run(RefreshAsync); } };
        }
        private IServiceProvider Services { get { return provider(); } }
        private void Add(ToolBar panel, string label, ImageMoniker moniker, Func<Task> action)
        { var button = WorkspaceStyles.Icon(label, moniker); button.Click += (s, e) => Run(action); panel.Items.Add(button); }
        private void Run(Func<Task> action)
        {
            var work = factory().RunAsync(async () => { try { await action(); } catch (Exception error) { await factory().SwitchToMainThreadAsync(); if (!disposed) { lastFailure = error.GetType().Name; developmentFailure = error.ToString(); status.Text = "Project inspection is unavailable. Save sources, check compiler diagnostics, build explicitly if needed, then refresh."; } } });
        }
        private void Attach()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var documents = Services.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable;
            var builds = Services.GetService(typeof(SVsSolutionBuildManager)) as IVsSolutionBuildManager;
            var solution = Services.GetService(typeof(SVsSolution)) as IVsSolution;
            if (documents == null || builds == null || solution == null) throw new InvalidOperationException("Visual Studio project services are unavailable.");
            ErrorHandler.ThrowOnFailure(documents.AdviseRunningDocTableEvents(this, out documentCookie));
            ErrorHandler.ThrowOnFailure(builds.AdviseUpdateSolutionEvents(this, out buildCookie));
            ErrorHandler.ThrowOnFailure(solution.AdviseSolutionEvents(this, out solutionCookie));
        }
        private void RequireLoadedProject(bool requireConfiguration = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); ProjectWire.Need(registration != null, "A local project registration is required.");
            var solution = Services.GetService(typeof(SVsSolution)) as IVsSolution; string directory, file, options;
            if (solution == null) throw new InvalidOperationException("The solution service is unavailable."); ErrorHandler.ThrowOnFailure(solution.GetSolutionInfo(out directory, out file, out options));
            ProjectWire.Need(!string.IsNullOrEmpty(directory) && !string.IsNullOrEmpty(file), "Open the registered project in an ordinary solution first.");
            string solutionPath = Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(directory, file));
            ProjectWire.Need(solutionPath.StartsWith(registration.Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "The open solution is outside the registered workspace.");
            Guid filter = Guid.Empty; IEnumHierarchies projects; ErrorHandler.ThrowOnFailure(solution.GetProjectEnum((uint)__VSENUMPROJFLAGS.EPF_LOADEDINSOLUTION, ref filter, out projects));
            var one = new IVsHierarchy[1]; uint fetched; int count = 0; bool found = false;
            string expected = ProjectFiles.InWorkspace(registration.Workspace, registration.Project);
            while (projects.Next(1, one, out fetched) == VSConstants.S_OK && fetched == 1)
            {
                ProjectWire.Need(++count <= 256, "The solution project inventory exceeds this profile."); string unique;
                // Solution-folder unique names are opaque identifiers, not file
                // paths. Ask each real project for its root document moniker.
                var project = one[0] as IVsProject;
                if (project != null && ErrorHandler.Succeeded(project.GetMkDocument(VSConstants.VSITEMID_ROOT, out unique)) && !string.IsNullOrEmpty(unique))
                {
                    string candidate = Path.GetFullPath(Path.IsPathRooted(unique) ? unique : Path.Combine(directory, unique));
                    if (string.Equals(candidate, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        if (requireConfiguration)
                        {
                            string compiledConfiguration = ProjectWire.Utf8.GetString(ProjectFiles.Read(Path.Combine(registration.Current, "configuration.txt"), 256)).TrimStart('\uFEFF').Trim();
                            ProjectWire.Need(compiledConfiguration.Length > 0 && compiledConfiguration.Length <= 128 && !compiledConfiguration.Any(char.IsControl), "The evaluated Carrier configuration is unavailable. Rebuild the registered inputs.");
                            object automation; ErrorHandler.ThrowOnFailure(one[0].GetProperty(VSConstants.VSITEMID_ROOT, (int)__VSHPROPID.VSHPROPID_ExtObject, out automation));
                            var nativeProject = automation as EnvDTE.Project;
                            var configuration = nativeProject == null || nativeProject.ConfigurationManager == null ? null : nativeProject.ConfigurationManager.ActiveConfiguration;
                            ProjectWire.Need(configuration != null && string.Equals(configuration.ConfigurationName, compiledConfiguration, StringComparison.OrdinalIgnoreCase), "The active IDE project configuration differs from the registered compiled inputs. Select the matching configuration and build explicitly.");
                        }
                    }
                }
            }
            ProjectWire.Need(found, "The registered ordinary csproj is not loaded in this solution.");
        }
        private EnvDTE80.DTE2 Dte()
        { ThreadHelper.ThrowIfNotOnUIThread(); var dte = Services.GetService(typeof(SDTE)) as EnvDTE80.DTE2; if (dte == null) throw new InvalidOperationException("The ordinary IDE automation service is unavailable."); return dte; }
        private async Task CommandAsync(string command)
        { await factory().SwitchToMainThreadAsync(); RequireLoadedProject(); Dte().ExecuteCommand(command); }
        private async Task OpenWaveformAsync()
        { await factory().SwitchToMainThreadAsync(); RequireLoadedProject(); WorkspaceCommands.Post(Services, WorkspaceCommands.OpenWaveform); }
        private async Task<IErrorList> ShowCompilerDiagnosticsAsync()
        {
            await factory().SwitchToMainThreadAsync(); RequireLoadedProject(); Dte().ExecuteCommand("View.ErrorList");
            var list = Services.GetService(typeof(SVsErrorList)) as IErrorList;
            if (list == null) throw new InvalidOperationException("The native compiler error-list service is unavailable.");
            // VS's combined view can suppress a build diagnostic claimed by
            // live analysis. This explicit command shows the original build
            // provider, without publishing or copying any diagnostic.
            var column = list.TableControl.ColumnDefinitionManager.GetColumnDefinition(StandardTableColumnDefinitions.ErrorSource);
            ProjectWire.Need(column != null, "The native diagnostic source column is unavailable.");
            // The selected English host uses the platform's IntelliSense label.
            // Use the SDK's own filter so the Error List also updates its source
            // mode, rather than merely hiding rows with a custom predicate.
            list.TableControl.SetFilter(StandardTableColumnDefinitions.ErrorSource, new ColumnHashSetFilter(column, "IntelliSense"));
            await list.TableControl.ForceUpdateAsync(); await factory().SwitchToMainThreadAsync();
            ProjectWire.Need(list.AreBuildErrorSourceEntriesShown && !list.AreOtherErrorSourceEntriesShown, "The native compiler-diagnostic view is unavailable: build=" + list.AreBuildErrorSourceEntriesShown + ", live=" + list.AreOtherErrorSourceEntriesShown);
            return list;
        }
        private void ClearWatchers()
        { if (watcher != null) { watcher.Dispose(); watcher = null; } }
        private void Retire(string reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); if (disposed) return;
            epoch++; generation++; model = null; lastSelection = null; sourceStatus = "Stale"; status.Text = reason + " Previous native test results are stale."; rows.Clear(); tree.Items.Clear(); ClearWatchers();
            if (registration != null) TestScope.Publish(registration, true, true);
            var previous = connection ?? (lastConnection != null && !lastConnection.ExitObserved ? lastConnection : null); connection = null;
            if (previous != null)
            {
                lastConnection = previous;
                try { if (previous.IsAlive) previous.WriteState(generation, true); } catch { lastFailure = "WorkspaceState"; }
                retirement = previous.StopAsync();
            }
        }
        private bool Current(int expectedEpoch)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return !disposed && epoch == expectedEpoch && model != null && connection != null && connection.IsAlive && !CurrentSource.AnyDirty(Services, registration, hashes.Keys) &&
                hashes.All(pair => File.Exists(pair.Key) && ProjectFiles.Hash(pair.Key) == pair.Value);
        }
        private void WatchSources()
        {
            ClearWatchers();
            watcher = new SourceWatcher(factory(), hashes.Keys, () => { ThreadHelper.ThrowIfNotOnUIThread();
                if (disposed) return;
                bool changed;
                try { changed = hashes.Any(pair => !File.Exists(pair.Key) || ProjectFiles.Hash(pair.Key) != pair.Value); }
                catch { changed = true; }
                if (changed) Retire("Sources changed or cannot be verified. Save, build explicitly if needed, then refresh."); });
        }
        internal async Task RefreshAsync()
        {
            await factory().SwitchToMainThreadAsync(); ProjectWire.Need(!disposed && !busy, "A project inspection is already running."); busy = true;
            try
            {
                Retire("Inspecting current hardware sources..."); sourceStatus = "Pending";
                // This task only drains an owned pipe/process; it never depends on the IDE thread.
#pragma warning disable VSTHRD003
                await retirement.ConfigureAwait(false);
#pragma warning restore VSTHRD003
                await factory().SwitchToMainThreadAsync(); ProjectWire.Need(!disposed, "The project view is closed.");
                registration = new LocalRegistration(Environment.GetEnvironmentVariable("CHDL_M27_REGISTRATION")); RequireLoadedProject(true);
                ProjectWire.Need(!CurrentSource.AnyDirty(Services, registration, null), "Save the current hardware sources before inspection.");
                int expectedEpoch = epoch; var candidate = new ProjectConnection(registration, owner, generation); connection = candidate;
                candidate.Failed += () => Run(async () => { await factory().SwitchToMainThreadAsync(); if (!disposed && connection == candidate) Retire("The project service stopped. Refresh after checking the local service."); });
                ProjectView first = await candidate.DiscoverAsync(null, 120000); await factory().SwitchToMainThreadAsync();
                ProjectWire.Need(!disposed && epoch == expectedEpoch && connection == candidate, "The source generation changed during discovery.");
                hashes.Clear(); foreach (string logical in first.SourceFiles) { string path = ProjectFiles.InWorkspace(registration.Workspace, logical); hashes.Add(path, ProjectFiles.Hash(path)); }
                ProjectWire.Need(!CurrentSource.AnyDirty(Services, registration, hashes.Keys), "A current hardware buffer is dirty."); WatchSources();
                ProjectView confirmed = await candidate.DiscoverAsync(first.ContextId); await factory().SwitchToMainThreadAsync();
                ProjectWire.Need(!disposed && epoch == expectedEpoch && connection == candidate && candidate.IsAlive &&
                    !CurrentSource.AnyDirty(Services, registration, hashes.Keys) && hashes.All(pair => ProjectFiles.Hash(pair.Key) == pair.Value) && first.Data.GetRawText() == confirmed.Data.GetRawText(), "The source snapshot changed while it was being published.");
                model = confirmed; sourceStatus = "Current"; lastFailure = null; developmentFailure = null;
                TestScope.Publish(registration, false, false);
                foreach (var instance in model.Instances.OrderBy(v => v.Path, StringComparer.Ordinal))
                {
                    var row = new TreeViewItem { Header = instance.Path.Substring(instance.Path.LastIndexOf('/') + 1) + " · " + instance.Type.Replace("global::", ""), Tag = instance, IsExpanded = true, ToolTip = instance.Path + "\n" + instance.Type + "\n" + instance.Source.Path };
                    row.SetResourceReference(StyleProperty, VsResourceKeys.ThemedDialogTreeViewItemStyleKey); rows.Add(instance.Path, row);
                    if (instance.Parent == null) tree.Items.Add(row); else rows[instance.Parent].Items.Add(row);
                }
                status.Text = "Current · " + model.Instances.Length + " instances. Select a model and press Enter or Go to declaration; Waveform returns to the captured view.";
            }
            catch { await factory().SwitchToMainThreadAsync(); if (!disposed) Retire("Current hardware sources are unavailable. Check diagnostics and refresh after a successful build."); throw; }
            finally { await factory().SwitchToMainThreadAsync(); busy = false; }
        }
        private async Task NavigateSelectedAsync()
        {
            await factory().SwitchToMainThreadAsync(); var selected = tree.SelectedItem as TreeViewItem; var instance = selected == null ? null : selected.Tag as ProjectInstance;
            ProjectWire.Need(instance != null, "Select a current hardware instance first."); int expectedEpoch = epoch;
            try
            {
                ProjectWire.Need(Current(expectedEpoch), "The selected hardware instance is stale."); var current = connection; string context = model.ContextId;
                await current.DiscoverAsync(context); await factory().SwitchToMainThreadAsync(); ProjectWire.Need(Current(expectedEpoch) && connection == current && model.ContextId == context, "The hardware context changed during source resolution.");
                using (var source = new CurrentSource(Services)) lastSelection = source.Select(registration, instance, () => Current(expectedEpoch) && model.ContextId == context);
            }
            catch { await factory().SwitchToMainThreadAsync(); if (!disposed) Retire("The current source selection is unavailable. Save, build and refresh."); throw; }
        }
        private void ObserveDocument(uint cookie, bool saved)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); if (disposed || registration == null) return;
            try { bool dirty; string path = CurrentSource.Document(Services, cookie, out dirty);
                if (CurrentSource.AnyDirty(Services, registration, null) || !string.IsNullOrEmpty(path) && hashes.ContainsKey(Path.GetFullPath(path)) && saved && ProjectFiles.Hash(path) != hashes[Path.GetFullPath(path)])
                    Retire("The current source buffer changed. Save, build explicitly if needed, then refresh."); }
            catch { Retire("The source buffer can no longer be verified. Refresh the project."); }
        }
        private object Snapshot()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var nativeRows = rows.Values.Select(row => { var instance = (ProjectInstance)row.Tag; return new { label = (string)row.Header, instanceId = instance.Id, instancePath = instance.Path, selected = row.IsSelected,
                source = new { path = instance.Source.Path, hash = instance.Source.Hash, sourceUtf16Length = instance.Source.Utf16Length, start = instance.Source.Start, length = instance.Source.Length } }; }).OrderBy(row => row.instancePath, StringComparer.Ordinal).ToArray();
            return new { schema = "chdl.services.m27.ui-observation.v1", sourceStatus, contextId = model == null ? null : model.ContextId, generation, busy, rows = nativeRows,
                lastSelection, errorCode = lastFailure, developmentFailure, serviceProcessId = connection == null ? 0 : connection.ProcessId,
                lastServiceExitObserved = lastConnection != null && lastConnection.ExitObserved, lastServiceExitCode = lastConnection == null ? null : lastConnection.ObservedExitCode };
        }
        private async Task<object> DiagnosticsAsync(string selectedDescription)
        {
            var errorList = await ShowCompilerDiagnosticsAsync(); await factory().SwitchToMainThreadAsync();
            var table = errorList.TableControl;
            var items = table.Entries.Take(257).ToArray();
            ProjectWire.Need(items.Length <= 256, "The compiler error-list inventory exceeds this profile."); var found = new List<object>(); ITableEntryHandle selected = null; string expectedFile = null; int matches = 0;
            foreach (var item in items)
            {
                object fileValue, textValue, codeValue, lineValue = null, columnValue = null, originValue;
                if (!item.TryGetValue(StandardTableKeyNames.DocumentName, out fileValue) || !(fileValue is string)) continue;
                string file = (string)fileValue; if (string.IsNullOrEmpty(file) || !Path.IsPathRooted(file)) continue;
                file = Path.GetFullPath(file);
                if (!file.StartsWith(registration.Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                ProjectWire.Need(item.TryGetValue(StandardTableKeyNames.Text, out textValue) && textValue is string &&
                    item.TryGetValue(StandardTableKeyNames.Line, out lineValue) && lineValue is int &&
                    item.TryGetValue(StandardTableKeyNames.Column, out columnValue) && columnValue is int, "The native diagnostic location is incomplete.");
                item.TryGetValue(StandardTableKeyNames.ErrorCode, out codeValue); item.TryGetValue(StandardTableKeyNames.ErrorSource, out originValue);
                string description = (string)textValue;
                found.Add(new { path = file.Substring(registration.Workspace.Length + 1).Replace(Path.DirectorySeparatorChar, '/'), line = (int)lineValue + 1, column = (int)columnValue + 1,
                    description, code = codeValue as string, origin = originValue == null ? null : originValue.ToString(), visible = item.IsVisible });
                if (description == selectedDescription) { selected = item; expectedFile = file; matches++; }
            }
            object navigation = null;
            if (!string.IsNullOrEmpty(selectedDescription))
            {
                ProjectWire.Need(matches == 1 && selected != null, "A unique current compiler diagnostic is required.");
                selected.IsSelected = true; selected.EnsureVisible(); selected.NavigateTo(false);
                // Error-list navigation posts editor activation. Observe only
                // after yielding, and require the exact native target document.
                await Task.Delay(200); await factory().SwitchToMainThreadAsync();
                navigation = await CurrentSource.ObserveActiveAsync(Services, registration, expectedFile, factory());
            }
            return new { source = "ordinary-csharp-error-list-table", mode = "BuildOnly", diagnostics = found, navigation, projectView = Snapshot() };
        }
        internal async Task<object> ProbeAsync(JsonElement request)
        {
            await factory().SwitchToMainThreadAsync(); ProjectWire.Closed(request, "schema", "requestId", "operation", "selector");
            ProjectWire.Need(ProjectWire.Text(request, "schema") == "chdl.services.m27.probe-request.v1", "Unsupported native probe version.");
            string operation = ProjectWire.Text(request, "operation"), selector = request.GetProperty("selector").GetString();
            if (operation == "refresh") await RefreshAsync();
            else if (operation == "navigate") { ProjectWire.Need(selector != null && rows.ContainsKey(selector), "Select a current native tree item."); rows[selector].IsSelected = true; await NavigateSelectedAsync(); }
            else if (operation == "diagnostics") return await DiagnosticsAsync(selector);
            else ProjectWire.Need(operation == "snapshot", "Unsupported native project probe operation.");
            await factory().SwitchToMainThreadAsync(); return Snapshot();
        }
        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread(); if (disposed) return; Retire("Project view closed."); disposed = true;
            var documents = Services.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable; if (documents != null && documentCookie != 0) documents.UnadviseRunningDocTableEvents(documentCookie);
            var builds = Services.GetService(typeof(SVsSolutionBuildManager)) as IVsSolutionBuildManager; if (builds != null && buildCookie != 0) builds.UnadviseUpdateSolutionEvents(buildCookie);
            var solution = Services.GetService(typeof(SVsSolution)) as IVsSolution; if (solution != null && solutionCookie != 0) solution.UnadviseSolutionEvents(solutionCookie);
            // Owned process drainage has no UI continuation; join it before package disposal.
#pragma warning disable VSTHRD003
            factory().Run(async () => await retirement.ConfigureAwait(false));
#pragma warning restore VSTHRD003
        }
        public int OnAfterFirstDocumentLock(uint c, uint l, uint r, uint w) { return VSConstants.S_OK; }
        public int OnBeforeLastDocumentUnlock(uint c, uint l, uint r, uint w) { ThreadHelper.ThrowIfNotOnUIThread(); ObserveDocument(c, false); return VSConstants.S_OK; }
        public int OnAfterSave(uint c) { ThreadHelper.ThrowIfNotOnUIThread(); ObserveDocument(c, true); return VSConstants.S_OK; }
        public int OnAfterAttributeChange(uint c, uint a) { ThreadHelper.ThrowIfNotOnUIThread(); ObserveDocument(c, false); return VSConstants.S_OK; }
        public int OnBeforeDocumentWindowShow(uint c, int first, IVsWindowFrame f) { return VSConstants.S_OK; }
        public int OnAfterDocumentWindowHide(uint c, IVsWindowFrame f) { return VSConstants.S_OK; }
        public int UpdateSolution_Begin(ref int cancel) { ThreadHelper.ThrowIfNotOnUIThread(); Retire("Build in progress. Refresh after it completes."); return VSConstants.S_OK; }
        public int UpdateSolution_Done(int succeeded, int modified, int canceled)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!disposed)
            {
                sourceStatus = "Stale";
                bool successful = succeeded != 0 && canceled == 0;
                // Test Explorer may build before discovery or Run Selected.
                // Reopen its guard only after an actual successful build with
                // clean native buffers. The service independently verifies the
                // new compiler inputs; hierarchy authority still needs refresh.
                bool testsCurrent = false;
                if (registration != null && successful)
                {
                    try { RequireLoadedProject(true); testsCurrent = !CurrentSource.AnyDirty(Services, registration, null); }
                    catch (Exception error) { lastFailure = "Configuration"; developmentFailure = error.ToString(); }
                    if (testsCurrent) TestScope.Publish(registration, false, false);
                }
                status.Text = successful ? (testsCurrent ? "Build completed. Refresh the hardware hierarchy. Native tests revalidate the compiled sources." : "Build completed, but the registered inputs or active configuration are unavailable. Previous native test results are stale.") : "Build did not succeed. Correct the compiler diagnostics before refreshing. Previous native test results are stale.";
            }
            return VSConstants.S_OK;
        }
        public int UpdateSolution_StartUpdate(ref int cancel) { return VSConstants.S_OK; }
        public int UpdateSolution_Cancel() { ThreadHelper.ThrowIfNotOnUIThread(); Retire("Build canceled. Refresh after a successful build."); return VSConstants.S_OK; }
        public int OnActiveProjectCfgChange(IVsHierarchy h) { ThreadHelper.ThrowIfNotOnUIThread(); Retire("Project configuration changed. Build and refresh."); return VSConstants.S_OK; }
        public int OnAfterOpenProject(IVsHierarchy h, int added) { return VSConstants.S_OK; }
        public int OnQueryCloseProject(IVsHierarchy h, int removing, ref int cancel) { return VSConstants.S_OK; }
        public int OnBeforeCloseProject(IVsHierarchy h, int removing) { ThreadHelper.ThrowIfNotOnUIThread(); Retire("Project closed."); return VSConstants.S_OK; }
        public int OnAfterLoadProject(IVsHierarchy stub, IVsHierarchy real) { return VSConstants.S_OK; }
        public int OnQueryUnloadProject(IVsHierarchy h, ref int cancel) { return VSConstants.S_OK; }
        public int OnBeforeUnloadProject(IVsHierarchy h, IVsHierarchy stub) { ThreadHelper.ThrowIfNotOnUIThread(); Retire("Project unloaded."); return VSConstants.S_OK; }
        public int OnAfterOpenSolution(object reserved, int created) { return VSConstants.S_OK; }
        public int OnQueryCloseSolution(object reserved, ref int cancel) { return VSConstants.S_OK; }
        public int OnBeforeCloseSolution(object reserved) { ThreadHelper.ThrowIfNotOnUIThread(); Retire("Solution closed."); return VSConstants.S_OK; }
        public int OnAfterCloseSolution(object reserved) { return VSConstants.S_OK; }
    }
}
