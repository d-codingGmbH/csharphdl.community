using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Chdl.VisualStudio
{
    [Guid("5c9a1a5a-184b-45ae-a570-b150b0a53258")]
    public sealed class CompositionWindow : ToolWindowPane
    {
        internal CompositionControl Control { get; private set; }
        public CompositionWindow() : base(null) { Caption = "C# HDL Registered Composition"; }
        protected override void Initialize()
        {
            base.Initialize(); var package = (AsyncPackage)Package;
            Control = new CompositionControl(package.JoinableTaskFactory, () => package, async token =>
            {
                var pane = await package.ShowToolWindowAsync(typeof(CompositionWindow), 0, true, token);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                ProjectWire.Need(ReferenceEquals(pane, this) && ReferenceEquals(pane.Content, Control), "The actual composition tool window changed during debugger launch.");
            });
            Content = Control;
        }
        protected override void Dispose(bool disposing) { if (disposing && Control != null) Control.Dispose(); base.Dispose(disposing); }
    }

    // Real WPF controls and real DTE source selection. The shared Node controller
    // uses either its own registered service or the actual active DAP owner.
    internal sealed class CompositionControl : UserControl, IDisposable
    {
        private readonly JoinableTaskFactory factory;
        private readonly Func<IServiceProvider> services;
        private readonly Func<CancellationToken, Task> ensureVisible;
        private readonly TextBlock status = new TextBlock { Text = "Open the ordinary composition project and its explicit registered selection.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6) };
        private readonly TextBox display = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly TextBlock bankText = new TextBlock { Text = "No paused native bank.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6) }, valueText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6) };
        private readonly ComboBox variants = new ComboBox(), scenarios = new ComboBox(), domains = new ComboBox(), clocks = new ComboBox(), instances = new ComboBox(), signals = new ComboBox(), bindings = new ComboBox(), history = new ComboBox();
        private readonly TextBox time = new TextBox { Width = 130 }, delta = new TextBox { Width = 65 }, fromFrame = new TextBox { Text = "0", Width = 65 };
        private readonly SemaphoreSlim actions = new SemaphoreSlim(1, 1);
        private sealed class BridgeOwner
        {
            internal readonly Process Process;
            internal readonly object Gate = new object();
            internal readonly SemaphoreSlim Writing = new SemaphoreSlim(1, 1);
            internal readonly CompositionEditorCallbacks EditorCallbacks = new CompositionEditorCallbacks();
            internal readonly Dictionary<string, TaskCompletionSource<JsonElement>> Pending = new Dictionary<string, TaskCompletionSource<JsonElement>>();
            internal readonly HashSet<string> Issued = new HashSet<string>(), TimedOut = new HashSet<string>();
            internal readonly FileStream Lifecycle;
            internal readonly Stopwatch Clock = Stopwatch.StartNew();
            internal volatile Exception ReaderFailure, LogFailure;
            internal Task InputClose;
            internal volatile bool Closing;
            internal bool BankSuspended, ExpectedCloseEof;
            internal string LastReadPhase = "not-started", LastReadKind, LastReadId;
            internal int DiagnosticBytes, ProcessId, BankEpoch, ActiveSends;
            internal int? ObservedExitCode;
            internal TaskCompletionSource<bool> SendsDrained;
            internal string ProcessStartUtc;
            internal long LogBytes;
            internal BridgeOwner(Process process, string work)
            {
                Process = process;
                Lifecycle = new FileStream(Path.Combine(work, "native-r2-" + Guid.NewGuid().ToString("N") + ".lifecycle.ndjson"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            }
        }
        private CompositionRegistration registration;
        private Process bridge;
        private volatile BridgeOwner bridgeOwner;
        private Task reading, diagnostics, stopping;
        private CancellationTokenSource launchCancellation;
        private SourceWatcher watcher;
        private EnvDTE.DocumentEvents documentEvents;
        private EnvDTE.TextEditorEvents editorEvents;
        private EnvDTE.SolutionEvents solutionEvents;
        private EnvDTE.DebuggerEvents debuggerEvents;
        private JObject state;
        private int sequence;
        private bool painting, disposed;

        internal CompositionControl(JoinableTaskFactory factory, Func<IServiceProvider> services, Func<CancellationToken, Task> ensureVisible)
        {
            this.factory = factory; this.services = services; this.ensureVisible = ensureVisible; var layout = new DockPanel(); var controls = new StackPanel();
            var first = new WrapPanel(); Button(first, "Open composition selection", () => ExecuteAsync("open", null)); Label(first, "Variant", variants);
            Button(first, "Start composition hardware debug", LaunchAsync);
            Button(first, "Evaluate saved sources", () => ExecuteAsync("evaluate", new { variant = Selected(variants) })); Label(first, "Scenario", scenarios); Button(first, "Open native session", () => ExecuteAsync("session", new { scenarioId = Selected(scenarios) })); controls.Children.Add(first);
            var domainRow = new WrapPanel(); Label(domainRow, "Realized domain", domains); Label(domainRow, "Canonical root clock", clocks);
            Button(domainRow, "Next rising frame for domain", () => AdvanceAsync("domain-edge", null)); controls.Children.Add(domainRow);
            var step = new WrapPanel(); Button(step, "Next observation", () => AdvanceAsync("observation", null)); Button(step, "Next PreCommit", () => AdvanceAsync("position", "PreCommit")); Button(step, "Next Settled", () => AdvanceAsync("position", "Settled")); step.Children.Add(new TextBlock { Text = "Exact time fs", Margin = new Thickness(5) }); step.Children.Add(time); controls.Children.Add(step);
            step.Children.Add(new TextBlock { Text = "Exact delta (optional)", Margin = new Thickness(5) }); step.Children.Add(delta);
            var source = new WrapPanel(); Label(source, "Concrete instance", instances); Label(source, "Storage", signals); Label(source, "Domain binding", bindings); Button(source, "Select native sample in source", SelectAsync); controls.Children.Add(source);
            var window = new WrapPanel(); window.Children.Add(fromFrame); Button(window, "Read two captured frames", WindowAsync); Label(window, "Captured frame", history); Button(window, "Cancel session", () => ExecuteAsync("cancel", null)); Button(window, "Close selection", StopAsync); controls.Children.Add(window);
            controls.Children.Add(status); controls.Children.Add(bankText); controls.Children.Add(valueText); DockPanel.SetDock(controls, Dock.Top); layout.Children.Add(controls); layout.Children.Add(display); Content = layout;
            instances.SelectionChanged += (s, e) => { if (!painting) PaintSignals(); };
            signals.SelectionChanged += (s, e) => { if (!painting) PaintBindings(); };
            domains.SelectionChanged += (s, e) => { if (!painting) { var item = Data(domains); if (item != null) SelectValue(clocks, (string)item["clockId"]); } };
            history.SelectionChanged += (s, e) => { if (!painting) PaintValue(); };
        }
        private void Button(Panel panel, string text, Func<Task> action)
        {
            var button = new Button { Content = text, Margin = new Thickness(3), Padding = new Thickness(5) };
            button.Click += (s, e) => { var task = factory.RunAsync(async () => { try { await action(); } catch (Exception error) { await factory.SwitchToMainThreadAsync(); status.Text = error.Message; } }); }; panel.Children.Add(button);
        }
        private static void Label(Panel panel, string text, Control control) { panel.Children.Add(new TextBlock { Text = text, Margin = new Thickness(5) }); control.MaxWidth = 400; panel.Children.Add(control); }
        private static JObject Data(ComboBox box) { return (box.SelectedItem as ComboBoxItem)?.Tag as JObject; }
        private static string Selected(ComboBox box) { return (box.SelectedItem as ComboBoxItem)?.Name == "stringValue" ? (string)((ComboBoxItem)box.SelectedItem).Tag : (string)Data(box)?["_id"]; }
        private static void SelectValue(ComboBox box, string value) { foreach (ComboBoxItem item in box.Items) { var data = item.Tag as JObject; if ((string)data?["_id"] == value) { box.SelectedItem = item; return; } } }
        private static void Fill(ComboBox box, IEnumerable<JObject> rows, string id, Func<JObject, string> label)
        {
            string prior = Selected(box); box.Items.Clear();
            foreach (var source in rows) { var value = (JObject)source.DeepClone(); value["_id"] = source[id]; var item = new ComboBoxItem { Content = label(source), Tag = value }; box.Items.Add(item); if ((string)source[id] == prior) box.SelectedItem = item; }
            if (box.SelectedItem == null && box.Items.Count > 0) box.SelectedIndex = 0;
        }
        private EnvDTE80.DTE2 Dte() { ThreadHelper.ThrowIfNotOnUIThread(); var dte = services().GetService(typeof(SDTE)) as EnvDTE80.DTE2; ProjectWire.Need(dte != null, "Actual native editor service unavailable."); return dte; }
        private bool Dirty()
        {
            ThreadHelper.ThrowIfNotOnUIThread(); int count = 0;
            foreach (EnvDTE.Document document in Dte().Documents) { ProjectWire.Need(++count <= 2048, "Document roster exceeds its bound."); if (!document.Saved && Tracked(document.FullName)) return true; }
            foreach (EnvDTE.Project project in Dte().Solution.Projects) if (string.Equals(project.FullName, registration.Physical(registration.Project), StringComparison.OrdinalIgnoreCase) && !project.Saved) return true;
            return false;
        }
        private bool Tracked(string full) { return registration != null && registration.Sources.Concat(new[] { registration.Project }).Any(p => string.Equals(registration.Physical(p), full, StringComparison.OrdinalIgnoreCase)); }
        private static void Note(BridgeOwner owner, string checkpoint, string operation = null, string requestId = null, Exception error = null, bool durable = false)
        {
            lock (owner.Gate)
            {
                try
                {
                    if (owner.LogFailure != null) throw new IOException("The owner lifecycle journal previously failed.");
                    byte[] bytes = ProjectWire.Utf8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new {
                        schema = "chdl.services.m32.native-owner-lifecycle.v1", checkpoint, operation, requestId,
                        elapsedMilliseconds = owner.Clock.ElapsedMilliseconds, pid = owner.ProcessId, processStartUtc = owner.ProcessStartUtc,
                        observedExitCode = owner.ObservedExitCode,
                        lastReadPhase = owner.LastReadPhase, lastReadKind = owner.LastReadKind, lastReadId = owner.LastReadId, expectedCloseEof = owner.ExpectedCloseEof,
                        errorType = error?.GetType().FullName, errorHResult = error?.HResult,
                        safeMessage = error == null ? null : "The recorded native owner operation failed; no source or request arguments are logged."
                    }) + "\n");
                    ProjectWire.Need(bytes.Length <= 4096 && owner.LogBytes + bytes.Length <= 1048576, "Native owner lifecycle journal exceeds1MiB.");
                    owner.Lifecycle.Write(bytes, 0, bytes.Length); owner.LogBytes += bytes.Length;
                    owner.Lifecycle.Flush(durable);
                }
                catch (Exception failure) { if (owner.LogFailure == null) owner.LogFailure = failure; throw new IOException("The native owner lifecycle checkpoint could not be retained.", failure); }
            }
        }
        private void InvalidateBank(BridgeOwner owner, string message, bool disconnected)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); if (!ReferenceEquals(bridgeOwner, owner)) return;
            lock (owner.Gate) { owner.BankSuspended = true; owner.BankEpoch++; }
            if (state != null)
            {
                var invalid = (JObject)state.DeepClone(); invalid["session"] = null; invalid["selection"] = null; invalid["history"] = new JArray(); invalid["evaluated"] = false;
                if (disconnected) invalid["connected"] = false; Paint(invalid);
            }
            else { history.Items.Clear(); bankText.Text = "No current paused native bank."; valueText.Text = ""; display.Clear(); }
            status.Text = message;
        }
        private void ReaderEnded(BridgeOwner owner, Exception failure)
        {
            lock (owner.Gate)
            {
                if (owner.ReaderFailure != null) return; owner.ReaderFailure = failure; owner.ExpectedCloseEof = owner.Closing && failure is EndOfStreamException;
                foreach (var item in owner.Pending.Values) item.TrySetException(failure); owner.Pending.Clear();
            }
            try { Note(owner, failure is EndOfStreamException ? "reader-eof" : "reader-first-error", error: failure, durable: !owner.Closing); }
            catch (Exception) { /* LogFailure is retained on this same owner and blocks later sends. */ }
            ObserveFailure(CloseInput(owner));
            var update = factory.RunAsync(async () => { await factory.SwitchToMainThreadAsync(); if (!disposed) InvalidateBank(owner, "Native composition bridge reader ended; process cleanup must still be confirmed.", true); });
        }
        private static void ObserveFailure(Task task)
        { _ = task.ContinueWith(t => { var ignored = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); }
        private static void StopCheckpoint(BridgeOwner owner, string checkpoint, ref Exception failure, bool durable = false)
        { try { Note(owner, checkpoint, error: failure, durable: durable); } catch (Exception error) { if (failure == null) failure = error; } }
        private static Task CloseInput(BridgeOwner owner)
        {
            lock (owner.Gate)
            {
                if (owner.InputClose == null) owner.InputClose = Task.Run(() => owner.Process.StandardInput.BaseStream.Close());
                ObserveFailure(owner.InputClose); return owner.InputClose;
            }
        }
        private async Task StartAsync()
        {
            await factory.SwitchToMainThreadAsync(); ProjectWire.Need(bridge == null && stopping == null, "Confirm the existing selection has closed first."); registration = new CompositionRegistration();
            bool loaded = false; foreach (EnvDTE.Project project in Dte().Solution.Projects) if (string.Equals(project.FullName, registration.Physical(registration.Project), StringComparison.OrdinalIgnoreCase)) loaded = true;
            ProjectWire.Need(loaded && !Dirty(), "Load and save the registered ordinary composition project first.");
            var process = new Process { StartInfo = new ProcessStartInfo(registration.Node, "\"" + registration.Adapter + "\" --registration \"" + registration.FilePath + "\"") { WorkingDirectory = registration.Workspace, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            process.StartInfo.EnvironmentVariables.Remove("ELECTRON_RUN_AS_NODE");
            BridgeOwner ownedBridge;
            try { ownedBridge = new BridgeOwner(process, registration.Work); }
            catch { process.Dispose(); throw; }
            bridge = process; bridgeOwner = ownedBridge;
            try { ProjectWire.Need(bridge.Start(), "Native composition controller could not start."); }
            catch { ownedBridge.Lifecycle.Dispose(); bridge.Dispose(); bridge = null; bridgeOwner = null; throw; }
            Exception identityFailure = null;
            try { ownedBridge.ProcessId = bridge.Id; ownedBridge.ProcessStartUtc = bridge.StartTime.ToUniversalTime().ToString("O"); }
            catch (Exception error) { identityFailure = error; }
            reading = Task.Run(() => ReadAsync(ownedBridge)); diagnostics = Task.Run(() => DrainAsync(ownedBridge));
            if (identityFailure != null)
            {
                ObserveFailure(CloseInput(ownedBridge));
                try { Note(ownedBridge, "process-identity-failed", error: identityFailure, durable: true); } catch (Exception) { }
                throw new InvalidOperationException("The started native composition process identity is unconfirmed; its owner remains recorded.", identityFailure);
            }
            try { Note(ownedBridge, "process-started"); }
            catch { ObserveFailure(CloseInput(ownedBridge)); throw; }
            documentEvents = Dte().Events.DocumentEvents; documentEvents.DocumentSaved += Saved;
            editorEvents = Dte().Events.TextEditorEvents; editorEvents.LineChanged += Changed;
            solutionEvents = Dte().Events.SolutionEvents; solutionEvents.BeforeClosing += Closing;
            debuggerEvents = Dte().Events.DebuggerEvents; debuggerEvents.OnEnterBreakMode += DebugBreak; debuggerEvents.OnEnterRunMode += DebugRun; debuggerEvents.OnEnterDesignMode += DebugRun;
            watcher = new SourceWatcher(factory, registration.Sources.Concat(new[] { registration.Project }).Select(registration.Physical), () => Retire("saved"));
            variants.Items.Clear(); foreach (string variant in registration.Variants) variants.Items.Add(new ComboBoxItem { Name = "stringValue", Content = variant, Tag = variant }); if (variants.Items.Count > 0) variants.SelectedIndex = 0;
        }
        private void Saved(EnvDTE.Document document) { ThreadHelper.ThrowIfNotOnUIThread(); if (Tracked(document.FullName)) Retire("saved"); }
        private void Changed(EnvDTE.TextPoint start, EnvDTE.TextPoint end, int hint) { ThreadHelper.ThrowIfNotOnUIThread(); if (bridge != null && Dirty()) Retire("dirty"); }
        private void Closing() { var task = factory.RunAsync(StopAsync); }
        // A legitimate custom step emits another Break; it does not retire the bank epoch.
        private void DebugBreak(EnvDTE.dbgEventReason reason, ref EnvDTE.dbgExecutionAction action) { var owner = bridgeOwner; if (owner != null) { lock (owner.Gate) { owner.BankSuspended = false; } var task = factory.RunAsync(async () => { try { ProjectWire.Need(ReferenceEquals(bridgeOwner, owner), "The native composition debugger owner changed."); await ExecuteAsync("state", null); } catch (Exception error) { await factory.SwitchToMainThreadAsync(); if (ReferenceEquals(bridgeOwner, owner)) status.Text = "composition debugger state unavailable: " + error.Message; } }); } }
        private void DebugRun(EnvDTE.dbgEventReason reason)
        {
            var owner = bridgeOwner; if (owner == null) return;
            InvalidateBank(owner, "The debugger is running or ended; no current paused native bank is available.", false);
            var task = factory.RunAsync(async () => { try { ProjectWire.Need(ReferenceEquals(bridgeOwner, owner), "The native composition debugger owner changed."); Note(owner, "debug-bank-invalidated"); await SendOwnedAsync(owner, "debug-running", null, 65000); } catch (Exception error) { await factory.SwitchToMainThreadAsync(); if (ReferenceEquals(bridgeOwner, owner)) status.Text = "composition debugger bank unavailable: " + error.Message; } });
        }
        private void Retire(string reason) { var owner = bridgeOwner; if (owner == null || disposed) return; status.Text = "Source changed; current composition authority is retired until explicit saved-source evaluation."; var work = factory.RunAsync(async () => { try { await SendOwnedAsync(owner, "retire", new { reason }, 65000); } catch (Exception error) { await factory.SwitchToMainThreadAsync(); if (ReferenceEquals(bridgeOwner, owner)) status.Text = "composition stop unconfirmed: " + error.Message; } }); }
        internal async Task<JsonElement> ExecuteAsync(string operation, object argument)
        {
            await actions.WaitAsync(); try
            {
                if (operation == "open") await StartAsync(); var owner = bridgeOwner; ProjectWire.Need(owner != null, "Open the registered composition selection first."); int epoch; lock (owner.Gate) epoch = owner.BankEpoch; var result = await SendOwnedAsync(owner, operation, argument, 65000);
                JsonElement ignored; var current = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("description", out ignored) ? result : await SendOwnedAsync(owner, "state", null, 65000);
                await factory.SwitchToMainThreadAsync(); var next = JObject.Parse(current.GetRawText());
                lock (owner.Gate) { ProjectWire.Need(ReferenceEquals(bridgeOwner, owner) && !owner.Process.HasExited && owner.ReaderFailure == null && !owner.Closing && owner.BankEpoch == epoch && (!owner.BankSuspended || next["session"] == null || next["session"].Type == JTokenType.Null), "The composition owner or paused bank ended before its UI result could be published."); Paint(next); } return result;
            }
            finally { actions.Release(); }
        }
        private Task<JsonElement> SendAsync(string operation, object argument, int timeout = 65000)
        { return SendOwnedAsync(bridgeOwner, operation, argument, timeout); }
        private async Task<JsonElement> SendOwnedAsync(BridgeOwner owner, string operation, object argument, int timeout)
        {
            var began = Stopwatch.StartNew(); ProjectWire.Need(timeout > 0 && timeout <= 65000, "Finite native composition request budget required.");
            ProjectWire.Need(owner != null && ReferenceEquals(bridgeOwner, owner) && !owner.Process.HasExited, "Open the registered composition selection first.");
            string id = "native/" + Interlocked.Increment(ref sequence); var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (owner.Gate)
            {
                ProjectWire.Need(owner.ReaderFailure == null && owner.LogFailure == null && (!owner.Closing || operation == "close"), "The owning composition reader or lifecycle has ended; confirm process cleanup first.");
                ProjectWire.Need(owner.Pending.Count < 8 && owner.Issued.Count < 2000, "Native composition pending/command limit."); owner.Issued.Add(id); owner.Pending.Add(id, completion);
                if (owner.ActiveSends++ == 0) owner.SendsDrained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            Task write = null; bool timedOut = false, writeFinished = false;
            using (var cancellation = new CancellationTokenSource())
            {
                var deadline = Task.Delay(Math.Max(1, timeout - (int)began.ElapsedMilliseconds));
                cancellation.CancelAfter(Math.Max(1, timeout - (int)began.ElapsedMilliseconds));
                try
                {
                    Note(owner, "command-issued", operation, id);
                    write = WriteAsync(owner, new { kind = "command", id, operation, argument }, cancellation.Token, id);
                    var first = await Task.WhenAny(write, completion.Task, deadline).ConfigureAwait(false);
                    if (first == completion.Task && (completion.Task.IsFaulted || completion.Task.IsCanceled)) await completion.Task.ConfigureAwait(false);
                    if (await Task.WhenAny(write, deadline).ConfigureAwait(false) != write) { timedOut = true; throw new TimeoutException("Native composition write deadline; stop is unconfirmed."); }
                    await write.ConfigureAwait(false); writeFinished = true; Note(owner, "command-written", operation, id);
                    if (await Task.WhenAny(completion.Task, deadline).ConfigureAwait(false) != completion.Task || began.ElapsedMilliseconds >= timeout) { timedOut = true; throw new TimeoutException("Native composition request deadline; stop is unconfirmed."); }
                    return await completion.Task.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    timedOut |= cancellation.IsCancellationRequested;
                    lock (owner.Gate) { if (owner.Pending.Remove(id) && timedOut) owner.TimedOut.Add(id); }
                    cancellation.Cancel(); if (write != null) { ObserveFailure(write); if (!writeFinished) ObserveFailure(CloseInput(owner)); }
                    Note(owner, timedOut ? "command-timeout" : "command-failed", operation, id, error);
                    if (timedOut && error is OperationCanceledException) throw new TimeoutException("Native composition write deadline; stop is unconfirmed.", error); throw;
                }
                finally { lock (owner.Gate) { owner.Pending.Remove(id); if (--owner.ActiveSends == 0) owner.SendsDrained.TrySetResult(true); } ObserveFailure(completion.Task); }
            }
        }
        private async Task WriteAsync(BridgeOwner owner, object value, CancellationToken cancellation, string requestId)
        {
            byte[] bytes = ProjectWire.Utf8.GetBytes(System.Text.Json.JsonSerializer.Serialize(value) + "\n"); ProjectWire.Need(bytes.Length <= 262145, "Native composition frame limit.");
            await owner.Writing.WaitAsync(cancellation).ConfigureAwait(false);
            try { lock (owner.Gate) ProjectWire.Need(ReferenceEquals(bridgeOwner, owner) && owner.InputClose == null && owner.ReaderFailure == null, "The exact owning composition input pipe has closed."); Note(owner, "writer-acquired", requestId: requestId); await owner.Process.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length, cancellation).ConfigureAwait(false); await owner.Process.StandardInput.BaseStream.FlushAsync(cancellation).ConfigureAwait(false); }
            finally { owner.Writing.Release(); }
        }
        private async Task ReadAsync(BridgeOwner owner)
        {
            try
            {
                var input = new Chdl.VisualStudio.Transport.BoundedPipeReader(owner.Process.StandardOutput.BaseStream); string line;
                while (true)
                {
                    owner.LastReadPhase = "await-frame"; owner.LastReadKind = null; owner.LastReadId = null;
                    line = await input.ReadAsync(); if (line == null) break; owner.LastReadPhase = "parse-frame";
                    using (var doc = ProjectWire.Parse(ProjectWire.Utf8.GetBytes(line), 262144))
                    {
                        var value = doc.RootElement; string kind = ProjectWire.Text(value, "kind", 16), id = ProjectWire.Text(value, "id", 100);
                        owner.LastReadPhase = "validate-envelope";
                        ProjectWire.Need(kind == "state" && id == "state" || kind == "editor" && System.Text.RegularExpressions.Regex.IsMatch(id, @"^editor/[1-9][0-9]{0,9}$") || kind == "reply" && System.Text.RegularExpressions.Regex.IsMatch(id, @"^native/[1-9][0-9]{0,9}$"), "Foreign native composition envelope.");
                        owner.LastReadKind = kind; owner.LastReadId = id; owner.LastReadPhase = "dispatch-frame";
                        if (kind == "editor")
                        {
                            owner.LastReadPhase = "editor-callback";
                            string method = ProjectWire.Text(value, "method", 32); ProjectWire.Need(new[] { "debugState", "serviceRequest", "readSources", "navigate" }.Contains(method, StringComparer.Ordinal), "Unknown native composition editor callback.");
                            var argument = value.GetProperty("argument").Clone();
                            owner.EditorCallbacks.Dispatch(id, () => !disposed && ReferenceEquals(bridgeOwner, owner),
                                () => ReplyEditorAsync(owner, method, id, argument), failure => ReaderEnded(owner, failure));
                        }
                        else if (kind == "state") { var copy = value.GetProperty("data").GetRawText(); int epoch; lock (owner.Gate) epoch = owner.BankEpoch; var update = factory.RunAsync(async () => { await factory.SwitchToMainThreadAsync(); var next = JObject.Parse(copy); lock (owner.Gate) { if (!disposed && ReferenceEquals(bridgeOwner, owner) && !owner.Process.HasExited && owner.ReaderFailure == null && !owner.Closing && owner.BankEpoch == epoch && (!owner.BankSuspended || next["session"] == null || next["session"].Type == JTokenType.Null)) Paint(next); } }); }
                        else
                        {
                            owner.LastReadPhase = "reply-correlation";
                            ProjectWire.Need(kind == "reply", "Unknown composition bridge message."); TaskCompletionSource<JsonElement> held;
                            Note(owner, "command-reply-received", requestId: id);
                            bool late; lock (owner.Gate) { late = owner.Issued.Contains(id) && owner.TimedOut.Remove(id); if (late) held = null; else { ProjectWire.Need(owner.Pending.TryGetValue(id, out held), "Foreign or duplicate composition bridge reply."); owner.Pending.Remove(id); } }
                            if (late) { Note(owner, "late-timedout-reply-discarded", requestId: id); continue; }
                            try { if (ProjectWire.Text(value, "outcome") == "Succeeded") held.TrySetResult(value.GetProperty("data").Clone()); else held.TrySetException(new InvalidOperationException(ProjectWire.Text(value.GetProperty("error"), "code") + ": " + ProjectWire.Text(value.GetProperty("error"), "message"))); }
                            catch (Exception error) { held.TrySetException(error); throw; }
                        }
                    }
                }
            }
            catch (Exception error) { ReaderEnded(owner, error); return; }
            finally { owner.EditorCallbacks.End(); }
            ReaderEnded(owner, new EndOfStreamException("The owning native composition bridge ended."));
        }
        private async Task ReplyEditorAsync(BridgeOwner owner, string method, string id, JsonElement argument)
        {
            object data = null, error = null; try { Note(owner, "editor-entered", method, id); data = await EditorAsync(owner, method, argument); }
            catch (Exception failure) { error = new { code = "NativeR2EditorRefused", message = failure.Message }; }
            using (var cancellation = new CancellationTokenSource(15000))
            {
                Note(owner, "editor-reply-writing", method, id);
                var write = WriteAsync(owner, new { kind = "editorReply", id, data, error }, cancellation.Token, id);
                if (await Task.WhenAny(write, Task.Delay(15000)).ConfigureAwait(false) != write) { ObserveFailure(write); ObserveFailure(CloseInput(owner)); throw new TimeoutException("The owning composition editor-reply write did not complete."); }
                await write.ConfigureAwait(false);
            }
            Note(owner, "editor-replied", requestId: id);
        }
        private async Task DrainAsync(BridgeOwner owner) { var bytes = new byte[4096]; int count; try { while ((count = await owner.Process.StandardError.BaseStream.ReadAsync(bytes, 0, bytes.Length)) != 0) { owner.DiagnosticBytes += count; ProjectWire.Need(owner.DiagnosticBytes <= 1048576, "Native composition diagnostic limit."); } } catch (Exception error) { ReaderEnded(owner, error); throw; } }
        private async Task<object> EditorAsync(BridgeOwner owner, string method, JsonElement argument)
        {
            await factory.SwitchToMainThreadAsync(); ProjectWire.Need(!disposed && ReferenceEquals(bridgeOwner, owner) && owner.ReaderFailure == null && !owner.Closing, "The owning composition editor closed.");
            if (method == "debugState" || method == "serviceRequest")
            {
                ProjectWire.Need(!HardwareProtocol.HasPendingLaunch, "The native debugger launch is still pending; no second composition owner may start.");
                var route = HardwareProtocol.Active; if (method == "debugState" && !CompositionHardwareDebug.IsActive) return null; ProjectWire.Need(CompositionHardwareDebug.IsActive && route != null, "The owning native composition DAP context ended.");
                JObject request = method == "debugState" ? new JObject { ["operation"] = "state", ["argument"] = new JObject() } : JObject.Parse(argument.GetRawText());
                var reply = await route.RequestAsync("chdlR2", request); return System.Text.Json.JsonSerializer.Deserialize<JsonElement>(reply.ToString(Formatting.None));
            }
            if (method == "readSources")
            {
                int bytes = 0; var sources = registration.Sources.Select(relative => { byte[] raw = ProjectFiles.Read(registration.Physical(relative), 65536); bytes += raw.Length; ProjectWire.Need(bytes <= 65536, "Saved composition closure exceeds64KiB."); string text = ProjectWire.Utf8.GetString(raw); return new { path = relative, hash = ProjectFiles.Hash(registration.Physical(relative)), sourceUtf16Length = text.Length, text }; }).ToArray();
                return new { dirty = Dirty(), projectHash = ProjectFiles.Hash(registration.Physical(registration.Project)), sources };
            }
            ProjectWire.Need(method == "navigate", "Unknown real composition editor callback."); string logical = ProjectWire.Text(argument, "path", 512);
            ProjectWire.Need(registration.Sources.Contains(logical, StringComparer.Ordinal) && !Dirty(), "Save the registered current composition source first."); string file = registration.Physical(logical), hash = ProjectWire.Text(argument, "hash"), original = ProjectWire.Utf8.GetString(ProjectFiles.Read(file, 65536));
            ProjectWire.Need(ProjectFiles.Hash(file) == hash && original.Length == argument.GetProperty("sourceUtf16Length").GetInt32(), "The saved source differs from the selected native sample.");
            int start = argument.GetProperty("start").GetInt32(), length = argument.GetProperty("length").GetInt32(); ProjectWire.Need(start >= 0 && length > 0 && start <= original.Length - length, "Bounded exact UTF16 selection required.");
            var window = Dte().ItemOperations.OpenFile(file, EnvDTE.Constants.vsViewKindCode); window.Activate(); var document = Dte().ActiveDocument; var textDocument = document.Object("TextDocument") as EnvDTE.TextDocument;
            ProjectWire.Need(document.Saved && textDocument != null && textDocument.StartPoint.CreateEditPoint().GetText(textDocument.EndPoint) == original, "Actual native editor buffer differs from saved source.");
            var selection = textDocument.Selection; selection.MoveToAbsoluteOffset(start + 1, false); selection.MoveToAbsoluteOffset(start + length + 1, true);
            int observed = Math.Min(selection.AnchorPoint.AbsoluteCharOffset, selection.ActivePoint.AbsoluteCharOffset) - 1;
            ProjectWire.Need(document.Saved && ProjectFiles.Hash(file) == hash && selection.Text == original.Substring(start, length) && observed == start && Math.Abs(selection.AnchorPoint.AbsoluteCharOffset - selection.ActivePoint.AbsoluteCharOffset) == length, "The actual native source readback changed.");
            return new { path = logical, sourceHash = hash, start = observed, length = selection.Text.Length, selectedText = selection.Text, dirty = !document.Saved };
        }
        private void Paint(JObject value)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); state = (JObject)value.DeepClone(); display.Text = value.ToString(Formatting.Indented); var d = value["description"] as JObject;
            if (d == null)
            {
                painting = true;
                try { foreach (var box in new[] { scenarios, domains, clocks, instances, signals, bindings, history }) box.Items.Clear(); }
                finally { painting = false; }
                status.Text = "Current authority retired; explicitly evaluate saved source.";
                bankText.Text = "No current paused native bank."; valueText.Text = ""; return;
            }
            painting = true; try
            {
                status.Text = ((bool?)value["evaluated"] == true ? "Current selection" : "Evaluate saved source before execution") + " · " + (string)value["mode"] + " · " + (string)d["selectionKind"] + " · " + ((JArray)d["domains"]).Count + " realized domains / " + ((JArray)d["clocks"]).Count + " canonical roots · generation " + (string)d["generation"];
                Fill(scenarios, ((JArray)d["scenarios"]).OfType<JObject>(), "scenarioId", x => (string)x["scenarioId"]);
                Fill(domains, ((JArray)d["domains"]).OfType<JObject>(), "domainId", x => (string)x["instancePath"] + "/" + (string)x["key"] + " [" + (string)x["domainId"] + "]");
                Fill(clocks, ((JArray)d["clocks"]).OfType<JObject>(), "clockId", x => (string)x["clockId"]);
                if (Data(domains) != null) SelectValue(clocks, (string)Data(domains)["clockId"]);
                Fill(instances, ((JArray)d["hierarchy"]).OfType<JObject>(), "instanceId", x => (string)x["path"] + " [" + (string)x["instanceId"] + "] " + (string)(x["source"] as JObject)?["path"]);
                string priorHistory = Selected(history);
                Fill(history, (value["history"] as JArray ?? new JArray()).OfType<JObject>(), "frameOrdinal", x => "frame " + (string)x["frameOrdinal"] + " · " + (string)x["timeFs"] + " fs · " + (string)x["phase"]);
                if (priorHistory == null) history.SelectedIndex = -1;
            }
            finally { painting = false; } PaintSignals();
        }
        private void PaintSignals()
        {
            var description = state?["description"] as JObject; if (description == null) return; string instance = Selected(instances); painting = true;
            try { Fill(signals, ((JArray)description["signals"]).OfType<JObject>().Where(x => (string)x["instanceId"] == instance), "storageId", x => (string)(x["label"] ?? x["key"] ?? x["storageId"]) + " · " + (string)x["source"]["path"] + " @" + (string)x["source"]["start"]); }
            finally { painting = false; } PaintBindings();
        }
        private void PaintBindings() { var signal = Data(signals); Fill(bindings, (signal?["domainBindings"] as JArray ?? new JArray()).OfType<JObject>(), "domainId", x => (string)x["role"] + " " + (string)x["domainId"]); PaintValue(); }
        private JObject Frame() { var session = state?["session"] as JObject; return Data(history) ?? session?["frame"] as JObject; }
        private void PaintValue()
        {
            var frame = Frame(); var signal = Data(signals);
            bankText.Text = frame == null ? "No paused native bank." : (Data(history) == null ? "Paused bank" : "Captured history bank") + " · frame " + (string)frame["frameOrdinal"] + " / runtime observation " + (string)frame["runtimeObservationOrdinal"] + " · " + (string)frame["timeFs"] + " fs · " + (string)frame["phase"] + " · delta " + (string)frame["delta"] + " · episode complete " + (string)frame["episodeComplete"];
            var sample = (frame?["samples"] as JArray ?? new JArray()).OfType<JObject>().FirstOrDefault(s => (string)s["storageId"] == (string)signal?["storageId"] && (string)s["instanceId"] == (string)signal?["instanceId"]);
            var selection = state?["selection"] as JObject; var selectedPosition = selection?["position"] as JObject; var selectedSample = selection?["sample"] as JObject;
            if (sample == null && frame != null && signal != null && selectedPosition != null && selectedSample != null && (int?)selectedPosition["frameOrdinal"] == (int?)frame["frameOrdinal"] && (string)selectedSample["storageId"] == (string)signal["storageId"]) sample = selectedSample;
            valueText.Text = sample == null ? "Choose an exact native sample to read its raw value." : (string)sample["instancePath"] + " · " + (string)sample["storageId"] + " · sample " + (string)sample["sampleOrdinal"] + " · " + (string)sample["value"]["bits"] + " [" + (string)sample["value"]["domain"] + "/" + (string)sample["value"]["width"] + "]";
        }
        private async Task AdvanceAsync(string kind, string phase)
        {
            int exactDelta; int? selectedDelta = null; if (kind == "position" && !string.IsNullOrEmpty(delta.Text)) { ProjectWire.Need(int.TryParse(delta.Text, out exactDelta) && exactDelta >= 0, "A nonnegative exact native delta is required."); selectedDelta = exactDelta; }
            var selector = new { kind, timeFs = kind == "position" && !string.IsNullOrEmpty(time.Text) ? time.Text : null, phase, delta = selectedDelta,
                domainId = kind == "domain-edge" ? Selected(domains) : null, clockId = kind == "domain-edge" ? Selected(clocks) : null, edge = kind == "domain-edge" ? "rising" : null };
            await ExecuteAsync("advance", new { selector });
        }
        private async Task LaunchAsync()
        {
            await factory.SwitchToMainThreadAsync();
            ProjectWire.Need(!disposed && launchCancellation == null, "An actual composition debugger launch is already pending or the view closed.");
            using (var cancellation = new CancellationTokenSource(65000))
            {
                launchCancellation = cancellation;
                try
                {
                    await StopAsync(); await factory.SwitchToMainThreadAsync(cancellation.Token);
                    var events = Dte().Events.DebuggerEvents;
                    var firstBreak = new TaskCompletionSource<HardwareProtocol>(TaskCreationOptions.RunContinuationsAsynchronously);
                    CompositionDebugSourceGuard launchedGuard = null; bool launchReturned = false;
                    Action<HardwareProtocol> requireOwner = owner => ProjectWire.Need(
                        !disposed && Dte().Debugger.CurrentMode == EnvDTE.dbgDebugMode.dbgBreakMode && !HardwareProtocol.HasPendingLaunch &&
                        owner != null && !owner.HasEnded && ReferenceEquals(HardwareProtocol.Active, owner) && launchedGuard != null &&
                        ReferenceEquals(CompositionHardwareDebug.Guard, launchedGuard) && launchedGuard.Owns(owner) && !launchedGuard.Retired && launchedGuard.Current(),
                        "The actual first visible Break must retain the newly launched current composition debugger owner.");
                    Action observeBreak = () =>
                    {
                        if (!launchReturned) return;
                        try
                        {
                            var owner = HardwareProtocol.Active;
                            requireOwner(owner);
                            firstBreak.TrySetResult(owner);
                        }
                        catch (Exception error) { firstBreak.TrySetException(error); }
                    };
                    EnvDTE._dispDebuggerEvents_OnEnterBreakModeEventHandler enteredBreak = (EnvDTE.dbgEventReason reason, ref EnvDTE.dbgExecutionAction action) => observeBreak();
                    EnvDTE._dispDebuggerEvents_OnEnterDesignModeEventHandler enteredDesign = reason => firstBreak.TrySetException(new InvalidOperationException("The actual composition debugger ended before its first visible Break."));
                    using (cancellation.Token.Register(() => firstBreak.TrySetCanceled()))
                    {
                        events.OnEnterBreakMode += enteredBreak; events.OnEnterDesignMode += enteredDesign;
                        try
                        {
                            var previousGuard = CompositionHardwareDebug.Guard;
                            CompositionHardwareDebug.Launch(services()); launchedGuard = CompositionHardwareDebug.Guard; launchReturned = true;
                            ProjectWire.Need(launchedGuard != null && !ReferenceEquals(previousGuard, launchedGuard), "The actual composition launch did not establish a new source guard.");
                            if (Dte().Debugger.CurrentMode == EnvDTE.dbgDebugMode.dbgBreakMode) observeBreak();
                            var owner = await firstBreak.Task; await factory.SwitchToMainThreadAsync(cancellation.Token); requireOwner(owner);
                            var visible = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            Action observeVisible = () => { if (IsLoaded && IsVisible) visible.TrySetResult(true); };
                            RoutedEventHandler loaded = (sender, args) => observeVisible();
                            DependencyPropertyChangedEventHandler visibilityChanged = (sender, args) => observeVisible();
                            using (cancellation.Token.Register(() => visible.TrySetCanceled()))
                            {
                                Loaded += loaded; IsVisibleChanged += visibilityChanged;
                                try { await ensureVisible(cancellation.Token); observeVisible(); await visible.Task; }
                                finally { await factory.SwitchToMainThreadAsync(); Loaded -= loaded; IsVisibleChanged -= visibilityChanged; }
                            }
                            requireOwner(owner);
                        }
                        finally { await factory.SwitchToMainThreadAsync(); events.OnEnterBreakMode -= enteredBreak; events.OnEnterDesignMode -= enteredDesign; }
                    }
                }
                finally { if (ReferenceEquals(launchCancellation, cancellation)) launchCancellation = null; }
            }
        }
        private async Task SelectAsync()
        {
            var frame = Frame(); var signal = Data(signals); ProjectWire.Need(frame != null && signal != null, "Open an actual native bank and concrete signal first.");
            var address = ((JArray)frame["sampleAddresses"]).OfType<JObject>().Single(x => (string)x["storageId"] == (string)signal["storageId"] && (string)x["instanceId"] == (string)signal["instanceId"]); var binding = Data(bindings);
            var position = new { frameOrdinal = (int)frame["frameOrdinal"], sampleOrdinal = (int)address["sampleOrdinal"], timeFs = (string)frame["timeFs"], phase = (string)frame["phase"], delta = (int)frame["delta"], instanceId = (string)address["instanceId"], storageId = (string)address["storageId"], domainId = (string)binding?["domainId"], clockId = (string)binding?["clockId"] };
            await ExecuteAsync("select", new { position });
        }
        private async Task WindowAsync() { int from; ProjectWire.Need(int.TryParse(fromFrame.Text, out from) && from >= 0, "Exact native frame ordinal required."); var description = state?["description"] as JObject; ProjectWire.Need(description != null, "Open the registered composition selection first."); await ExecuteAsync("window", new { fromFrame = from, signalIds = ((JArray)description["signals"]).Take(6).Select(x => (string)x["storageId"]).ToArray() }); }
        internal async Task<JObject> ProbeAsync(string operation, JObject argument)
        {
            ProjectWire.Need(new[] { "open", "evaluate", "session", "advance", "select", "window", "cancel", "state", "close", "launch" }.Contains(operation, StringComparer.Ordinal), "Closed composition UI observation operation required.");
            if (operation == "close") await StopAsync();
            else if (operation == "launch") await LaunchAsync();
            else if (operation == "evaluate") { await factory.SwitchToMainThreadAsync(); if (argument?["variant"] != null) { foreach (ComboBoxItem option in variants.Items) if ((string)option.Tag == (string)argument["variant"]) variants.SelectedItem = option; ProjectWire.Need(Selected(variants) == (string)argument["variant"], "Select an actual registered variant control."); } await ExecuteAsync("evaluate", new { variant = Selected(variants) }); }
            else if (operation == "session") { await factory.SwitchToMainThreadAsync(); if (argument?["scenarioId"] != null) { SelectValue(scenarios, (string)argument["scenarioId"]); ProjectWire.Need(Selected(scenarios) == (string)argument["scenarioId"], "Select an actual scenario control."); } await ExecuteAsync("session", new { scenarioId = Selected(scenarios) }); }
            else if (operation == "advance")
            {
                await factory.SwitchToMainThreadAsync(); var selector = argument?["selector"] as JObject; ProjectWire.Need(selector != null, "An actual native step control selection is required.");
                string kind = (string)selector["kind"]; time.Text = (string)selector["timeFs"] ?? ""; delta.Text = selector["delta"]?.Type == JTokenType.Null ? "" : (string)selector["delta"] ?? "";
                if (kind == "domain-edge") { SelectValue(domains, (string)selector["domainId"]); SelectValue(clocks, (string)selector["clockId"]); ProjectWire.Need(Selected(domains) == (string)selector["domainId"] && Selected(clocks) == (string)selector["clockId"] && (string)selector["edge"] == "rising", "Choose actual domain/root rising-edge controls."); }
                ProjectWire.Need(kind == "observation" || kind == "domain-edge" || kind == "position" && new[] { "PreCommit", "Settled" }.Contains((string)selector["phase"]), "Choose a visible native phase control."); await AdvanceAsync(kind, (string)selector["phase"]);
            }
            else if (operation == "select")
            {
                await factory.SwitchToMainThreadAsync(); var position = argument?["position"] as JObject; ProjectWire.Need(position != null, "An actual captured sample address is required.");
                SelectValue(instances, (string)position["instanceId"]); PaintSignals(); SelectValue(signals, (string)position["storageId"]); PaintBindings();
                ProjectWire.Need(Selected(instances) == (string)position["instanceId"] && Selected(signals) == (string)position["storageId"], "Choose actual distinct instance/storage controls.");
                if (position["domainId"]?.Type == JTokenType.Null) bindings.SelectedIndex = -1; else { SelectValue(bindings, (string)position["domainId"]); ProjectWire.Need(Selected(bindings) == (string)position["domainId"] && (string)Data(bindings)["clockId"] == (string)position["clockId"], "Choose the actual sample domain/root binding."); }
                history.SelectedIndex = -1; if ((int?)Frame()?["frameOrdinal"] != (int?)position["frameOrdinal"]) SelectValue(history, (string)position["frameOrdinal"]);
                var frame = Frame(); ProjectWire.Need(frame != null && (int)frame["frameOrdinal"] == (int)position["frameOrdinal"] && (string)frame["timeFs"] == (string)position["timeFs"] && (string)frame["phase"] == (string)position["phase"] && (int)frame["delta"] == (int)position["delta"] && ((JArray)frame["sampleAddresses"]).OfType<JObject>().Any(a => (string)a["storageId"] == Selected(signals) && (int)a["sampleOrdinal"] == (int)position["sampleOrdinal"]), "Choose the exact actual frame/sample control address."); await SelectAsync();
            }
            else if (operation == "window") { await factory.SwitchToMainThreadAsync(); fromFrame.Text = (string)argument?["fromFrame"] ?? "0"; await WindowAsync(); }
            else await ExecuteAsync(operation, argument);
            await factory.SwitchToMainThreadAsync();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); ProjectWire.Need(IsLoaded && IsVisible, "The actual WPF composition view must be visible for UI readback.");
            using (var digest = System.Security.Cryptography.SHA256.Create())
            {
                string hash = string.Concat(digest.ComputeHash(ProjectWire.Utf8.GetBytes(display.Text)).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
                return new JObject { ["actualControl"] = "WpfR2Control", ["isVisible"] = IsVisible, ["width"] = RenderSize.Width, ["height"] = RenderSize.Height, ["statusText"] = status.Text, ["bankText"] = bankText.Text, ["valueText"] = valueText.Text, ["domainChoices"] = new JArray(domains.Items.OfType<ComboBoxItem>().Select(x => x.Content.ToString())), ["clockChoices"] = new JArray(clocks.Items.OfType<ComboBoxItem>().Select(x => x.Content.ToString())), ["displaySha256"] = hash, ["displayUtf16Length"] = display.Text.Length,
                    ["displayExcerpt"] = display.Text.Substring(0, Math.Min(2048, display.Text.Length)), ["domainId"] = Selected(domains), ["clockId"] = Selected(clocks), ["instanceId"] = Selected(instances), ["storageId"] = Selected(signals), ["state"] = state?.DeepClone() };
            }
        }
        private async Task StopAsync()
        {
            await factory.SwitchToMainThreadAsync();
            if (stopping != null) { await stopping; return; }
            var task = StopOwnedAsync(); stopping = task;
            try { await task; }
            finally { if (ReferenceEquals(stopping, task)) stopping = null; }
        }
        private async Task StopOwnedAsync()
        {
            await factory.SwitchToMainThreadAsync(); var owner = bridgeOwner; if (owner == null) return; var began = Stopwatch.StartNew();
            lock (owner.Gate) owner.Closing = true;
            Exception closeFailure; lock (owner.Gate) closeFailure = owner.ReaderFailure != null && !owner.ExpectedCloseEof ? owner.ReaderFailure : null;
            InvalidateBank(owner, "composition owner cleanup is pending; no current paused bank is available.", true); StopCheckpoint(owner, "close-entered", ref closeFailure);
            try
            {
                if (watcher != null) { watcher.Dispose(); watcher = null; } if (documentEvents != null) { documentEvents.DocumentSaved -= Saved; documentEvents = null; } if (editorEvents != null) { editorEvents.LineChanged -= Changed; editorEvents = null; } if (solutionEvents != null) { solutionEvents.BeforeClosing -= Closing; solutionEvents = null; }
                if (debuggerEvents != null) { debuggerEvents.OnEnterBreakMode -= DebugBreak; debuggerEvents.OnEnterRunMode -= DebugRun; debuggerEvents.OnEnterDesignMode -= DebugRun; debuggerEvents = null; }
            }
            catch (Exception error) { if (closeFailure == null) closeFailure = error; }
            try { if (!owner.Process.HasExited) await SendOwnedAsync(owner, "close", null, Math.Max(1, Math.Min(4500, 5000 - (int)began.ElapsedMilliseconds))); }
            catch (Exception error) { if (closeFailure == null) closeFailure = error; }
            finally
            {
                try
                {
                    var inputClose = CloseInput(owner); StopCheckpoint(owner, "stdin-close-requested", ref closeFailure);
                    ProjectWire.Need(await Task.WhenAny(inputClose, Task.Delay(Math.Max(1, 5000 - (int)began.ElapsedMilliseconds))) == inputClose, "composition stdin closure is unconfirmed within the owning-stop budget.");
                    await inputClose; StopCheckpoint(owner, "stdin-closed", ref closeFailure);
                }
                catch (Exception error) { if (closeFailure == null) closeFailure = error; }
            }
            try
            {
                bool exited = await Task.Run(() => owner.Process.WaitForExit(Math.Max(1, 5000 - (int)began.ElapsedMilliseconds)));
                ProjectWire.Need(exited, "composition stop unconfirmed; the owning process remains recorded."); owner.ObservedExitCode = owner.Process.ExitCode; StopCheckpoint(owner, "process-exit-observed", ref closeFailure);
                var streams = Task.WhenAll(reading, diagnostics); ProjectWire.Need(await Task.WhenAny(streams, Task.Delay(Math.Max(1, 5000 - (int)began.ElapsedMilliseconds))) == streams, "composition stream closure unconfirmed within five seconds."); await streams;
                var editors = owner.EditorCallbacks.DrainAsync(); ProjectWire.Need(await Task.WhenAny(editors, Task.Delay(Math.Max(1, 5000 - (int)began.ElapsedMilliseconds))) == editors, "composition editor callback cleanup is unconfirmed within five seconds."); await editors;
                lock (owner.Gate) { if (closeFailure == null && owner.ReaderFailure != null && !owner.ExpectedCloseEof) closeFailure = owner.ReaderFailure; }
                Task sends; lock (owner.Gate) sends = owner.ActiveSends == 0 ? Task.CompletedTask : owner.SendsDrained.Task;
                ProjectWire.Need(await Task.WhenAny(sends, Task.Delay(Math.Max(1, 5000 - (int)began.ElapsedMilliseconds))) == sends, "composition pending send cleanup is unconfirmed within five seconds."); await sends;
                StopCheckpoint(owner, closeFailure == null ? "exit-and-streams-observed" : "close-request-failed-after-exit", ref closeFailure, true);
                ProjectWire.Need(owner.Process.ExitCode == 0 && began.ElapsedMilliseconds < 5000, "composition stop did not confirm successful process and stream exit within five seconds; the owner remains recorded.");
            }
            catch (Exception error) { if (closeFailure == null) closeFailure = error; StopCheckpoint(owner, "close-unconfirmed", ref closeFailure, true); throw; }
            owner.Lifecycle.Dispose(); owner.Process.Dispose(); bridge = null; bridgeOwner = null; state = null; display.Clear(); bankText.Text = "No paused native bank."; valueText.Text = ""; status.Text = "composition panel owner closed; a DAP-owned view detaches without stopping its separate debugger owner.";
            if (closeFailure != null) throw new InvalidOperationException("composition process and stream exit were observed, but the close request failed; inspect the preserved receipt.", closeFailure);
        }
        public void Dispose() { if (disposed) return; launchCancellation?.Cancel(); var task = factory.RunAsync(async () => { try { await StopAsync(); } finally { disposed = true; } }); }
    }
}
