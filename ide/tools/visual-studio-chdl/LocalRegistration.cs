using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace Chdl.VisualStudio
{
    internal static class ProjectFiles
    {
        internal static string Physical(string path)
        {
            ProjectWire.Need(!string.IsNullOrEmpty(path) && Path.IsPathRooted(path) && !path.Contains('"') && !path.Any(char.IsControl), "An absolute local operator path is required.");
            path = Path.GetFullPath(path);
            for (string current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                if (File.Exists(current) || Directory.Exists(current)) ProjectWire.Need((File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0, "Linked project paths are unavailable.");
            return path;
        }
        internal static string InWorkspace(string root, string logical)
        {
            ProjectWire.Logical(logical); string path = Physical(Path.Combine(root, logical.Replace('/', Path.DirectorySeparatorChar)));
            ProjectWire.Need(path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "The source escapes its registered workspace."); return path;
        }
        internal static byte[] Read(string path, int maximum)
        {
            Physical(path);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                ProjectWire.Need(stream.Length <= maximum, "The project file exceeds its byte limit.");
                byte[] bytes = new byte[(int)stream.Length + 1]; int count = 0, read;
                while (count < bytes.Length && (read = stream.Read(bytes, count, bytes.Length - count)) > 0) count += read;
                ProjectWire.Need(count == bytes.Length - 1 && stream.Length == count, "The project file changed while being read."); Array.Resize(ref bytes, count); return bytes;
            }
        }
        internal static string Hash(string path)
        { using (var hash = SHA256.Create()) return string.Concat(hash.ComputeHash(Read(path, 1048576)).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture))); }
        internal static void WriteJson(string path, object value)
        {
            Physical(path); byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value); ProjectWire.Need(bytes.Length <= 65536, "The private project record exceeds its bound.");
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(bytes, 0, bytes.Length);
                for (int attempt = 0; ; attempt++)
                {
                    try { if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path); break; }
                    catch (IOException error) when (attempt < 39 && ((error.HResult & 65535) == 32 || (error.HResult & 65535) == 33 || (error.HResult & 65535) == 1175))
                    { System.Threading.Thread.Sleep(25); }
                }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
    internal sealed class LocalRegistration
    {
        internal readonly string Dotnet, Service, Workspace, Current, Project, Oracle, Freeze, WorkRoot;
        internal LocalRegistration(string path, bool requireArtifacts = true)
        {
            using (var document = ProjectWire.Parse(ProjectFiles.Read(path, 65536), 65536))
            {
                var value = document.RootElement; ProjectWire.Closed(value, "schema", "dotnetPath", "servicePath", "workspaceRoot", "currentRoot", "projectPath", "oraclePath", "freezePath", "workRoot");
                ProjectWire.Need(ProjectWire.Text(value, "schema") == "chdl.services.m27.registration.v1", "Unsupported local registration version.");
                Dotnet = ProjectFiles.Physical(ProjectWire.Text(value, "dotnetPath", 4096)); Service = ProjectFiles.Physical(ProjectWire.Text(value, "servicePath", 4096));
                Workspace = ProjectFiles.Physical(ProjectWire.Text(value, "workspaceRoot", 4096)).TrimEnd(Path.DirectorySeparatorChar); Current = ProjectFiles.Physical(ProjectWire.Text(value, "currentRoot", 4096));
                WorkRoot = ProjectFiles.Physical(ProjectWire.Text(value, "workRoot", 4096)); Project = ProjectWire.Logical(ProjectWire.Text(value, "projectPath", 1024));
                Oracle = ProjectWire.Logical(ProjectWire.Text(value, "oraclePath", 1024)); Freeze = ProjectWire.Logical(ProjectWire.Text(value, "freezePath", 1024));
                ProjectWire.Need(Directory.Exists(Workspace) && Directory.Exists(WorkRoot), "The registered local workspace and operator directory must exist.");
                ProjectWire.Need(!requireArtifacts || File.Exists(Dotnet) && File.Exists(Service) && Directory.Exists(Current), "Build and configure the registered local project service first.");
                ProjectFiles.InWorkspace(Workspace, Project); ProjectFiles.InWorkspace(Workspace, Oracle); ProjectFiles.InWorkspace(Workspace, Freeze);
            }
        }
    }
}
