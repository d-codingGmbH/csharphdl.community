using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Chdl.VisualStudio
{
    internal sealed class CompositionRegistration
    {
        internal readonly string FilePath, Workspace, Project, Node, Adapter, Work;
        internal readonly string[] Sources, Variants;
        internal CompositionRegistration()
        {
            FilePath = ProjectFiles.Physical(Environment.GetEnvironmentVariable("CHDL_M32_REGISTRATION"));
            using (var doc = ProjectWire.Parse(ProjectFiles.Read(FilePath, 65536), 65536))
            {
                var data = doc.RootElement;
                ProjectWire.Closed(data, "schema", "workspaceRoot", "projectPath", "sourceFiles", "variants", "route", "nativeBridge");
                ProjectWire.Need(ProjectWire.Text(data, "schema") == "chdl.services.m32.ide-registration.v1", "Explicit native composition registration required.");
                Workspace = ProjectFiles.Physical(ProjectWire.Text(data, "workspaceRoot", 4096));
                Project = Relative(ProjectWire.Text(data, "projectPath", 512));
                Sources = data.GetProperty("sourceFiles").EnumerateArray().Select(x => Relative(x.GetString())).ToArray();
                Variants = data.GetProperty("variants").EnumerateArray().Select(x => x.GetString()).ToArray();
                ProjectWire.Need(Sources.Length > 0 && Sources.Length <= 16 && Sources.Distinct(StringComparer.Ordinal).Count() == Sources.Length && Variants.Length > 0 && Variants.Length <= 8, "Finite composition source/variant roster required.");
                var bridge = data.GetProperty("nativeBridge");
                ProjectWire.Closed(bridge, "nodePath", "nodeSha256", "adapterPath", "adapterSha256", "workRoot");
                Node = ProjectFiles.Physical(ProjectWire.Text(bridge, "nodePath", 4096)); Adapter = ProjectFiles.Physical(ProjectWire.Text(bridge, "adapterPath", 4096)); Work = ProjectFiles.Physical(ProjectWire.Text(bridge, "workRoot", 4096));
                ProjectWire.Need(File.Exists(Node) && File.Exists(Adapter) && Directory.Exists(Work) && ExecutableHash(Node) == ProjectWire.Text(bridge, "nodeSha256") && ProjectFiles.Hash(Adapter) == ProjectWire.Text(bridge, "adapterSha256"), "Installed native composition bridge identity differs.");
            }
        }
        private static string ExecutableHash(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = System.Security.Cryptography.SHA256.Create())
            { ProjectWire.Need(stream.Length > 0 && stream.Length <= 134217728, "Registered node executable exceeds128MiB."); return string.Concat(hash.ComputeHash(stream).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture))); }
        }
        private static string Relative(string value)
        {
            ProjectWire.Need(!string.IsNullOrEmpty(value) && !Path.IsPathRooted(value) && !value.Contains("\\") && !value.Contains(":") && !value.Split('/').Any(x => x == "" || x == "." || x == ".."), "Canonical workspace-relative composition source required."); return value;
        }
        internal string Physical(string value)
        {
            Relative(value); string file = ProjectFiles.Physical(Path.Combine(Workspace, value.Replace('/', Path.DirectorySeparatorChar)));
            ProjectWire.Need(file.StartsWith(Workspace.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "composition source escaped workspace."); return file;
        }
    }
}
