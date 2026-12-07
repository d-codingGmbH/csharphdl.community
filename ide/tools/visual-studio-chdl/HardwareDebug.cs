using System;
using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Chdl.VisualStudio
{
    internal static class HardwareDebug
    {
        internal const string Engine = "b8d55bd4-7a2a-4b57-b034-2e0ae4a46028";
        internal static HardwareSourceGuard Guard { get; private set; }
        internal static string Workspace { get; private set; }
        internal static void Launch(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string registration = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M28_DEBUG_REGISTRATION"));
            using (var document = ProjectWire.Parse(ProjectFiles.Read(registration, 65536), 65536))
            {
                var value = document.RootElement;
                ProjectWire.Closed(value, "schema", "workspaceRoot", "nodePath", "adapterRegistrationPath", "workRoot", "projectRegistrationPath");
                ProjectWire.Need(ProjectWire.Text(value, "schema") == "chdl.services.m28.vs-debug-registration.v2", "Current native debugging requires the v2 project-bound registration.");
                string workspace = ProjectFiles.Physical(ProjectWire.Text(value, "workspaceRoot", 4096));
                string node = ProjectFiles.Physical(ProjectWire.Text(value, "nodePath", 4096));
                string adapterRegistration = ProjectFiles.Physical(ProjectWire.Text(value, "adapterRegistrationPath", 4096));
                string work = ProjectFiles.Physical(ProjectWire.Text(value, "workRoot", 4096));
                ProjectWire.Need(File.Exists(node) && Directory.Exists(work) && Directory.Exists(workspace), "Registered debug inputs are unavailable.");
                var dte = (EnvDTE.DTE)services.GetService(typeof(SDTE));
                if (dte == null) throw new InvalidOperationException("The Visual Studio command service is unavailable.");
                ProjectWire.Need(!string.IsNullOrEmpty(dte.Solution.FullName) && ProjectFiles.Physical(dte.Solution.FullName).StartsWith(workspace.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "Open the registered hardware workspace first.");
                ProjectWire.Need(dte.Debugger.CurrentMode == EnvDTE.dbgDebugMode.dbgDesignMode && HardwareProtocol.Active == null && !HardwareProtocol.HasPendingLaunch, "Stop the current debug session before starting another hardware owner.");
                Guard?.Dispose();
                Guard = new HardwareSourceGuard(services, ProjectFiles.Physical(ProjectWire.Text(value, "projectRegistrationPath", 4096)), workspace);
                Workspace = workspace;
                using (var adapter = ProjectWire.Parse(ProjectFiles.Read(adapterRegistration, 65536), 65536))
                {
                    var profile = adapter.RootElement;
                    ProjectWire.Need(ProjectWire.Text(profile, "schema") == "chdl.services.m26.dap-registration.v1" && string.Equals(ProjectFiles.Physical(ProjectWire.Text(profile, "workspaceRoot", 4096)).TrimEnd(Path.DirectorySeparatorChar), workspace.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase), "The local adapter must bind this workspace.");
                    string manifest = ProjectWire.Text(profile, "runManifestId");
                    string session = Path.Combine(work, "debug-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(session);
                    string launch = Path.Combine(session, "launch.json");
                    // Runtime/operator paths are host properties; only the opaque manifest reaches DAP launch.
                    var config = new System.Collections.Generic.Dictionary<string, object> {
                        { "runManifestId", manifest }, { "$adapterArgs", "--node \"" + node + "\" --registration \"" + adapterRegistration + "\" --record \"" + session + "\"" },
                        { "$localsScopeName", "Hardware (read only)" }
                    };
                    ProjectFiles.WriteJson(launch, config);
                    string reservation = HardwareProtocol.ReserveLaunch("m26");
                    try { dte.Commands.Raise("{0ddba113-7ac1-4c6e-a2ef-dcac3f9e731e}", 0x0101, "/LaunchJson:\"" + launch + "\" /EngineGuid:\"{" + Engine + "}\"", IntPtr.Zero); }
                    catch { HardwareProtocol.AbortLaunch(reservation); Guard.Dispose(); throw; }
                }
            }
        }
    }
}
