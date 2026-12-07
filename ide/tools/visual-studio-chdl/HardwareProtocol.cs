using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Debugger.DebugAdapterHost.Interfaces;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Chdl.VisualStudio
{
    internal sealed class HardwareArguments : DebugRequestArguments
    {
        [JsonExtensionData] public IDictionary<string, JToken> Values = new Dictionary<string, JToken>();
    }
    internal sealed class HardwareResponse : ResponseBody
    {
        [JsonExtensionData] public IDictionary<string, JToken> Values = new Dictionary<string, JToken>();
    }
    internal sealed class HardwareRequest : DebugRequestWithResponse<HardwareArguments, HardwareResponse>
    {
        internal HardwareRequest(string command, JObject value) : base(command)
        { foreach (var property in value.Properties()) Args.Values.Add(property.Name, property.Value.DeepClone()); }
    }

    // Created by the registered engine for exactly one native debugging context.
    // The active pointer is retired by that context's DebuggingEnded event.
    [ComVisible(true), Guid("e4df7c16-d594-4b68-a616-1e94b1d00308"), ClassInterface(ClassInterfaceType.None)]
    public sealed class HardwareProtocol : ICustomProtocolExtension, IDebugAdapterHostComponent
    {
        private static readonly object Gate = new object();
        private static HardwareProtocol active;
        private static string pendingProfile, pendingToken;
        private readonly string identity = Guid.NewGuid().ToString("N");
        private IProtocolHostOperations operations;
        private IDebugAdapterHostContext context;
        private bool ended;
        private int pending;
        private readonly HashSet<TaskCompletionSource<HardwareResponse>> waiting = new HashSet<TaskCompletionSource<HardwareResponse>>();
        internal static HardwareProtocol Active { get { lock (Gate) return active; } }
        internal static bool HasPendingLaunch { get { lock (Gate) return pendingToken != null; } }
        internal static string ReserveLaunch(string profile)
        {
            lock (Gate)
            {
                ProjectWire.Need((profile == "m26" || profile == "m32") && active == null && pendingToken == null,
                    "Another native hardware launch or context is still owned.");
                pendingProfile = profile; pendingToken = Guid.NewGuid().ToString("N"); return pendingToken;
            }
        }
        internal static void AbortLaunch(string token)
        { lock (Gate) { if (pendingToken == token) { pendingToken = null; pendingProfile = null; } } }
        internal string Identity { get { return identity; } }
        internal bool HasEnded { get { lock (Gate) return ended; } }
        public void Initialize(IDebugAdapterHostContext value)
        {
            context = value;
            value.Events.DebuggingEnded += (s, e) =>
            {
                lock (Gate) { ended = true; if (ReferenceEquals(active, this)) active = null; foreach (var reply in waiting) reply.TrySetException(new InvalidOperationException("The native hardware context ended.")); waiting.Clear(); }
                operations = null; context = null;
                ThreadHelper.JoinableTaskFactory.Run(async () => { await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(); CompositionHardwareDebug.Ended(this); });
            };
        }
        public void RegisterCustomMessages(ICustomMessageRegistry registry, IProtocolHostOperations hostOperations)
        {
            string launchProfile;
            lock (Gate)
            {
                if (active != null && !active.ended) throw new InvalidOperationException("Another hardware debug context is already owned.");
                ProjectWire.Need(pendingToken != null, "An explicit current product launch must own this native context.");
                launchProfile = pendingProfile; pendingProfile = null; pendingToken = null;
                operations = hostOperations; active = this;
            }
            if (launchProfile == "m32")
            {
                var r2Guard = CompositionHardwareDebug.Guard;
                ProjectWire.Need(r2Guard != null, "The reserved composition launch lost its source guard.");
                ThreadHelper.JoinableTaskFactory.Run(() => r2Guard.AttachAsync(this));
            }
            else
            {
                var guard = HardwareDebug.Guard;
                if (guard != null) ThreadHelper.JoinableTaskFactory.Run(() => guard.AttachAsync(this));
            }
        }
        internal async Task<JObject> RequestAsync(string command, JObject arguments)
        {
            ProjectWire.Need(command == "chdlInspect" || command == "chdlStep" || command == "setBreakpoints" || command == "cancel" || command == "scopes" || command == "variables" || command == "chdlR2" && CompositionHardwareDebug.IsActive, "Unsupported native hardware command.");
            if (command == "chdlR2") ProjectWire.Need(!CompositionHardwareDebug.Guard.Retired, "The composition source context is retired; stop and explicitly launch a current owner.");
            IProtocolHostOperations route;
            var completion = new TaskCompletionSource<HardwareResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Gate) { ProjectWire.Need(!ended && ReferenceEquals(active, this) && operations != null && pending < 8, "The native debug context is closed or busy."); pending++; route = operations; waiting.Add(completion); }
            try
            {
                route.SendRequest(new HardwareRequest(command, arguments), (a, payload) => completion.TrySetResult(payload), (a, error) => completion.TrySetException(error));
                if (await Task.WhenAny(completion.Task, Task.Delay(15000)).ConfigureAwait(false) != completion.Task) throw new TimeoutException("The native hardware request exceeded its finite deadline.");
                var reply = await completion.Task.ConfigureAwait(false);
                lock (Gate) ProjectWire.Need(!ended && ReferenceEquals(active, this), "A late reply belongs to a retired native debug context.");
                var result = JObject.FromObject(reply);
                ProjectWire.Need(ProjectWire.Utf8.GetByteCount(result.ToString(Formatting.None)) <= 262144, "Native hardware reply exceeds its bound.");
                return result;
            }
            finally { lock (Gate) { pending--; waiting.Remove(completion); } }
        }
    }
}
