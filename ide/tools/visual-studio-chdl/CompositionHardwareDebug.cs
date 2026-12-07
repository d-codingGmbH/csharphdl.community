using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Chdl.VisualStudio
{
    // Explicit additive composition launch through the same installed Debug Adapter Host.
    // Only the opaque manifest is a DAP launch argument; paths stay host-owned.
    internal static class CompositionHardwareDebug
    {
        internal static CompositionDebugSourceGuard Guard { get; private set; }
        internal static string LastStopFailure { get; private set; }
        internal static bool IsActive { get { return Guard != null && Guard.Owns(HardwareProtocol.Active); } }
        internal static void Ended(HardwareProtocol context)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Guard != null && Guard.Owns(context)) { LastStopFailure = Guard.StopFailure; Guard.Dispose(); Guard = null; }
        }
        private static string Hash(string file)
        {
            file = ProjectFiles.Physical(file);
            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = SHA256.Create())
            {
                long bytes = input.Length; ProjectWire.Need(bytes > 0 && bytes <= 134217728, "The registered executable exceeds128MiB.");
                byte[] result = hash.ComputeHash(input);
                ProjectWire.Need(input.Length == bytes && new FileInfo(file).Length == bytes, "The executable changed while hashing.");
                return string.Concat(result.Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
            }
        }
        internal static void Launch(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string registration = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M32_DEBUG_REGISTRATION"));
            using (var outer = ProjectWire.Parse(ProjectFiles.Read(registration, 65536), 65536))
            {
                var value = outer.RootElement;
                ProjectWire.Closed(value, "schema", "workspaceRoot", "nodePath", "nodeSha256", "adapterRegistrationPath", "projectRegistrationPath", "workRoot");
                ProjectWire.Need(ProjectWire.Text(value, "schema") == "chdl.services.m32.vs-debug-registration.v1", "Explicit current composition native registration required.");
                string workspace = ProjectFiles.Physical(ProjectWire.Text(value, "workspaceRoot", 4096)).TrimEnd(Path.DirectorySeparatorChar);
                string node = ProjectFiles.Physical(ProjectWire.Text(value, "nodePath", 4096));
                string adapterFile = ProjectFiles.Physical(ProjectWire.Text(value, "adapterRegistrationPath", 4096));
                string projectFile = ProjectFiles.Physical(ProjectWire.Text(value, "projectRegistrationPath", 4096));
                string work = ProjectFiles.Physical(ProjectWire.Text(value, "workRoot", 4096));
                ProjectWire.Need(Directory.Exists(workspace) && Directory.Exists(work) && Hash(node) == ProjectWire.Text(value, "nodeSha256"), "Registered composition workspace, executable and work directory required.");
                var dte = services.GetService(typeof(SDTE)) as EnvDTE.DTE;
                ProjectWire.Need(dte != null && dte.Solution.IsOpen && dte.Debugger.CurrentMode == EnvDTE.dbgDebugMode.dbgDesignMode && HardwareProtocol.Active == null && !HardwareProtocol.HasPendingLaunch,
                    "Open the registered project and stop the current debugger before launching composition debugging.");
                using (var adapter = ProjectWire.Parse(ProjectFiles.Read(adapterFile, 65536), 65536))
                using (var project = ProjectWire.Parse(ProjectFiles.Read(projectFile, 65536), 65536))
                {
                    var profile = adapter.RootElement;
                    ProjectWire.Closed(profile, "schema", "runManifestId", "projectRegistrationPath", "projectRegistrationSha256", "scenarioId", "variant");
                    ProjectWire.Need(ProjectWire.Text(profile, "schema") == "chdl.services.m32.dap-registration.v1" &&
                        string.Equals(ProjectFiles.Physical(ProjectWire.Text(profile, "projectRegistrationPath", 4096)), projectFile, StringComparison.OrdinalIgnoreCase) &&
                        ProjectFiles.Hash(projectFile) == ProjectWire.Text(profile, "projectRegistrationSha256") &&
                        ProjectWire.Text(project.RootElement, "schema") == "chdl.services.m32.ide-registration.v1" &&
                        string.Equals(ProjectFiles.Physical(ProjectWire.Text(project.RootElement, "workspaceRoot", 4096)).TrimEnd(Path.DirectorySeparatorChar), workspace, StringComparison.OrdinalIgnoreCase),
                        "The composition adapter and current project must bind the same exact private registration.");
                    var candidate = new CompositionDebugSourceGuard(services, workspace, projectFile, adapterFile, registration);
                    string reservation = null;
                    try
                    {
                        string session = Path.Combine(work, "composition-debug-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(session);
                        string launch = Path.Combine(session, "launch.json");
                        ProjectFiles.WriteJson(launch, new System.Collections.Generic.Dictionary<string, object> {
                            { "runManifestId", ProjectWire.Text(profile, "runManifestId") },
                            { "$adapterArgs", "--node \"" + node + "\" --registration \"" + adapterFile + "\" --record \"" + session + "\" --profile m32" },
                            { "$localsScopeName", "composition actual native bank (read only)" }
                        });
                        reservation = HardwareProtocol.ReserveLaunch("m32"); Guard?.Dispose(); Guard = candidate;
                        dte.Commands.Raise("{0ddba113-7ac1-4c6e-a2ef-dcac3f9e731e}", 0x0101,
                            "/LaunchJson:\"" + launch + "\" /EngineGuid:\"{" + HardwareDebug.Engine + "}\"", IntPtr.Zero);
                    }
                    catch
                    {
                        if (reservation != null) HardwareProtocol.AbortLaunch(reservation);
                        candidate.Dispose(); if (ReferenceEquals(Guard, candidate)) Guard = null; throw;
                    }
                }
            }
        }
    }
}
