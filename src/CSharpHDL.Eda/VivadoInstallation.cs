using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

public sealed record VivadoInstallationReceipt(string Sha256, int Files, int Directories, int Links, long Bytes);

/// <summary>Read-only content identity of the selected local Vivado deployment, including its part data.</summary>
public static class VivadoInstallation
{
    private static readonly string[] Shared = ["data", "gnu", "tps"];
    private static readonly string[] Payload = ["Vivado", "data", "gnu", "tps", "win64"];
    private const string DataLink = "data/embeddedsw/XilinxProcessorIPLib/drivers/aiebaremetal_v1_1/script/runsim.sh";
    private sealed record TreeEntry(string? Path, string Value);

    public static VivadoInstallationReceipt Capture(string launcher, string executable, CancellationToken cancellationToken = default)
        => Capture(launcher, executable, cancellationToken, poll: null);

    internal static VivadoInstallationReceipt Capture(string launcher, string executable, CancellationToken cancellationToken, Action? poll)
    {
        if (!VivadoCalibrationJob.IsSupportedHost()) throw Error("VivadoHostUnqualified");
        (launcher, executable) = VivadoCalibrationJob.BindTools(launcher, executable, cancellationToken);
        string bin = Path.GetDirectoryName(launcher)!;
        if (!Path.GetFileName(bin).Equals("bin", StringComparison.OrdinalIgnoreCase)) throw Error("VivadoInstallLayout");
        string vivado = Path.GetDirectoryName(bin)!;
        if (!Path.GetFileName(vivado).Equals("Vivado", StringComparison.OrdinalIgnoreCase)) throw Error("VivadoInstallLayout");
        string root = Path.GetDirectoryName(vivado)!;
        string partData = Path.Combine(root, "data", "parts", "xilinx", "artix7");
        RejectLinks(partData);
        if (!Directory.Exists(partData) || !Directory.EnumerateFileSystemEntries(partData).Any()) throw Error("VivadoPartDataMissing");
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (roaming.Length == 0) throw Error("VivadoUserConfiguration");
        string userConfig = Path.Combine(roaming, "Xilinx", "Vivado");
        foreach (string directory in new[] { userConfig, Path.Combine(userConfig, "2026.2"), Path.Combine(vivado, "scripts") })
        {
            string init = Path.Combine(directory, "Vivado_init.tcl");
            RejectLinks(init);
            if (File.Exists(init)) throw Error("VivadoStartupScript");
        }
        return CaptureDeployment(root, cancellationToken, poll);
    }

    internal static VivadoInstallationReceipt CaptureDeployment(string root, CancellationToken cancellationToken, Action? poll = null)
    {
        const int maxEntries = 1_000_000;
        const long maxBytes = 64L * 1024 * 1024 * 1024;
        var scanLimit = TimeSpan.FromMinutes(30);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData("chdl.eda.vivado-installation.v2\n"u8);
        int files = 0, directories = 0, links = 0;
        long bytes = 0;
        var watch = Stopwatch.StartNew();
        long lastPollMs = -250;
        // Hash file bytes concurrently and fold each batch into the digest in tree order.
        const int batchSize = 128;
        var batch = new List<TreeEntry>(batchSize);

        void CheckBounds()
        {
            cancellationToken.ThrowIfCancellationRequested();
            long currentMs = watch.ElapsedMilliseconds;
            if (currentMs > scanLimit.TotalMilliseconds) throw Error("VivadoInstallTimeout");
            long previousMs = Interlocked.Read(ref lastPollMs);
            if (poll is null || currentMs - previousMs < 250 ||
                Interlocked.CompareExchange(ref lastPollMs, currentMs, previousMs) != previousMs) return;
            poll();
        }

        void FlushFiles()
        {
            if (batch.Count == 0) return;
            var records = new string[batch.Count];
            try
            {
                Parallel.For(0, batch.Count, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
                    () => ArrayPool<byte>.Shared.Rent(128 * 1024), (index, _, buffer) =>
                    {
                        var member = batch[index];
                        if (member.Path is null)
                        {
                            records[index] = member.Value;
                            return buffer;
                        }
                        CheckBounds();
                        if ((File.GetAttributes(member.Path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                            throw Error("VivadoInstallChanged");
                        using var input = new FileStream(member.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                        long length = input.Length;
                        if (length > maxBytes || Interlocked.Add(ref bytes, length) > maxBytes) throw Error("VivadoInstallLimit");
                        using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        long count = 0;
                        int read;
                        while ((read = input.Read(buffer)) != 0)
                        {
                            CheckBounds();
                            count += read;
                            if (count > length) throw Error("VivadoInstallChanged");
                            fileHash.AppendData(buffer, 0, read);
                        }
                        if (count != length) throw Error("VivadoInstallChanged");
                        string sha = Convert.ToHexStringLower(fileHash.GetHashAndReset());
                        records[index] = $"f\t{length.ToString(CultureInfo.InvariantCulture)}\t{sha}\t{member.Value}\n";
                        return buffer;
                    }, buffer => ArrayPool<byte>.Shared.Return(buffer));
            }
            catch (AggregateException failure)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var first = failure.Flatten().InnerExceptions.First();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
            }
            foreach (string record in records) digest.AppendData(Encoding.UTF8.GetBytes(record));
            batch.Clear();
        }

        void Append(string? path, string value)
        {
            batch.Add(new(path, value));
            if (batch.Count == batchSize) FlushFiles();
        }

        void Visit(string dir, int depth)
        {
            if (depth > 32) throw Error("VivadoInstallLimit");
            // Bound enumeration before sorting, even when a single directory is unusually large.
            FileSystemInfo[] entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().Take(maxEntries + 1)
                .OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
            if (entries.Length > maxEntries - files - directories - links) throw Error("VivadoInstallLimit");
            foreach (FileSystemInfo entry in entries)
            {
                CheckBounds();
                if (files + directories + links >= maxEntries) throw Error("VivadoInstallLimit");
                string item = entry.FullName;
                string path = Path.GetRelativePath(root, item).Replace('\\', '/');
                if (path.Any(char.IsControl)) throw Error("VivadoInstallPath");
                FileAttributes attributes = entry.Attributes;
                if (depth == 0 && path.StartsWith("Vivado/", StringComparison.Ordinal) && Shared.Contains(entry.Name, StringComparer.Ordinal))
                {
                    string name = entry.Name;
                    string? target = entry.LinkTarget;
                    // This exact installer layout maps three names to shared siblings. Hash
                    // the alias and visit its canonical tree via the sibling's own root.
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != (FileAttributes.Directory | FileAttributes.ReparsePoint) ||
                        target?.Replace('\\', '/') != "../" + name)
                        throw Error("VivadoInstallRedirect");
                    Append(null, $"l\t{path}\t../{name}\n");
                    links++;
                    continue;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    bool directoryLink = (attributes & FileAttributes.Directory) != 0;
                    string? target = entry.LinkTarget;
                    if (string.IsNullOrEmpty(target) || target.Any(char.IsControl)) throw Error("VivadoInstallRedirect");
                    string fullTarget = Path.GetFullPath(target, Path.GetDirectoryName(item)!);
                    string logicalTarget = Path.GetRelativePath(root, fullTarget).Replace('\\', '/');
                    bool knownData = path == DataLink && !directoryLink && logicalTarget == DataLink[..^3] + "_ipc.sh";
                    bool localCompiler = path.StartsWith("gnu/", StringComparison.Ordinal) &&
                        (logicalTarget.StartsWith("gnu/", StringComparison.Ordinal) || logicalTarget.StartsWith("Vivado/gnu/", StringComparison.Ordinal));
                    if ((!knownData && !localCompiler) || logicalTarget.Any(char.IsControl)) throw Error("VivadoInstallRedirect");
                    Append(null, $"{(directoryLink ? 'j' : 'l')}\t{path}\t{logicalTarget}\n");
                    links++;
                    continue;
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    directories++;
                    Append(null, "d\t" + path + "\n");
                    Visit(item, depth + 1);
                    continue;
                }
                if ((attributes & FileAttributes.Device) != 0) throw Error("VivadoInstallPath");
                Append(item, path);
                files++;
            }
        }

        CheckBounds();
        RejectLinks(root);
        foreach (string name in Shared)
        {
            if (new DirectoryInfo(Path.Combine(root, "Vivado", name)).LinkTarget is null) throw Error("VivadoInstallRedirect");
        }
        foreach (string name in Payload)
        {
            string directory = Path.Combine(root, name);
            RejectLinks(directory);
            if (!Directory.Exists(directory)) throw Error("VivadoInstallLayout");
            Append(null, $"d\t{name}\n");
            directories++;
            Visit(directory, 0);
        }
        FlushFiles();
        return new(Convert.ToHexStringLower(digest.GetHashAndReset()), files, directories, links, bytes);
    }
}
