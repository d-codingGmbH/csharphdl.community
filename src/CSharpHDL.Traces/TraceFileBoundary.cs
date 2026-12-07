namespace CSharpHDL.Traces;

/// <summary>Trusted local resource boundary, outside serialized selectors. No remote/path importer.</summary>
public static class TraceFileBoundary
{
    public static void RejectLinks(string absolutePath)
    {
        if (!Path.IsPathFullyQualified(absolutePath)) throw new TraceContractException("ResourcePath", "Trusted absolute local resource required.");
        string? current = Path.GetFullPath(absolutePath);
        while (current is not null)
        {
            bool linked;
            if (OperatingSystem.IsWindows())
            {
                // Windows returns the link's own attributes, including for a
                // dangling reparse point. Avoid opening every ordinary ancestor
                // merely to ask for its target. Recheck each path on every call.
                try { linked = File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint); }
                catch (FileNotFoundException) { linked = false; }
                catch (DirectoryNotFoundException) { linked = false; }
            }
            else linked = new FileInfo(current).LinkTarget is not null || (File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint);
            if (linked)
                throw new TraceContractException("SymbolicReference", "Symbolic/reparse ancestors or artifacts are not admitted.", TraceOperationResult.ForeignContext);
            current = Path.GetDirectoryName(current);
        }
    }
}
