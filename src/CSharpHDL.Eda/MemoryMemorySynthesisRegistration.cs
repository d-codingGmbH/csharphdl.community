using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

/// <summary>Explicit read-only registration of the complete frozen OSS archive. No tool installation or execution.
/// The qualified Darwin extraction materializes its 403 archive-mode-0777 symbolic links as mode 0755
/// under umask 022. Both modes and every exact target are bound; regular-file and directory modes remain exact.</summary>
public sealed class MemorySynthesisRegistration
{
    public const string ArchiveHash = "bb0be778d91691bec8406bd7c090db3ebbdbc05d09e52cf8f01a7f560808e1d9";
    public const string PythonHash = "46c06a219ab05e79820efd83f2cc533b77fb0a9ed211c6d53309066513b6e4e0";
    private readonly string root, archive, profile;
    private MemorySynthesisRegistration(string root, string archive, string profile, string closureHash)
    {
        this.root = root; this.archive = archive; this.profile = profile; ClosureHash = closureHash;
        Descriptor = MemorySynthesisPlan.JsonData(new { schema = "chdl.m16.memory-synthesis.registration.v1",
            profileHash = MemorySynthesisPlan.FrozenProfileHash, archiveHash = ArchiveHash, closureHash,
            members = 22663, regularFiles = 20015, symbolicLinks = 403, explicitPinCount = 35,
            guardianPython = new { path = "libexec/python3.11", sha256 = PythonHash, bytes = 39424 },
            guardianHash = MemorySynthesisPlan.GuardianHash });
        Identity = CanonicalJson.Hash(Descriptor);
    }
    public string Identity { get; }
    public string ClosureHash { get; }
    public JsonElement Descriptor { get; }
    internal string Yosys => Path.Combine(root, "libexec/yosys");
    internal string Python => Path.Combine(root, "libexec/python3.11");
    internal string YosysHash => "2943ccfd0499639a70ff04c89867793eb653fa0a190b8142418a4b4e51bc8c6d";

    public static MemorySynthesisRegistration Create(string ossRoot, string toolArchive, string synthesisProfileJson,
        CancellationToken cancellationToken = default)
    {
        MemorySynthesisPlan.CheckProfile(synthesisProfileJson);
        string root = Full(ossRoot), archive = Full(toolArchive);
        string closure = Verify(root, archive, synthesisProfileJson, cancellationToken);
        return new(root, archive, synthesisProfileJson, closure);
    }
    public void Validate(CancellationToken cancellationToken = default)
    {
        if (Verify(root, archive, profile, cancellationToken) != ClosureHash) throw Error("InstalledClosureChanged");
    }
    internal IReadOnlyDictionary<string, string> Environment(string scratch) => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["PATH"] = Path.Combine(root, "bin") + ":/usr/bin:/bin", ["TMPDIR"] = scratch,
        ["TERMINFO"] = Path.Combine(root, "share/terminfo"),
        ["XDG_CONFIG_HOME"] = Path.Combine(scratch, "config"), ["XDG_CACHE_HOME"] = Path.Combine(scratch, "cache"),
        ["XDG_DATA_HOME"] = Path.Combine(scratch, "data"), ["XDG_CONFIG_DIRS"] = Path.Combine(scratch, "config"),
        ["XDG_DATA_DIRS"] = Path.Combine(scratch, "data")
    };
    private static string Full(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw Error("RegistrationRoot");
        path = Path.GetFullPath(path); EdaJobFiles.RejectLinks(path); return path;
    }
    private static string Join(string root, string relative)
    {
        if (relative.Length == 0) return root;
        EdaOfflinePlanner.CheckPath(relative);
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw Error("ArchivePath");
        return path;
    }
    private static string Verify(string root, string archive, string profile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) throw Error("HostUnqualified");
        EdaJobFiles.RejectLinks(root);
        if (!Directory.Exists(root) || new FileInfo(archive).Length != 525260512 || Ecp5JobRegistration.FileHash(archive, 525260512, token) != ArchiveHash) throw Error("ArchiveChanged");
        var expected = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<object>(22663); int files = 0, links = 0; long expanded = 0;
        using (var input = File.OpenRead(archive))
        using (var gzip = new GZipStream(input, CompressionMode.Decompress))
        using (var reader = new TarReader(gzip))
        {
            TarEntry? entry;
            while ((entry = reader.GetNextEntry()) is not null)
            {
                token.ThrowIfCancellationRequested();
                string name = entry.Name.TrimEnd('/');
                if (name != "oss-cad-suite" && !name.StartsWith("oss-cad-suite/", StringComparison.Ordinal)) throw Error("ArchivePath");
                string relative = name == "oss-cad-suite" ? "" : name[14..];
                if (expected.Count >= 22663 || !expected.Add(relative) || entry.Length < 0 || (expanded += entry.Length) > 3221225472) throw Error("ArchiveLimit");
                string path = Join(root, relative); int mode = (int)entry.Mode & 511;
                if (entry.EntryType == TarEntryType.Directory)
                {
                    EdaJobFiles.RejectLinks(path);
                    if (!Directory.Exists(path) || ((int)File.GetUnixFileMode(path) & 511) != mode) throw Error("DirectoryChanged");
                    rows.Add(new { path = relative, kind = "directory", mode });
                }
                else if (entry.EntryType == TarEntryType.SymbolicLink)
                {
                    int installedMode = LinkMode(path);
                    // Darwin applies the extraction umask to the symlink itself. This is the single
                    // qualified materialization, not a general permission-mask equivalence.
                    if (mode != 511 || installedMode != 493 || new FileInfo(path).LinkTarget != entry.LinkName) throw Error("LinkChanged");
                    string target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, entry.LinkName));
                    if (!target.StartsWith(root + "/", StringComparison.Ordinal)) throw Error("LinkEscape");
                    rows.Add(new { path = relative, kind = "link", archiveMode = mode, installedMode, target = entry.LinkName }); links++;
                }
                else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    if (new FileInfo(path).Length != entry.Length || ((int)File.GetUnixFileMode(path) & 511) != mode) throw Error("InstalledFileChanged");
                    string archived = StreamHash(entry.DataStream ?? Stream.Null, entry.Length, token);
                    if (Ecp5JobRegistration.FileHash(path, 268435456, token) != archived) throw Error("InstalledFileChanged");
                    rows.Add(new { path = relative, kind = "file", mode, bytes = entry.Length, sha256 = archived }); files++;
                }
                else throw Error("ArchiveType");
            }
        }
        if (expected.Count != 22663 || files != 20015 || links != 403) throw Error("ClosureCount");
        var actual = new HashSet<string>(StringComparer.Ordinal) { "" };
        void Walk(string directory, int depth)
        {
            if (depth > 64) throw Error("ClosureDepth");
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (actual.Count >= 22663 || !actual.Add(Path.GetRelativePath(root, path).Replace('\\', '/'))) throw Error("ClosureCount");
                if (new FileInfo(path).LinkTarget is null && Directory.Exists(path)) Walk(path, depth + 1);
            }
        }
        Walk(root, 0); if (!expected.SetEquals(actual)) throw Error("ClosureChanged");
        // Explicit resource pins supplement the exact archive-derived tree. Follow only archive-authenticated in-root aliases.
        var candidate = CanonicalJson.Parse(profile).GetProperty("installedCandidate"); int pins = 0;
        foreach (string group in new[] { "executables", "wrappers", "bundledMachODependencies", "synthesisResourcePins" })
        foreach (var pin in candidate.GetProperty(group).EnumerateArray()) { Pin(pin); pins++; }
        Pin(candidate.GetProperty("packageBuildManifest")); pins++;
        if (pins != 35 || new FileInfo(Join(root, "libexec/python3.11")).Length != 39424 || Ecp5JobRegistration.FileHash(Join(root, "libexec/python3.11"), 39424, token) != PythonHash) throw Error("GuardianPythonChanged");
        using (var guardian = typeof(MemorySynthesisRegistration).Assembly.GetManifestResourceStream("EdaJob.guardian.py") ?? throw Error("GuardianMissing"))
            if (StreamHash(guardian, 5083, token) != MemorySynthesisPlan.GuardianHash) throw Error("GuardianChanged");
        return CanonicalJson.Hash(MemorySynthesisPlan.JsonData(rows));

        void Pin(JsonElement pin)
        {
            string logical = pin.GetProperty("path").GetString()!;
            string path = Resolve(root, logical);
            if (new FileInfo(path).Length != pin.GetProperty("byteLength").GetInt64() || Ecp5JobRegistration.FileHash(path, 268435456, token) != pin.GetProperty("sha256").GetString()) throw Error("PinnedResourceChanged");
        }
    }
    private static string Resolve(string root, string relative)
    {
        string path = Join(root, relative);
        for (int n = 0; n < 64; n++)
        {
            string cursor = root; bool changed = false;
            foreach (string part in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar))
            {
                cursor = Path.Combine(cursor, part); string? target = new FileInfo(cursor).LinkTarget;
                if (target is null) continue;
                string remainder = Path.GetRelativePath(cursor, path);
                path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(cursor)!, target, remainder == "." ? "" : remainder));
                if (!path.StartsWith(root + "/", StringComparison.Ordinal)) throw Error("LinkEscape");
                changed = true; break;
            }
            if (!changed) return path;
        }
        throw Error("LinkCycle");
    }
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)] private static extern int Stat(string path, IntPtr buffer);
    private static int LinkMode(string path)
    {
        IntPtr buffer = Marshal.AllocHGlobal(512);
        try { if (Stat(path, buffer) != 0 || (unchecked((ushort)Marshal.ReadInt16(buffer, 4)) & 0xf000) != 0xa000) throw Error("LinkChanged"); return Marshal.ReadInt16(buffer, 4) & 511; }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    private static string StreamHash(Stream stream, long expected, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); byte[] buffer = new byte[65536]; long bytes = 0; int n;
        while ((n = stream.Read(buffer)) != 0)
        { token.ThrowIfCancellationRequested(); if ((bytes += n) > expected) throw Error("ArchiveFileSize"); hash.AppendData(buffer, 0, n); }
        if (bytes != expected) throw Error("ArchiveFileSize"); return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    private static EdaJobException Error(string code) => MemorySynthesisPlan.Error(code);
}
