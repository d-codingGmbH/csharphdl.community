using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
    [Guid("13146b6f-fdb8-47b5-b137-82e9a7f00308")]
    public sealed class HardwareWindow : ToolWindowPane
    {
        public HardwareWindow() : base(null) { Caption = "C# HDL Native Simulation"; Content = new HardwareControl(() => ((AsyncPackage)Package).JoinableTaskFactory, () => (IServiceProvider)Package); }
        internal HardwareControl Control { get { return (HardwareControl)Content; } }
    }
    internal sealed class HardwareControl : UserControl
    {
        private readonly Func<JoinableTaskFactory> factory;
        private readonly Func<IServiceProvider> services;
        private readonly TextBlock status = new TextBlock { Text = "Launch the saved current hardware project, then inspect its native boundary.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) };
        private readonly TextBox state = new TextBox { IsReadOnly = true, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
        private readonly ComboBox kind = new ComboBox(), phase = new ComboBox(), edge = new ComboBox(), signals = new ComboBox();
        private readonly TextBox delta = new TextBox { Text = "1", Width = 50 }, time = new TextBox { Text = "3", Width = 90 }, bits = new TextBox { Text = "0", Width = 90 };
        private JObject description;
        private bool busy;
        private readonly DispatcherTimer monitor = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        private string retiring;
        private string boundContext;
        private readonly Dictionary<string, Tuple<string, JObject>> breakpoints = new Dictionary<string, Tuple<string, JObject>>();
        internal HardwareControl(Func<JoinableTaskFactory> factory, Func<IServiceProvider> services)
        {
            this.factory = factory; this.services = services;
            var layout = new DockPanel(); var controls = new StackPanel(); var bar = new WrapPanel();
            Button(bar, "Launch current hardware", async () => { await factory().SwitchToMainThreadAsync(); HardwareDebug.Launch(services()); });
            Button(bar, "Inspect native boundary", async () => { await factory().SwitchToMainThreadAsync(); await SendAsync("chdlInspect", new JObject()); });
            Button(bar, "Stop simulation debugging", StopAsync, true); controls.Children.Add(bar);
            Button(bar, "Continue to verified hardware breakpoint", ContinueAsync);
            var stepping = new WrapPanel(); Add(stepping, "Step", kind, new[] { "observation", "phase", "delta", "clock", "domain" });
            Add(stepping, "Phase", phase, new[] { "PreCommit", "Evaluate", "Commit", "Propagate", "Settled", "IntakeSettle" });
            stepping.Children.Add(new TextBlock { Text = "Delta", Margin = new Thickness(4) }); stepping.Children.Add(delta);
            Add(stepping, "Edge", edge, new[] { "rising", "falling", "either" }); Button(stepping, "Step selected hardware boundary", async () => { await factory().SwitchToMainThreadAsync(); await StepAsync(Selector()); }); controls.Children.Add(stepping);
            var binding = new WrapPanel(); binding.Children.Add(new TextBlock { Text = "Concrete signal", Margin = new Thickness(4) }); binding.Children.Add(signals);
            binding.Children.Add(new TextBlock { Text = "Exact time fs", Margin = new Thickness(4) }); binding.Children.Add(time);
            binding.Children.Add(new TextBlock { Text = "Read-only raw equality", Margin = new Thickness(4) }); binding.Children.Add(bits);
            Button(binding, "Bind exact instance breakpoint", BreakpointAsync); controls.Children.Add(binding);
            controls.Children.Add(status); DockPanel.SetDock(controls, Dock.Top); layout.Children.Add(controls); layout.Children.Add(state); Content = layout;
            monitor.Tick += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread(); var route = HardwareProtocol.Active;
                if (boundContext != null && (route == null || route.Identity != boundContext)) { state.Clear(); description = null; signals.Items.Clear(); breakpoints.Clear(); boundContext = null; }
                if (HardwareDebug.Guard?.StopFailure != null) status.Text = "The owning hardware stop is unconfirmed: " + HardwareDebug.Guard.StopFailure;
                if (route == null || route.Identity == retiring || HardwareDebug.Guard == null || HardwareDebug.Guard.Current()) return;
                retiring = route.Identity; state.Clear(); description = null; signals.Items.Clear(); status.Text = "The hardware source or compiled configuration changed. Retiring the owning debug context.";
                if (HardwareDebug.Guard.StopFailure != null) status.Text = "The owning hardware stop is unconfirmed: " + HardwareDebug.Guard.StopFailure;
            };
            Loaded += (s, e) => monitor.Start(); Unloaded += (s, e) => monitor.Stop();
        }
        private static void Add(Panel panel, string label, ComboBox combo, string[] values)
        { panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(4) }); foreach (var value in values) combo.Items.Add(value); combo.SelectedIndex = 0; panel.Children.Add(combo); }
        private void Button(Panel panel, string text, Func<Task> action, bool whileBusy = false)
        {
            var button = new Button { Content = text, Margin = new Thickness(3) }; panel.Children.Add(button);
            button.Click += (s, e) => { var work = factory().RunAsync(async () => { if (busy && !whileBusy) return; if (!whileBusy) busy = true; try { await action(); } catch (Exception error) { status.Text = error.Message; } finally { if (!whileBusy) busy = false; } }); var observed = work.Task.ContinueWith(t => { var error = t.Exception; }, System.Threading.CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); };
        }
        private JObject Selector()
        {
            ThreadHelper.ThrowIfNotOnUIThread(); string selected = (string)kind.SelectedItem;
            int index; ProjectWire.Need(int.TryParse(delta.Text, out index) && index >= 1 && index <= 64, "Select delta1 through64.");
            return new JObject { ["kind"] = selected, ["phase"] = selected == "phase" || selected == "delta" ? (JToken)(string)phase.SelectedItem : JValue.CreateNull(),
                ["delta"] = selected == "delta" ? (JToken)index : JValue.CreateNull(), ["edge"] = selected == "clock" || selected == "domain" ? (JToken)(string)edge.SelectedItem : JValue.CreateNull() };
        }
        private async Task<JObject> StepAsync(JObject selector) { await factory().SwitchToMainThreadAsync(); return await SendAsync("chdlStep", new JObject { ["selector"] = selector }); }
        private async Task<JObject> SendAsync(string command, JObject arguments)
        {
            await factory().SwitchToMainThreadAsync();
            ProjectWire.Need(HardwareDebug.Guard != null && HardwareDebug.Guard.Current(), "The current hardware editor or compiled configuration is stale. Stop and reconnect after restoring it.");
            var route = HardwareProtocol.Active; ProjectWire.Need(route != null, "Launch this hardware debug context first.");
            var result = await route.RequestAsync(command, arguments); await factory().SwitchToMainThreadAsync();
            ProjectWire.Need(HardwareDebug.Guard.Current() && ReferenceEquals(HardwareProtocol.Active, route), "The hardware source or owning context changed during the request.");
            var current = result["chdl"] as JObject;
            if (current?["description"] is JObject model)
            {
                if (boundContext != route.Identity) { breakpoints.Clear(); boundContext = route.Identity; }
                description = (JObject)model.DeepClone(); string prior = (signals.SelectedItem as ComboBoxItem)?.Tag as string; signals.Items.Clear();
                foreach (var signal in (JArray)description["signals"]) { var choice = new ComboBoxItem { Content = (string)signal["label"], Tag = (string)signal["signalId"] }; signals.Items.Add(choice); if ((string)choice.Tag == prior) signals.SelectedItem = choice; }
                if (signals.SelectedItem == null && signals.Items.Count > 0) signals.SelectedIndex = 0;
            }
            var snapshot = current?["snapshot"];
            status.Text = snapshot == null ? "Native hardware operation acknowledged." : "Time " + (string)snapshot["time"] + " fs · " + (string)snapshot["phase"] + " · delta " + (string)snapshot["absoluteDelta"];
            var values = snapshot?["signals"] as JArray;
            if (values != null) state.Text = string.Join(Environment.NewLine, values.Select(signal => (string)signal["label"] + " = " + (string)signal["value"]?["bits"] + "  (" + (string)signal["type"]?["domain"] + "/" + (string)signal["type"]?["width"] + ")"));
            if (result["breakpoints"] is JArray bound) status.Text = string.Join(Environment.NewLine, bound.Select(item => (bool?)item["verified"] == true ? "Exact instance breakpoint verified." : "Breakpoint refused: " + (string)item["message"]));
            return result;
        }
        private async Task<JObject> BreakpointAsync()
        {
            await factory().SwitchToMainThreadAsync(); ProjectWire.Need(description != null && signals.SelectedItem is ComboBoxItem, "Inspect the current native signal declarations first.");
            string id = (string)((ComboBoxItem)signals.SelectedItem).Tag;
            var signal = ((JArray)description["signals"]).OfType<JObject>().Single(item => (string)item["signalId"] == id);
            var source = signal["source"]; string full = ProjectFiles.InWorkspace(HardwareDebug.Workspace, (string)source["path"]);
            string text = ProjectWire.Utf8.GetString(ProjectFiles.Read(full, 1048576)); string prefix = text.Substring(0, (int)source["start"]); int line = prefix.Count(c => c == '\n') + 1, column = prefix.Length - prefix.LastIndexOf('\n');
            var binding = new JObject { ["kind"] = "signal", ["source"] = source.DeepClone(), ["instanceId"] = signal["instanceId"], ["signalId"] = id, ["canonicalCellId"] = signal["canonicalCellId"], ["processId"] = JValue.CreateNull(),
                ["clockId"] = description["domain"]["clockId"], ["domainId"] = description["domain"]["domainId"], ["phase"] = (string)phase.SelectedItem, ["delta"] = JValue.CreateNull(), ["time"] = time.Text };
            var term = new JObject { ["signalId"] = id, ["instanceId"] = signal["instanceId"], ["type"] = signal["type"].DeepClone(), ["predicate"] = "eq", ["value"] = bits.Text, ["enumTypeId"] = JValue.CreateNull(), ["enumMember"] = JValue.CreateNull() };
            var condition = new JObject { ["binding"] = binding, ["condition"] = new JObject { ["all"] = new JArray(term) } };
            var row = new JObject { ["line"] = line, ["column"] = column, ["condition"] = condition.ToString(Formatting.None) };
            var proposed = new Dictionary<string, Tuple<string, JObject>>(breakpoints) { [id] = Tuple.Create(full, row) };
            ProjectWire.Need(proposed.Count <= 16, "At most sixteen exact hardware breakpoints are admitted.");
            var result = await SendAsync("setBreakpoints", new JObject { ["source"] = new JObject { ["path"] = full }, ["breakpoints"] = new JArray(proposed.Where(item => item.Value.Item1 == full).OrderBy(item => item.Key).Select(item => item.Value.Item2.DeepClone())) });
            if (((JArray)result["breakpoints"]).All(item => (bool?)item["verified"] == true)) { breakpoints.Clear(); foreach (var item in proposed) breakpoints.Add(item.Key, item.Value); }
            return result;
        }
        private async Task ContinueAsync()
        {
            await factory().SwitchToMainThreadAsync();
            ProjectWire.Need(HardwareProtocol.Active != null && HardwareProtocol.Active.Identity == boundContext && HardwareDebug.Guard != null && HardwareDebug.Guard.Current() && breakpoints.Count > 0, "Bind a verified current hardware breakpoint before continuing.");
            var dte = services().GetService(typeof(SDTE)) as EnvDTE.DTE; if (dte == null) throw new InvalidOperationException("The native debugger service is unavailable.");
            ProjectWire.Need(dte.Debugger.CurrentMode == EnvDTE.dbgDebugMode.dbgBreakMode, "Pause the owning hardware context first.");
            dte.ExecuteCommand("Debug.Start", "");
        }
        private async Task StopAsync()
        { await StopOwnedAsync(null); }
        private async Task StopOwnedAsync(HardwareProtocol expected)
        {
            await factory().SwitchToMainThreadAsync(); var route = HardwareProtocol.Active;
            if (expected != null && !ReferenceEquals(route, expected)) return;
            ProjectWire.Need(route != null, "No current hardware debug context is owned.");
            try { await route.RequestAsync("cancel", new JObject()); }
            catch (InvalidOperationException) when (route.HasEnded) { /* The native context ended before its final callback. */ }
            await factory().SwitchToMainThreadAsync(); state.Clear(); description = null; signals.Items.Clear(); status.Text = "The owning hardware boundary was canceled.";
        }
        internal async Task<JObject> ProbeAsync(string operation, JObject arguments)
        {
            await factory().SwitchToMainThreadAsync();
            if (operation == "inspect") return await SendAsync("chdlInspect", new JObject());
            if (operation == "step")
            {
                kind.SelectedItem = (string)arguments["kind"]; if (arguments["phase"].Type != JTokenType.Null) phase.SelectedItem = (string)arguments["phase"];
                if (arguments["delta"].Type != JTokenType.Null) delta.Text = (string)arguments["delta"]; if (arguments["edge"].Type != JTokenType.Null) edge.SelectedItem = (string)arguments["edge"];
                return await StepAsync(Selector());
            }
            if (operation == "cancel") { await StopAsync(); return new JObject { ["stopped"] = true }; }
            if (operation == "breakpoint")
            {
                if (description == null) await SendAsync("chdlInspect", new JObject());
                string signal = (string)arguments["signalId"]; signals.SelectedItem = signals.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == signal);
                phase.SelectedItem = (string)arguments["phase"]; time.Text = (string)arguments["time"]; bits.Text = (string)arguments["bits"];
                return await BreakpointAsync();
            }
            if (operation == "continue") { await ContinueAsync(); return new JObject { ["continueRequested"] = true }; }
            if (operation == "request-negative") return await SendAsync((string)arguments["command"], (JObject)arguments["arguments"]);
            throw new InvalidOperationException("Unsupported native hardware observation.");
        }
    }
}
