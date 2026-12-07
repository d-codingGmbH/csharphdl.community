using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;

namespace Chdl.VisualStudio
{
    [Guid("b04cf98d-c032-4b53-a380-16c603494c29")]
    public sealed class WorkflowWindow : ToolWindowPane
    {
        internal WorkflowControl Control { get; private set; }
        public WorkflowWindow() : base(null) { Caption = "C# HDL Hardware Workflow"; }
        protected override void Initialize()
        {
            base.Initialize(); var package = (AsyncPackage)Package;
            Control = new WorkflowControl(package.JoinableTaskFactory, () => package); Content = Control;
        }
        protected override void Dispose(bool disposing)
        { if (disposing && Control != null) Control.Dispose(); base.Dispose(disposing); }
    }

    // Native editor and UI adapter only. The same controller used by VS Code
    // owns the shared workflow; the registered .NET service owns tool execution.
    internal sealed class WorkflowControl : UserControl, IDisposable
    {
        private static readonly string[] Sources = "bcefgkprtu".Select(c => "h/" + c + ".cs").ToArray();
        private readonly JoinableTaskFactory factory;
        private readonly Func<IServiceProvider> services;
        private readonly TextBlock display = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) };
        private readonly TextBox evidence = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 11, MaxHeight = 240, BorderThickness = new Thickness(0) };
        private readonly Dictionary<string, TaskCompletionSource<JsonElement>> pending = new Dictionary<string, TaskCompletionSource<JsonElement>>(StringComparer.Ordinal);
        private readonly HashSet<Task> writes = new HashSet<Task>();
        private readonly SemaphoreSlim writing = new SemaphoreSlim(1, 1), actions = new SemaphoreSlim(1, 1);
        private Process bridge;
        private string workspace;
        private int sequence, diagnosticBytes;
        private bool disposed;
        private bool closeRequested, retirementReplyConfirmed;
        private Exception shutdownFailure;
        private JsonElement? retainedWorkflowState;
        private Exception readerFailure, writerFailure;
        private bool replyEofObserved, diagnosticsEofObserved;
        private CancellationTokenSource stopWriting;
        private SourceWatcher watcher;
        private EnvDTE.DocumentEvents documentEvents;
        private EnvDTE.TextEditorEvents editorEvents;
        private EnvDTE.SolutionEvents solutionEvents;
        private JoinableTask reader, diagnostics, stopping;
        internal WorkflowControl(JoinableTaskFactory factory, Func<IServiceProvider> services)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); this.factory = factory; this.services = services;
            WorkspaceStyles.Apply(this); WorkspaceStyles.Apply(evidence);
            var panel = new DockPanel(); var commands = WorkspaceStyles.Toolbar();
            Add(commands, "Open registered workflow", KnownMonikers.OpenFolder, "open");
            Add(commands, "Evaluate saved sources", KnownMonikers.Refresh, "evaluate");
            commands.Items.Add(new Separator());
            Add(commands, "Run assertion", KnownMonikers.Run, "test");
            Add(commands, "Inspect assertion in source", KnownMonikers.GoToSourceCode, "inspect");
            Add(commands, "Export HDL", KnownMonikers.Save, "export");
            var more = WorkspaceStyles.Icon("More workflow actions", KnownMonikers.Ellipsis);
            var menu = new ContextMenu(); menu.SetResourceReference(StyleProperty, VsResourceKeys.ContextMenuStyleKey);
            foreach (var pair in new[] { new[] { "Repair example UART depth…", "repair" }, new[] { "Run intentionally failing example assertion", "failingTest" },
                new[] { "Plan complete build", "plan" }, new[] { "Run complete build", "build" }, new[] { "Close workflow", "close" } })
            {
                string action = pair[1]; var item = new MenuItem { Header = pair[0] };
                item.Click += (sender, args) => Run(action); menu.Items.Add(item);
            }
            more.Click += (sender, args) => { menu.PlacementTarget = more; menu.IsOpen = true; }; commands.Items.Add(more);
            commands.Items.Add(new Separator()); Add(commands, "Cancel running work", KnownMonikers.Stop, "cancel");
            var diagnostics = new Expander { Header = "Workflow diagnostics", Content = evidence, Margin = new Thickness(8, 0, 8, 6) };
            DockPanel.SetDock(commands, Dock.Top); panel.Children.Add(commands);
            DockPanel.SetDock(diagnostics, Dock.Bottom); panel.Children.Add(diagnostics);
            panel.Children.Add(new ScrollViewer { Content = display, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); Content = panel;
            display.Text = "Open the registered hardware project, then choose Open workflow. Evaluate saved sources before running an assertion.";
        }
        private void Add(ToolBar toolbar, string label, ImageMoniker moniker, string action)
        { var button = WorkspaceStyles.Icon(label, moniker); button.Click += (sender, args) => Run(action); toolbar.Items.Add(button); }
        private void Run(string action)
        {
            var task = factory.RunAsync(async () =>
            {
                try { await ExecuteAsync(action); }
                catch (Exception error) { await factory.SwitchToMainThreadAsync(); display.Text = FailureText(error); }
            });
        }
        private string FailureText(Exception error)
        {
            evidence.Text = error.ToString() + (retainedWorkflowState.HasValue ? "\nRetained original workflow evidence:\n" + retainedWorkflowState.Value.GetRawText() : "");
            return error.Message + (error.Data.Contains("transportCloseObserved") ? " Local workflow transport closed; the original worker disposition remains unconfirmed." : "");
        }
        private void Present(string operation, JsonElement value)
        {
            evidence.Text = value.GetRawText();
            switch (operation)
            {
                case "open": display.Text = "Workflow connected.\nEvaluate saved sources to inspect the current project."; break;
                case "evaluate": display.Text = "Saved sources evaluated.\nRun an assertion, inspect its source or export HDL."; break;
                case "repair": display.Text = "Example UART depth repaired and saved sources evaluated."; break;
                case "test": case "failingTest":
                    JsonElement result, outcome, caseId;
                    display.Text = value.TryGetProperty("result", out result) && result.TryGetProperty("outcome", out outcome) && result.TryGetProperty("caseId", out caseId)
                        ? (outcome.GetString() == "Passed" ? "Assertion passed" : "Assertion failed") + " · " + caseId.GetString() + "\nChoose Inspect assertion in source to open its captured occurrence."
                        : "Assertion result is available in workflow diagnostics."; break;
                case "inspect": display.Text = "Opened the captured assertion occurrence in the source editor."; break;
                case "export": display.Text = "HDL export completed.\nThe retained export manifest is available in workflow diagnostics."; break;
                case "plan": display.Text = "Build plan prepared.\nChoose Run complete build to execute it explicitly."; break;
                case "build": display.Text = "Registered hardware build verified.\nThe build report and original manifests are available in workflow diagnostics."; break;
                case "cancel": display.Text = "Cancellation completed. The workflow confirmed its execution stop."; break;
                default: display.Text = "Workflow result available. Expand workflow diagnostics for the original response."; break;
            }
        }
        private EnvDTE80.DTE2 Dte()
        { ThreadHelper.ThrowIfNotOnUIThread(); var value = services().GetService(typeof(SDTE)) as EnvDTE80.DTE2; ProjectWire.Need(value != null, "The native editor is unavailable."); return value; }
        private string FileFor(string relative)
        {
            ProjectWire.Need(Sources.Contains(relative) || relative == "R1Workflow.csproj", "Unknown project source.");
            return ProjectFiles.Physical(Path.Combine(workspace, relative));
        }
        private static string HostExecutableHash(string path)
        {
            path = ProjectFiles.Physical(path);
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = System.Security.Cryptography.SHA256.Create())
            {
                long bytes = input.Length;
                ProjectWire.Need(bytes > 0 && bytes <= 134217728, "The registered host executable exceeds128MiB.");
                byte[] result = hash.ComputeHash(input);
                ProjectWire.Need(input.Length == bytes && new FileInfo(path).Length == bytes, "The registered host executable changed while hashing.");
                return string.Concat(result.Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
            }
        }
        private bool Dirty()
        {
            ThreadHelper.ThrowIfNotOnUIThread(); int count = 0;
            foreach (EnvDTE.Document document in Dte().Documents)
            {
                ProjectWire.Need(++count <= 2048, "The native document inventory exceeds its bound.");
                string fullName = document.FullName;
                if (!document.Saved && (Sources.Select(FileFor).Contains(fullName, StringComparer.OrdinalIgnoreCase) ||
                    string.Equals(fullName, FileFor("R1Workflow.csproj"), StringComparison.OrdinalIgnoreCase))) return true;
            }
            foreach (EnvDTE.Project project in Dte().Solution.Projects)
                if (string.Equals(project.FullName, FileFor("R1Workflow.csproj"), StringComparison.OrdinalIgnoreCase) && !project.Saved) return true;
            return false;
        }
        private async Task StartAsync()
        {
            await factory.SwitchToMainThreadAsync(); ProjectWire.Need(bridge == null, "Close the existing workflow first.");
            ProjectWire.Need(shutdownFailure == null, "The previous workflow retirement is unconfirmed; retain its original owner evidence before selecting a replacement.");
            retainedWorkflowState = null;
            stopping = null; closeRequested = retirementReplyConfirmed = false; readerFailure = writerFailure = null;
            replyEofObserved = diagnosticsEofObserved = false;
            string configuration = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M29_REGISTRATION"));
            using (var doc = ProjectWire.Parse(ProjectFiles.Read(configuration, 65536), 65536))
            {
                var data = doc.RootElement;
                workspace = ProjectFiles.Physical(ProjectWire.Text(data, "workspace"));
                string node = ProjectFiles.Physical(ProjectWire.Text(data, "nodePath")), adapter = ProjectFiles.Physical(ProjectWire.Text(data, "adapterPath"));
                string registration = ProjectFiles.Physical(ProjectWire.Text(data, "registrationPath"));
                ProjectWire.Need(HostExecutableHash(node) == ProjectWire.Text(data, "nodeSha256") && ProjectFiles.Hash(adapter) == ProjectWire.Text(data, "adapterSha256"), "The registered native workflow adapter changed.");
                bool loaded = false; foreach (EnvDTE.Project project in Dte().Solution.Projects)
                    if (string.Equals(project.FullName, FileFor("R1Workflow.csproj"), StringComparison.OrdinalIgnoreCase)) loaded = true;
                ProjectWire.Need(loaded, "Load the registered hardware workflow project before opening its workflow.");
                bridge = new Process { StartInfo = new ProcessStartInfo(node, "\"" + adapter + "\" --registration \"" + registration + "\"")
                    { WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true } };
                ProjectWire.Need(bridge.Start(), "The registered workflow adapter could not start.");
            }
            stopWriting = new CancellationTokenSource(); var owned = bridge;
            reader = factory.RunAsync(() => ReadAsync(owned)); diagnostics = factory.RunAsync(() => DrainAsync(owned));
            documentEvents = Dte().Events.DocumentEvents; documentEvents.DocumentSaved += Saved;
            editorEvents = Dte().Events.TextEditorEvents; editorEvents.LineChanged += Changed;
            solutionEvents = Dte().Events.SolutionEvents; solutionEvents.BeforeClosing += SolutionClosing;
            watcher = new SourceWatcher(factory, Sources.Select(FileFor).Concat(new[] { FileFor("R1Workflow.csproj") }), () => Retire("saved"));
        }
        private void Saved(EnvDTE.Document document) { ThreadHelper.ThrowIfNotOnUIThread(); string fullName = document.FullName; if (workspace != null && (Sources.Select(FileFor).Contains(fullName, StringComparer.OrdinalIgnoreCase) || string.Equals(fullName, FileFor("R1Workflow.csproj"), StringComparison.OrdinalIgnoreCase))) Retire("saved"); }
        private void Changed(EnvDTE.TextPoint start, EnvDTE.TextPoint end, int hint) { ThreadHelper.ThrowIfNotOnUIThread(); if (bridge != null && Dirty()) Retire("dirty"); }
        private void SolutionClosing() { ThreadHelper.ThrowIfNotOnUIThread(); var task = factory.RunAsync(StopAsync); }
        private void Retire(string reason)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); if (bridge == null || disposed) return;
            display.Text = "Sources changed. Evaluate saved sources before using a current result.";
            var task = factory.RunAsync(async () => { try { await SendAsync("retire", new { reason }); } catch { await factory.SwitchToMainThreadAsync(); display.Text = "Workflow retirement could not be confirmed. Close the workflow."; } });
        }
        internal async Task<JsonElement> ExecuteAsync(string operation)
        {
            if (operation == "close") { await StopAsync(); return JsonSerializer.SerializeToElement(new { closed = true }); }
            if (operation == "cancel") { var canceled = await SendAsync("cancel", null); await factory.SwitchToMainThreadAsync(); Present(operation, canceled); return canceled; }
            await actions.WaitAsync();
            try
            {
                if (operation == "open") await StartAsync();
                JsonElement value = await SendAsync(operation, null); await factory.SwitchToMainThreadAsync();
                Present(operation, value); return value;
            }
            finally { actions.Release(); }
        }
        private async Task<JsonElement> SendAsync(string operation, object argument)
        {
            ProjectWire.Need(bridge != null && !bridge.HasExited, "Open the registered workflow first.");
            string id = "native/" + Interlocked.Increment(ref sequence);
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pending) { ProjectWire.Need(pending.Count < 8, "The native workflow request bound was reached."); pending.Add(id, completion); }
            int maximum = operation == "build" ? 1230000 : 90000;
            var action = SendCoreAsync(new { kind = "command", id, operation, argument }, completion.Task);
            var observation = action.ContinueWith(t => { var observed = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            try
            {
                if (await Task.WhenAny(action, Task.Delay(maximum)) != action) throw new TimeoutException("The native workflow operation exceeded its bound; execution stop remains unconfirmed.");
                return await action;
            }
            catch { lock (pending) pending.Remove(id); throw; }
        }
        private async Task<JsonElement> SendCoreAsync(object value, Task<JsonElement> completion)
        { await WriteAsync(value); return await completion; }
        private Task WriteAsync(object value)
        {
            byte[] bytes = ProjectWire.Utf8.GetBytes(JsonSerializer.Serialize(value) + "\n"); ProjectWire.Need(bytes.Length <= 262145, "Native workflow input limit.");
            var owned = bridge; ProjectWire.Need(owned != null, "The workflow transport is closed.");
            var task = WriteCoreAsync(owned, bytes, stopWriting.Token);
            lock (writes) writes.Add(task);
            var observation = task.ContinueWith(t => { lock (writes) writes.Remove(t); var observed = t.Exception; }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
        private async Task WriteCoreAsync(Process owned, byte[] bytes, CancellationToken token)
        {
            bool entered = false;
            try
            {
                await writing.WaitAsync(token); entered = true;
                ProjectWire.Need(ReferenceEquals(bridge, owned), "The queued workflow write belongs to a retired transport.");
                await owned.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length, token); await owned.StandardInput.BaseStream.FlushAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { if (writerFailure == null) writerFailure = error; throw; }
            finally { if (entered) writing.Release(); }
        }
        private async Task ReadAsync(Process owned)
        {
            try
            {
                var input = new Chdl.VisualStudio.Transport.BoundedPipeReader(owned.StandardOutput.BaseStream); string line;
                while ((line = await input.ReadAsync()) != null)
                {
                    using (var doc = ProjectWire.Parse(ProjectWire.Utf8.GetBytes(line), 262144))
                    {
                        var value = doc.RootElement; string kind = ProjectWire.Text(value, "kind"), id = ProjectWire.Text(value, "id");
                        if (kind == "editor")
                        {
                            object reply = null, error = null;
                            try { reply = await EditorAsync(ProjectWire.Text(value, "method"), value.GetProperty("argument")); }
                            catch (Exception) { error = new { code = "NativeEditorRefused", message = "Save and evaluate the registered current source before this editor operation." }; }
                            await WriteAsync(new { kind = "editorReply", id, data = reply, error });
                        }
                        else
                        {
                            ProjectWire.Need(kind == "reply", "Unknown native workflow response."); TaskCompletionSource<JsonElement> held;
                            lock (pending) { ProjectWire.Need(pending.TryGetValue(id, out held), "Foreign native workflow response."); pending.Remove(id); }
                            try
                            {
                                if (ProjectWire.Text(value, "outcome") == "Succeeded") held.TrySetResult(value.GetProperty("data").Clone());
                                else
                                {
                                    var error = new InvalidOperationException(ProjectWire.Text(value.GetProperty("error"), "code") + ": " + ProjectWire.Text(value.GetProperty("error"), "message"));
                                    JsonElement state;
                                    if (value.TryGetProperty("workflowState", out state))
                                    {
                                        ProjectWire.Need(state.ValueKind == JsonValueKind.Object, "The retained workflow evidence is invalid.");
                                        var retained = state.Clone(); await factory.SwitchToMainThreadAsync(); retainedWorkflowState = retained;
                                        error.Data["workflowState"] = retained.GetRawText();
                                    }
                                    held.TrySetException(error);
                                }
                            }
                            catch (Exception error) { held.TrySetException(error); throw; }
                        }
                    }
                }
                replyEofObserved = true;
                if (!closeRequested && shutdownFailure == null) shutdownFailure = new IOException("The workflow adapter closed before worker retirement was confirmed.");
                lock (pending) { foreach (var held in pending.Values) held.TrySetException(new IOException("The workflow adapter closed its reply stream.")); pending.Clear(); }
            }
            catch (Exception error) { readerFailure = error; lock (pending) { foreach (var held in pending.Values) held.TrySetException(error); pending.Clear(); } }
        }
        private async Task<object> EditorAsync(string method, JsonElement argument)
        {
            await factory.SwitchToMainThreadAsync(); ProjectWire.Need(!disposed, "The native editor closed.");
            if (method == "readSources") return new { dirty = Dirty(), projectHash = ProjectFiles.Hash(FileFor("R1Workflow.csproj")),
                sources = Sources.Select(p => new { path = p, sha256 = ProjectFiles.Hash(FileFor(p)), text = ProjectWire.Utf8.GetString(ProjectFiles.Read(FileFor(p), 65536)) }).ToArray() };
            string relative = ProjectWire.Text(argument, "path"), file = FileFor(relative); ProjectWire.Need(!Dirty(), "Save the workflow sources first.");
            string original = ProjectWire.Utf8.GetString(ProjectFiles.Read(file, 65536));
            ProjectWire.Need(ProjectFiles.Hash(file) == ProjectWire.Text(argument, "sourceHash"), "The current source changed.");
            var window = Dte().ItemOperations.OpenFile(file, EnvDTE.Constants.vsViewKindCode); window.Activate();
            var document = Dte().ActiveDocument; var text = document.Object("TextDocument") as EnvDTE.TextDocument;
            ProjectWire.Need(text != null && text.StartPoint.CreateEditPoint().GetText(text.EndPoint) == original, "The real editor differs from the saved source.");
            if (method == "repair")
            {
                string from = ProjectWire.Text(argument, "from"), to = ProjectWire.Text(argument, "to"); int offset = original.IndexOf(from, StringComparison.Ordinal);
                ProjectWire.Need(offset >= 0 && original.IndexOf(from, offset + 1, StringComparison.Ordinal) < 0 && from == "[MemoryDepth(4)]" && to == "[MemoryDepth(217)]", "The declared source repair differs.");
                var point = text.StartPoint.CreateEditPoint(); point.MoveToAbsoluteOffset(offset + 1); point.ReplaceText(from.Length, to, 0); document.Save();
                ProjectWire.Need(ProjectWire.Utf8.GetString(ProjectFiles.Read(file, 65536)) == original.Replace(from, to), "The actual editor did not save the exact repair."); return new { saved = document.Saved };
            }
            ProjectWire.Need(method == "navigate", "Unknown native editor operation."); int start = argument.GetProperty("start").GetInt32(), length = argument.GetProperty("length").GetInt32();
            ProjectWire.Need(start >= 0 && length > 0 && start + length <= original.Length, "The source selection exceeds its bound.");
            var selection = text.Selection; selection.MoveToAbsoluteOffset(start + 1, false); selection.MoveToAbsoluteOffset(start + length + 1, true);
            int observed = Math.Min(selection.AnchorPoint.AbsoluteCharOffset, selection.ActivePoint.AbsoluteCharOffset) - 1;
            return new { path = relative, sourceHash = ProjectFiles.Hash(file), start = observed,
                length = Math.Abs(selection.AnchorPoint.AbsoluteCharOffset - selection.ActivePoint.AbsoluteCharOffset), selectedText = selection.Text, dirty = !document.Saved };
        }
        private async Task DrainAsync(Process owned)
        { var buffer = new byte[4096]; int read; while ((read = await owned.StandardError.BaseStream.ReadAsync(buffer, 0, buffer.Length)) != 0) { diagnosticBytes += read; ProjectWire.Need(diagnosticBytes <= 1048576, "Native workflow diagnostic limit."); } diagnosticsEofObserved = true; }
        private async Task StopAsync()
        {
            await factory.SwitchToMainThreadAsync();
            if (stopping == null) stopping = factory.RunAsync(StopCoreAsync);
            var attempt = stopping;
            try { await attempt.JoinAsync(); }
            catch { await factory.SwitchToMainThreadAsync(); if (stopping == attempt) stopping = null; throw; }
        }
        private async Task StopCoreAsync()
        {
            await factory.SwitchToMainThreadAsync();
            if (bridge == null) { if (shutdownFailure != null) ExceptionDispatchInfo.Capture(shutdownFailure).Throw(); return; }
            var owned = bridge;
            if (watcher != null) { watcher.Dispose(); watcher = null; }
            if (documentEvents != null) { documentEvents.DocumentSaved -= Saved; documentEvents = null; }
            if (editorEvents != null) { editorEvents.LineChanged -= Changed; editorEvents = null; }
            if (solutionEvents != null) { solutionEvents.BeforeClosing -= SolutionClosing; solutionEvents = null; }
            try
            {
                bool canRequest = !closeRequested && !owned.HasExited && !replyEofObserved && readerFailure == null;
                closeRequested = true;
                if (readerFailure != null && shutdownFailure == null) shutdownFailure = readerFailure;
                if (canRequest) { await SendAsync("close", null); retirementReplyConfirmed = true; }
                if (!retirementReplyConfirmed && shutdownFailure == null) shutdownFailure = new IOException("The original workflow owner has no confirmed retirement reply.");
            }
            catch (Exception error) { if (shutdownFailure == null) shutdownFailure = error; }
            finally
            {
                stopWriting.Cancel();
                try { owned.StandardInput.Close(); }
                catch (Exception error) { if (!owned.HasExited && shutdownFailure == null) shutdownFailure = error; }
            }
            var closing = Stopwatch.StartNew(); bool exited = false, joined = false; Exception cleanupFailure = null;
            try
            {
                var exit = Task.Run(() => owned.WaitForExit(35000)); ProjectWire.Need(await exit, "The owned workflow adapter exit is unconfirmed."); exited = true;
                Task[] queued; lock (writes) queued = writes.ToArray();
                var streamsAndWrites = Task.WhenAll(new[] { reader.JoinAsync(), diagnostics.JoinAsync() }.Concat(queued));
                int remaining = Math.Max(0, 35000 - (int)closing.ElapsedMilliseconds);
                ProjectWire.Need(streamsAndWrites.IsCompleted || await Task.WhenAny(streamsAndWrites, Task.Delay(remaining)) == streamsAndWrites, "The owned workflow adapter streams or writes are unconfirmed."); joined = true;
                try { await streamsAndWrites; }
                catch (OperationCanceledException) when (stopWriting.IsCancellationRequested && readerFailure == null && writerFailure == null && replyEofObserved && diagnosticsEofObserved) { }
                if (readerFailure != null) ExceptionDispatchInfo.Capture(readerFailure).Throw();
                if (writerFailure != null) ExceptionDispatchInfo.Capture(writerFailure).Throw();
                ProjectWire.Need(replyEofObserved && diagnosticsEofObserved, "The workflow readers did not observe complete EOF.");
            }
            catch (Exception error) { cleanupFailure = error; }
            await factory.SwitchToMainThreadAsync(); ProjectWire.Need(ReferenceEquals(bridge, owned), "The closing workflow owner changed.");
            if (exited && joined)
            {
                int code = owned.ExitCode; owned.Dispose(); bridge = null; stopWriting.Dispose();
                display.Text = "Workflow transport closed; adapter exit code " + code + ". Remote absence requires its independent operator observation.";
                if (code != 0 && shutdownFailure == null) shutdownFailure = new IOException("The workflow adapter exited unsuccessfully; the original worker disposition remains unconfirmed.");
                if (shutdownFailure == null && cleanupFailure != null) shutdownFailure = cleanupFailure;
                if (shutdownFailure != null)
                {
                    shutdownFailure.Data["transportCloseObserved"] = true; shutdownFailure.Data["adapterExitCode"] = code;
                    shutdownFailure.Data["replyEofObserved"] = replyEofObserved; shutdownFailure.Data["diagnosticsEofObserved"] = diagnosticsEofObserved;
                }
            }
            if (shutdownFailure != null)
            {
                if (retainedWorkflowState.HasValue) shutdownFailure.Data["workflowState"] = retainedWorkflowState.Value.GetRawText();
                if (cleanupFailure != null) shutdownFailure.Data["transportCleanupFailure"] = cleanupFailure.Message;
                ExceptionDispatchInfo.Capture(shutdownFailure).Throw();
            }
            if (cleanupFailure != null) ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
        public void Dispose() { if (disposed) return; var task = factory.RunAsync(async () => { try { await StopAsync(); } finally { disposed = true; } }); }
    }
}
