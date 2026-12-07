using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Chdl.VisualStudio
{
    [Guid("024df5e3-ce57-4e45-a892-086ec344d307")]
    public sealed class WaveformWindow : ToolWindowPane
    {
        public WaveformWindow() : base(null) { Caption = "C# HDL Waveforms"; Content = new WaveformControl(() => ((AsyncPackage)Package).JoinableTaskFactory, () => (IServiceProvider)Package); }
        internal WaveformControl Control { get { return (WaveformControl)Content; } }
        protected override void Dispose(bool disposing) { ThreadHelper.ThrowIfNotOnUIThread(); if (disposing) Control.Dispose(); base.Dispose(disposing); }
    }
    internal sealed class WaveformControl : UserControl, IDisposable
    {
        private readonly Func<JoinableTaskFactory> factory;
        private readonly Func<IServiceProvider> services;
        private readonly TextBlock status = new TextBlock { Text = "Connect the current hardware project to inspect captured waveforms.", Margin = new Thickness(6, 1, 6, 2), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 11 };
        private readonly TabControl tabs = new TabControl();
        private readonly List<SavedWaveform> recordings = new List<SavedWaveform>();
        private readonly Dictionary<string, WebView2> browsers = new Dictionary<string, WebView2>();
        private readonly Dictionary<string, TabItem> panels = new Dictionary<string, TabItem>();
        private readonly Dictionary<WebView2, string> browserPanels = new Dictionary<WebView2, string>();
        private readonly Dictionary<WebView2, string> documentUris = new Dictionary<WebView2, string>();
        private readonly Queue<Tuple<WebView2, TabItem>> warm = new Queue<Tuple<WebView2, TabItem>>();
        private readonly Dictionary<string, string> hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly DispatcherTimer monitor = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        private WaveRegistration registration;
        private WaveEngine engine;
        private CoreWebView2Environment environment;
        private SourceWatcher watcher;
        private CurrentSource source;
        private EnvDTE.Project project;
        private string compiledConfiguration;
        private JsonElement model;
        private bool disposed, stale, busy;
        private long generation = 1;
        private Task retirement = Task.CompletedTask;
        private sealed class SavedWaveform
        {
            internal readonly string Id, Label;
            internal readonly bool Mixed;
            internal SavedWaveform(string id, string label, bool mixed)
            { Id = id; Label = label; Mixed = mixed; }
        }
        private sealed class WaveformBrowser : WebView2
        {
            protected override void OnPreviewKeyDown(KeyEventArgs e)
            {
                // WebView2's base handler creates a bubbling WPF KeyDown, which
                // VS can consume as document-tab navigation before the DOM sees it.
                // Leave plain boundary keys unhandled for the browser itself;
                // headers and modified keys retain their normal native routing.
                if (Keyboard.Modifiers == ModifierKeys.None &&
                    (e.Key == Key.Home || e.Key == Key.End)) return;
                base.OnPreviewKeyDown(e);
            }
        }
        internal WaveformControl(Func<JoinableTaskFactory> factory, Func<IServiceProvider> services)
        {
            this.factory = factory; this.services = services;
            status.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = status });
            WorkspaceStyles.Apply(this); WorkspaceStyles.Tabs(tabs);
            var layout = new DockPanel(); var bar = WorkspaceStyles.Toolbar();
            Button(bar, "Connect or refresh project", KnownMonikers.Refresh, ConnectAsync);
            Button(bar, "Run tests and inspect result", KnownMonikers.Run, RunTestsAsync);
            Button(bar, "Open latest capture", KnownMonikers.OpenFile, () => OpenAsync("native"));
            Button(bar, "Inspect failing assertion", KnownMonikers.StatusError, FailureAsync);
            bar.Items.Add(new Separator());
            var recordingsButton = WorkspaceStyles.Icon("Open saved recording", KnownMonikers.History);
            recordingsButton.Click += (s, e) => {
                var choices = new ContextMenu(); choices.SetResourceReference(StyleProperty, VsResourceKeys.ContextMenuStyleKey);
                foreach (var choice in recordings)
                {
                    var item = new MenuItem { Header = choice.Label, ToolTip = choice.Mixed ? "Mixed trace · current project" : "Historical recording" };
                    item.Click += (sender, args) => Run(() => OpenSavedAsync(choice));
                    choices.Items.Add(item);
                }
                if (choices.Items.Count == 0) choices.Items.Add(new MenuItem { Header = "Connect a project to find saved recordings", IsEnabled = false });
                choices.PlacementTarget = recordingsButton; choices.IsOpen = true;
            }; bar.Items.Add(recordingsButton);
            Button(bar, "Show hardware model", KnownMonikers.Class, () => { WorkspaceCommands.Post(services(), WorkspaceCommands.OpenProject); return Task.CompletedTask; });
            var more = WorkspaceStyles.Icon("More waveform actions", KnownMonikers.Ellipsis); var menu = new ContextMenu(); menu.SetResourceReference(StyleProperty, VsResourceKeys.ContextMenuStyleKey);
            var close = new MenuItem { Header = "Close active waveform" }; close.Click += (s, e) => Run(CloseActiveAsync); menu.Items.Add(close);
            var disconnect = new MenuItem { Header = "Disconnect project" }; disconnect.Click += (s, e) => Run(DisconnectAsync); menu.Items.Add(disconnect);
            more.ContextMenu = menu; more.Click += (s, e) => { close.IsEnabled = panels.Values.Contains(tabs.SelectedItem as TabItem); menu.PlacementTarget = more; menu.IsOpen = true; }; bar.Items.Add(more);
            DockPanel.SetDock(bar, Dock.Top); layout.Children.Add(bar); DockPanel.SetDock(status, Dock.Bottom); layout.Children.Add(status); layout.Children.Add(tabs); Content = layout;
            status.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.ToolWindowTextKey);
            VSColorTheme.ThemeChanged += ThemeChanged;
            monitor.Tick += (s, e) => { ThreadHelper.ThrowIfNotOnUIThread(); if (engine != null && !stale && !GuardCurrent()) Retire(); };
        }
        private void Button(ToolBar bar, string label, ImageMoniker moniker, Func<Task> action)
        {
            var button = WorkspaceStyles.Icon(label, moniker); button.Click += (s, e) => Run(action); bar.Items.Add(button);
        }
        private async Task RunTestsAsync()
        {
            var result = await EngineCommandAsync("run");
            if (result.TryGetProperty("job", out var job) && job.TryGetProperty("result", out var outcome) &&
                outcome.TryGetProperty("outcome", out var name) && name.GetString() == "AssertionFailed") await FailureAsync();
            else await OpenAsync("native");
        }
        private void Run(Func<Task> action)
        { var work = factory().RunAsync(async () => { if (busy || disposed) return; busy = true; try { await action(); } catch (Exception error) { status.Text = error.Message; } finally { busy = false; } }); Observe(work.Task); }
        private void ThemeChanged(ThemeChangedEventArgs args)
        { var work = factory().RunAsync(async () => { await factory().SwitchToMainThreadAsync(); if (disposed) return; foreach (var browser in browsers.Values.Concat(warm.Select(slot => slot.Item1))) SetBrowserBackground(browser); if (engine != null) await engine.RequestAsync("theme", WorkspaceStyles.Palette()); }); Observe(work.Task); }
        private static void SetBrowserBackground(WebView2 browser)
        { var color = WorkspaceStyles.Background; browser.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, color.R, color.G, color.B); }
        private static void Observe(Task task) { var observed = task.ContinueWith(t => { var error = t.Exception; }, System.Threading.CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); }
        private EnvDTE80.DTE2 Dte()
        {
            ThreadHelper.ThrowIfNotOnUIThread(); var dte = services().GetService(typeof(SDTE)) as EnvDTE80.DTE2;
            if (dte == null) throw new InvalidOperationException("The native project service is unavailable."); return dte;
        }
        private EnvDTE.Project FindProject(IEnumerable<EnvDTE.Project> projects, string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var item in projects)
            {
                if (!string.IsNullOrEmpty(item.FullName) && string.Equals(Path.GetFullPath(item.FullName), path, StringComparison.OrdinalIgnoreCase)) return item;
                if (string.Equals(item.Kind, "{66A26720-8FB5-11D2-AA7E-00C04F688DDE}", StringComparison.OrdinalIgnoreCase))
                {
                    var nested = new List<EnvDTE.Project>();
                    foreach (EnvDTE.ProjectItem child in item.ProjectItems) { if (child.SubProject != null) nested.Add(child.SubProject); }
                    var found = FindProject(nested, path); if (found != null) return found;
                }
            }
            return null;
        }
        private bool GuardCurrent()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try { return !disposed && registration != null && project != null && Dte().Solution.IsOpen &&
                string.Equals(project.ConfigurationManager.ActiveConfiguration.ConfigurationName, compiledConfiguration, StringComparison.OrdinalIgnoreCase) &&
                !CurrentSource.AnyDirty(services(), registration.Project, hashes.Keys) && hashes.All(p => ProjectFiles.Hash(p.Key) == p.Value); }
            catch { return false; }
        }
        private void Retire()
        {
            ThreadHelper.ThrowIfNotOnUIThread(); if (stale || engine == null) return; stale = true; generation++;
            status.Text = "Current waveforms are stale. Restore current sources and reconnect.";
            retirement = engine.RequestAsync("retire"); Observe(retirement);
        }
        private async Task ConnectAsync()
        {
            await factory().SwitchToMainThreadAsync();
            if (engine != null) await DisconnectAsync();
            registration = new WaveRegistration(); var local = registration.Project;
            recordings.Clear();
            foreach (var recording in registration.Recordings.EnumerateArray())
            {
                string id = ProjectWire.Text(recording, "recordingId", 192);
                recordings.Add(new SavedWaveform(id, id, false));
            }
            var dte = Dte(); ProjectWire.Need(dte.Solution.IsOpen && ProjectFiles.Physical(dte.Solution.FullName).StartsWith(local.Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Open the registered hardware solution first.");
            project = FindProject(dte.Solution.Projects.Cast<EnvDTE.Project>(), ProjectFiles.InWorkspace(local.Workspace, local.Project));
            ProjectWire.Need(project != null, "The registered hardware project is not loaded.");
            compiledConfiguration = ProjectWire.Utf8.GetString(ProjectFiles.Read(Path.Combine(local.Current, "configuration.txt"), 256)).TrimStart('\uFEFF').Trim();
            hashes.Clear();
            string sourceList = ProjectWire.Utf8.GetString(ProjectFiles.Read(Path.Combine(local.Current, "sources.txt"), 65536));
            foreach (string line in sourceList.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Concat(new[] { ProjectFiles.InWorkspace(local.Workspace, local.Project), ProjectFiles.InWorkspace(local.Workspace, local.Oracle), ProjectFiles.InWorkspace(local.Workspace, local.Freeze), Path.Combine(local.Current, "configuration.txt") }))
            { string selected = line.TrimStart('\uFEFF'); string path = Path.IsPathRooted(selected) ? ProjectFiles.Physical(selected) : ProjectFiles.InWorkspace(local.Workspace, selected); ProjectWire.Need(path.StartsWith(local.Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "The current source escapes its workspace."); hashes[path] = ProjectFiles.Hash(path); }
            ProjectWire.Need(hashes.Count <= 64 && GuardCurrent(), "Save the unchanged hardware sources and select the compiled project configuration before connecting.");
            stale = false; generation = 1; retirement = Task.CompletedTask; source = new CurrentSource(services());
            string browserProfile = Path.Combine(registration.Work, "browser-" + Guid.NewGuid().ToString("N"));
            environment = await CoreWebView2Environment.CreateAsync(null, browserProfile, null);
            status.Text = "Preparing the two bounded waveform windows...";
            for (int index = 0; index < 2; index++)
            {
                WebView2 browser = new WaveformBrowser(); var tab = new TabItem { Header = "Ready for a captured waveform", Content = browser };
                WorkspaceStyles.Tab(tab); tabs.Items.Add(tab); tabs.SelectedItem = tab; await InitializeBrowserAsync(browser); NavigateBootstrap(browser, "<!doctype html><title>C# HDL</title>"); tab.Visibility = Visibility.Collapsed; warm.Enqueue(Tuple.Create(browser, tab));
            }
            engine = new WaveEngine(registration, factory(), DeliverAsync);
            await engine.RequestAsync("theme", WorkspaceStyles.Palette());
            var prepared = await engine.RequestAsync("prepare"); await factory().SwitchToMainThreadAsync();
            model = prepared.GetProperty("model").Clone();
            if (registration.MixedRecordings.GetArrayLength() > 0)
            {
                var registered = await EngineCommandAsync("mixed-list");
                foreach (var item in registered.GetProperty("recordings").EnumerateArray())
                    recordings.Add(new SavedWaveform(ProjectWire.Text(item, "recordingId", 192), ProjectWire.Text(item, "label", 120), true));
            }
            watcher = new SourceWatcher(factory(), hashes.Keys, () => { if (!GuardCurrent()) Retire(); }); monitor.Start();
            ProjectWire.Need(GuardCurrent(), "Current source changed while connecting.");
            ProjectFiles.WriteJson(Path.Combine(engine.DirectoryPath, "native-browser.json"), new { runtimeVersion = environment.BrowserVersionString, renderer = "shared M25 service-window", sourceGuard = true, preparedControllers = warm.Count, browserProcessId = warm.Peek().Item1.CoreWebView2.BrowserProcessId });
            status.Text = "Connected · " + compiledConfiguration + " · " + model.GetProperty("hierarchy").GetArrayLength() + " model instances";
        }
        private async Task<JsonElement> EngineCommandAsync(string operation, object parameters = null)
        {
            await factory().SwitchToMainThreadAsync(); ProjectWire.Need(engine != null, "Connect the current project first.");
            if (!stale && !GuardCurrent()) Retire();
            // Retirement is external pipe I/O and never awaits an IDE callback.
#pragma warning disable VSTHRD003
            await retirement.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            var result = await engine.RequestAsync(operation, parameters); await factory().SwitchToMainThreadAsync();
            if (operation == "run") status.Text = "Simulation completed · inspect test results in the capture";
            return result;
        }
        private async Task OpenAsync(string kind)
        {
            if (kind == "native") await EngineCommandAsync("open", new { kind });
            else
            {
                var choice = recordings.FirstOrDefault(item => !item.Mixed);
                ProjectWire.Need(choice != null, "Choose a registered historical recording.");
                await OpenSavedAsync(choice);
            }
        }
        private async Task OpenSavedAsync(SavedWaveform choice)
        {
            if (choice.Mixed) await EngineCommandAsync("mixed-open", new { recordingId = choice.Id });
            else await EngineCommandAsync("open", new { kind = "recording", recordingId = choice.Id });
        }
        private async Task CloseActiveAsync()
        {
            var selected = panels.SingleOrDefault(pair => pair.Value == tabs.SelectedItem);
            ProjectWire.Need(!string.IsNullOrEmpty(selected.Key), "Select a waveform tab.");
            await EngineCommandAsync("close-panel", new { panelId = selected.Key });
        }
        private async Task FailureAsync()
        {
            var snapshot = await EngineCommandAsync("inspect");
            string id = snapshot.GetProperty("job").GetProperty("result").GetProperty("cases").EnumerateArray().Where(c => ProjectWire.Text(c, "status") == "Failed").Select(c => ProjectWire.Text(c, "id")).Single();
            await EngineCommandAsync("failure", new { caseId = id });
        }
        private async Task ReceiveAsync(JsonElement message)
        {
            await factory().SwitchToMainThreadAsync(); if (disposed) return;
            string kind = ProjectWire.Text(message, "kind");
            if (kind == "native")
            {
                string id = ProjectWire.Text(message, "id");
                try
                {
                    var value = message.GetProperty("payload");
                    ProjectWire.Need(ProjectWire.Text(message, "operation") == "navigate" && value.GetProperty("generation").GetInt64() == generation && !stale && GuardCurrent(), "The current source is dirty, stale or belongs to another window generation.");
                    var target = value.GetProperty("source");
                    var span = new { path = ProjectWire.Text(target, "path", 1024), hash = ProjectWire.Hash(target, "hash"), sourceUtf16Length = ProjectWire.Integer(target, "sourceUtf16Length"), start = ProjectWire.Integer(target, "start"), length = ProjectWire.Integer(target, "length") };
                    var instance = new ProjectInstance(JsonSerializer.SerializeToElement(new { instanceId = ProjectWire.Text(value, "instanceId"), path = ProjectWire.Text(value, "instancePath", 1024), parentPath = (string)null, type = "Hardware waveform selection", source = span }));
                    object selected = source.Select(registration.Project, instance, () => !stale && value.GetProperty("generation").GetInt64() == generation && GuardCurrent());
                    engine.Send(new { kind = "native-reply", id, outcome = "Succeeded", data = selected, error = (object)null });
                }
                catch { engine.Send(new { kind = "native-reply", id, outcome = "Stale", data = (object)null, error = new { code = "DirtySource", message = "The exact current source selection is unavailable or stale." } }); }
                return;
            }
            if (kind == "status") { status.Text = ProjectWire.Text(message, "message", 1024); return; }
            string panel = ProjectWire.Text(message, "panelId");
            if (kind == "html")
            {
                ProjectWire.Need(panels.Count < 2 && !panels.ContainsKey(panel), "At most two waveform windows are admitted.");
                WebView2 browser; TabItem tab;
                if (warm.Count > 0) { var slot = warm.Dequeue(); browser = slot.Item1; tab = slot.Item2; }
                else { browser = new WaveformBrowser(); tab = new TabItem { Content = browser }; WorkspaceStyles.Tab(tab); tabs.Items.Add(tab); tabs.SelectedItem = tab; await InitializeBrowserAsync(browser); }
                tab.Header = ProjectWire.Text(message, "title").Replace("Waveform · ", "").Replace("Native capture", "Capture").Replace("Historical recording", "Saved recording"); tab.Visibility = Visibility.Visible; tabs.SelectedItem = tab; panels.Add(panel, tab); browsers.Add(panel, browser); browserPanels.Add(browser, panel);
                string html = message.GetProperty("html").GetString();
                ProjectWire.Need(!string.IsNullOrEmpty(html) && ProjectWire.Utf8.GetByteCount(html) <= 196608, "The renderer bootstrap exceeds its bound.");
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_PROBE_REQUEST"))) File.WriteAllText(Path.Combine(engine.DirectoryPath, "bootstrap-" + panel + ".html"), html, ProjectWire.Utf8);
                NavigateBootstrap(browser, html);
            }
            else if (kind == "browser") { WebView2 browser; if (browsers.TryGetValue(panel, out browser)) browser.CoreWebView2.PostWebMessageAsJson(message.GetProperty("message").GetRawText()); }
            else if (kind == "reveal") { TabItem tab; if (panels.TryGetValue(panel, out tab)) tabs.SelectedItem = tab; }
            else if (kind == "panel-close")
            {
                WebView2 browser; TabItem tab;
                if (browsers.TryGetValue(panel, out browser))
                {
                    if (engine != null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_PROBE_REQUEST")))
                    {
                        string observed = await browser.CoreWebView2.ExecuteScriptAsync("JSON.stringify({url:location.href,ready:document.readyState,api:typeof acquireVsCodeApi,renderer:typeof ChdlRenderer,codec:typeof WaveformProbe,boot:typeof CHDL_M25_WAVE_BOOT,scripts:[...document.scripts].map(s=>({src:s.src,nonce:s.nonce})),text:document.body.innerText.slice(0,1000),resources:performance.getEntriesByType('resource').map(r=>({name:r.name,duration:r.duration,bytes:r.transferSize}))})");
                        ProjectFiles.WriteJson(Path.Combine(engine.DirectoryPath, "native-document-" + Guid.NewGuid().ToString("N") + ".json"), new { panel, observed, webMessagesEnabled = browser.CoreWebView2.Settings.IsWebMessageEnabled });
                    }
                    browsers.Remove(panel); browserPanels.Remove(browser); documentUris.Remove(browser); browser.Dispose();
                }
                if (panels.TryGetValue(panel, out tab)) { panels.Remove(panel); tabs.Items.Remove(tab); }
            }
        }
        private async Task InitializeBrowserAsync(WebView2 browser)
        {
            SetBrowserBackground(browser);
            await browser.EnsureCoreWebView2Async(environment); await factory().SwitchToMainThreadAsync();
            var core = browser.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false; core.Settings.AreDevToolsEnabled = false; core.Settings.IsStatusBarEnabled = false;
            core.SetVirtualHostNameToFolderMapping("chdl-waveform.test", Path.Combine(Path.GetDirectoryName(typeof(WaveformControl).Assembly.Location), "debug"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.NavigationStarting += (s, e) =>
            {
                string admitted; documentUris.TryGetValue(browser, out admitted);
                if (e.Uri != "about:blank" && e.Uri != admitted) e.Cancel = true;
                if (engine != null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_PROBE_REQUEST"))) ProjectFiles.WriteJson(Path.Combine(engine.DirectoryPath, "navigation-start-" + Guid.NewGuid().ToString("N") + ".json"), new { uriPrefix = e.Uri.Substring(0, Math.Min(40, e.Uri.Length)), uriLength = e.Uri.Length, exactBootstrap = e.Uri == admitted, canceled = e.Cancel });
            };
            core.NavigationCompleted += (s, e) =>
            {
                if (engine != null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_PROBE_REQUEST"))) ProjectFiles.WriteJson(Path.Combine(engine.DirectoryPath, "navigation-end-" + Guid.NewGuid().ToString("N") + ".json"), new { sourcePrefix = core.Source.Substring(0, Math.Min(40, core.Source.Length)), succeeded = e.IsSuccess, webError = e.WebErrorStatus.ToString() });
            };
            core.NewWindowRequested += (s, e) => e.Handled = true;
            core.PermissionRequested += (s, e) => e.State = CoreWebView2PermissionState.Deny;
            core.WebMessageReceived += (s, e) =>
            {
                try
                {
                    string panel; bool mapped = browserPanels.TryGetValue(browser, out panel);
                    if (engine != null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHDL_M28_WAVE_PROBE_REQUEST"))) ProjectFiles.WriteJson(Path.Combine(engine.DirectoryPath, "native-web-message-" + Guid.NewGuid().ToString("N") + ".json"), new { mapped, disposed, sourcePrefix = e.Source.Substring(0, Math.Min(40, e.Source.Length)), messageBytes = ProjectWire.Utf8.GetByteCount(e.WebMessageAsJson) });
                    if (disposed || engine == null || !mapped) return;
                    string admitted; documentUris.TryGetValue(browser, out admitted);
                    ProjectWire.Need(e.Source == "about:blank" || e.Source == admitted, "Foreign waveform message origin.");
                    if (!stale && !GuardCurrent()) Retire();
                    using (var data = ProjectWire.Parse(ProjectWire.Utf8.GetBytes(e.WebMessageAsJson), 262144)) engine.Send(new { kind = "browser", panelId = panel, message = data.RootElement.Clone() });
                }
                catch (Exception error) { status.Text = error.Message; if (engine != null) ProjectFiles.WriteJson(Path.Combine(engine.DirectoryPath, "native-browser-error-" + Guid.NewGuid().ToString("N") + ".json"), new { source = e.Source, error = error.ToString() }); }
            };
        }
        private void NavigateBootstrap(WebView2 browser, string html)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // The observed 158 runtime reports a data URI for NavigateToString.
            // Admit only the byte-exact current bootstrap, never a data prefix.
            documentUris[browser] = "data:text/html;charset=utf-8;base64," + Convert.ToBase64String(ProjectWire.Utf8.GetBytes(html));
            browser.CoreWebView2.NavigateToString(html);
        }
        private async Task DeliverAsync(JsonElement message)
        {
            try { await ReceiveAsync(message); }
            catch (Exception error)
            {
                await factory().SwitchToMainThreadAsync(); status.Text = "The waveform window could not complete its bounded operation. Reconnect to retry.";
                if (engine != null) ProjectFiles.WriteJson(Path.Combine(engine.DirectoryPath, "native-event-error-" + Guid.NewGuid().ToString("N") + ".json"), new { kind = message.GetProperty("kind").GetString(), error = error.ToString() });
            }
        }
        internal async Task<object> ProbeAsync(JsonElement request)
        {
            string operation = ProjectWire.Text(request, "operation");
            if (operation == "mixed-input")
            {
                return await ProbeMixedInputAsync(request.GetProperty("parameters"));
            }
            if (operation == "layout")
            {
                await factory().SwitchToMainThreadAsync();
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this); var documents = new List<object>();
                foreach (var pair in browsers)
                {
                    string observed = await pair.Value.CoreWebView2.ExecuteScriptAsync("JSON.stringify({width:innerWidth,height:innerHeight,devicePixelRatio:devicePixelRatio,documentFocused:document.hasFocus(),activeElement:{tag:document.activeElement?.tagName||null,role:document.activeElement?.getAttribute('role')||null,label:document.activeElement?.getAttribute('aria-label')?.slice(0,256)||null},theme:document.querySelector('.chdl-workspace')?.dataset.theme||null,background:document.querySelector('.chdl-workspace')?getComputedStyle(document.querySelector('.chdl-workspace')).backgroundColor:null,foreground:document.querySelector('.chdl-workspace')?getComputedStyle(document.querySelector('.chdl-workspace')).color:null,documentWidth:document.documentElement.scrollWidth,timeline:document.querySelector('.wave-timeline')?{width:document.querySelector('.wave-timeline').getBoundingClientRect().width,height:document.querySelector('.wave-timeline').getBoundingClientRect().height}:null,detailsOpen:document.querySelector('.wave-inspector')?.open||false,detailsBodyDisplay:document.querySelector('.wave-inspector-body')?getComputedStyle(document.querySelector('.wave-inspector-body')).display:null,sourceDisabled:document.querySelector('.wave-selection button')?.disabled??null})");
                    string mixed = await pair.Value.CoreWebView2.ExecuteScriptAsync("JSON.stringify(document.querySelector('.mixed-waveform')?{theme:document.querySelector('.mixed-waveform').dataset.theme,width:innerWidth,height:innerHeight,ratio:devicePixelRatio,focused:document.hasFocus(),lanes:[...document.querySelectorAll('.mixed-label')].map(e=>e.innerText),status:document.querySelector('.mixed-status').innerText,cursors:document.querySelector('.mixed-cursors').innerText}:null)");
                    documents.Add(new { panelId = pair.Key, keyboardFocusWithin = pair.Value.IsKeyboardFocusWithin, observed, mixed });
                }
                return new { width = ActualWidth, height = ActualHeight, dpiX = dpi.DpiScaleX, dpiY = dpi.DpiScaleY, palette = WorkspaceStyles.Palette(),
                    connected = engine != null, stale, engineProcessId = engine == null ? 0 : engine.ProcessId, warmControllers = warm.Count,
                    tabs = panels.Select(pair => new { panelId = pair.Key, title = pair.Value.Header as string, selected = pair.Value == tabs.SelectedItem }).ToArray(), documents };
            }
            if (operation == "connect") { await ConnectAsync(); return new { connected = true }; }
            if (operation == "disconnect") { await DisconnectAsync(); return new { disconnected = true }; }
            if (operation == "open-native") { await OpenAsync("native"); return await EngineCommandAsync("inspect"); }
            if (operation == "open-recording") { await OpenAsync("recording"); return await EngineCommandAsync("inspect"); }
            if (operation == "failure") { await FailureAsync(); return await EngineCommandAsync("inspect"); }
            return await EngineCommandAsync(operation, request.TryGetProperty("parameters", out var parameters) ? (object)parameters.Clone() : null);
        }
        private async Task<object> ProbeMixedInputAsync(JsonElement parameters)
        {
            await factory().SwitchToMainThreadAsync();
            var selected = panels.SingleOrDefault(pair => pair.Value == tabs.SelectedItem);
            WebView2 browser = null;
            ProjectWire.Need(!string.IsNullOrEmpty(selected.Key) && browsers.TryGetValue(selected.Key, out browser),
                "Open an owned mixed waveform tab.");
            string operation = ProjectWire.Text(parameters, "kind", 32);
            string selector, script;
            switch (operation)
            {
                case "focus":
                    browser.Focus();
                    script = "document.querySelector('.mixed-lane canvas')?.focus();document.activeElement?.tagName==='CANVAS'";
                    break;
                case "zoom":
                case "fit":
                case "reduce":
                    selector = operation == "zoom" ? "Zoom in" : operation == "fit" ? "Fit captured span" : "Reduce displayed points";
                    script = "Boolean(document.querySelector('.mixed-waveform'))&&Boolean((document.querySelector('button[aria-label=\"" + selector + "\"]').click(),true))";
                    break;
                case "preview":
                case "resolution":
                    string value = ProjectWire.Text(parameters, "value", 80);
                    ProjectWire.Need(value.All(c => (c >= '0' && c <= '9') || c == '/'), "Use an exact unsigned input.");
                    selector = operation == "preview" ? "Interpolation" : "Requested resolution";
                    string label = operation == "preview" ? "Preview linear interpolation" : "Check requested resolution";
                    script = "(()=>{const root=document.querySelector('.mixed-waveform');if(!root)return false;root.querySelector('details').open=true;" +
                        "root.querySelector('input[aria-label^=\"" + selector + "\"]').value=" + JsonSerializer.Serialize(value) + ";" +
                        "root.querySelector('button[aria-label=\"" + label + "\"]').click();return true;})()";
                    break;
                default: throw new InvalidDataException("Unsupported mixed waveform probe action.");
            }
            string accepted = await browser.CoreWebView2.ExecuteScriptAsync(script);
            ProjectWire.Need(accepted == "true", "The installed mixed waveform document did not accept the action.");
            return new { accepted = true, panelId = selected.Key };
        }
        private async Task DisconnectAsync()
        {
            await factory().SwitchToMainThreadAsync(); monitor.Stop(); watcher?.Dispose(); watcher = null;
            if (engine != null) { var old = engine; engine = null; await old.CloseAsync(); }
            await factory().SwitchToMainThreadAsync(); foreach (var browser in browsers.Values) browser.Dispose(); foreach (var slot in warm) slot.Item1.Dispose(); warm.Clear(); browserPanels.Clear(); documentUris.Clear(); browsers.Clear(); panels.Clear(); tabs.Items.Clear(); source?.Dispose(); source = null; status.Text = "Disconnected · saved reports remain available";
        }
        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread(); if (disposed) return; disposed = true; monitor.Stop(); VSColorTheme.ThemeChanged -= ThemeChanged;
            factory().Run(async () => await DisconnectAsync());
        }
    }
}
