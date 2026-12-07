using System;
using System.Collections.Generic;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    /// <summary>Pure source-host path normalization; never consults the filesystem or current directory.</summary>
    public static class SourcePaths
    {
        public static string Relative(string path, string root)
        {
            path = Normalize(path);
            if (path.StartsWith("/", StringComparison.Ordinal) || path.Length > 1 && path[1] == ':')
            {
                root = string.IsNullOrEmpty(root) ? null : Normalize(root).TrimEnd('/');
                if (string.IsNullOrEmpty(root) || !path.StartsWith(root + "/", StringComparison.Ordinal))
                    throw new ArgumentException("A declared containing source root is required.");
                path = path.Substring(root.Length + 1);
            }
            return IrIdentity.RelativePath(path);
        }
        private static string Normalize(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("A source path is required.");
            path = path.Replace('\\', '/');
            bool absolute = path.StartsWith("/", StringComparison.Ordinal);
            var parts = new List<string>();
            foreach (var part in path.Split('/'))
            {
                if (part == "" || part == ".") continue;
                if (part == "..")
                {
                    if (parts.Count == 0 || parts[parts.Count - 1].EndsWith(":", StringComparison.Ordinal)) throw new ArgumentException("Source path escapes its root.");
                    parts.RemoveAt(parts.Count - 1);
                }
                else parts.Add(part);
            }
            return (absolute ? "/" : "") + string.Join("/", parts);
        }
    }
}
