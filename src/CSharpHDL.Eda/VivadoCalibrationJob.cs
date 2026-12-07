using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

public sealed record VivadoCalibrationStatus(string PlanHash, Guid Attempt, string State, string Code,
    int? ToolExit, long ElapsedMs, IReadOnlyList<EdaJobArtifact> Artifacts);

/// <summary>Product-owned execution of the measured Arty calibration fixture.</summary>
public static class VivadoCalibrationJob
{
    private const string LauncherHash = "c39fc8e43eaa778f56c371a7c5b274013c628d28d2e9cc787b5cce20304769e5";
    private const string ExecutableHash = "81bd2137db71bf73857ee7222bb189359bf596e7ac92044ed2796cdc5f25cd06";
    private const int HostBuild = 26300;
    private const long WorkspaceBytes = 256 * 1024 * 1024;
    private const long LogBytes = 4 * 1024 * 1024;
    private const int StageMilliseconds = 180_000;
    private static readonly (string Name, string Resource)[] Inputs =
        [("stage.tcl", "Vivado.Calibration.tcl"), ("counter.v", "Vivado.Calibration.v"),
         ("counter.xdc", "Vivado.Calibration.xdc")];
    private static readonly string[] Outputs =
        ["stdout.txt", "stderr.txt", "reports/mapped.dcp", "reports/mapped-utilization.rpt", "reports/routed.dcp",
         "reports/route-status.rpt", "reports/routed-utilization.rpt", "reports/timing-summary.rpt",
         "reports/timing-coverage.rpt", "reports/exceptions.rpt"];

    public static JsonElement Describe(bool stagedFailure = false)
    {
        var files = Inputs.Select(input => new { path = input.Name, bytes = Material(input, stagedFailure) })
            .Select(input => new { input.path, length = input.bytes.Length, sha256 = Hash(input.bytes) }).ToArray();
        return CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new
        {
            schema = "chdl.eda.vivado-counter-job-plan.v1",
            purpose = stagedFailure ? "Counter calibration failure control" : "Counter calibration",
            target = "xc7a100tcsg324-1",
            top = "timing_fixture",
            host = new { os = "Windows", architecture = "x64", build = HostBuild },
            tool = new { vivadoBuild = 6713330, executableSha256 = ExecutableHash, launcherSha256 = LauncherHash },
            constraints = new { clock = "root", periodPs = 10000, setupUncertaintyPs = 600, holdUncertaintyPs = 600 },
            arguments = new[] { "-mode", "batch", "-nolog", "-nojournal", "-source", "stage.tcl" },
            inputs = files,
            expectedToolOutcome = stagedFailure ? "NonzeroExit" : "ReportsProduced",
            outputs = stagedFailure ? Outputs[..2] : Outputs,
            observations = new { mapped = "reports/mapped.dcp", routed = "reports/routed.dcp", timing = "reports/timing-summary.rpt" },
            limits = new { workspaceBytes = WorkspaceBytes, logBytes = LogBytes, stageMilliseconds = StageMilliseconds },
            databaseClosureVerified = false,
            physicalQualified = false,
            programmingAuthority = false
        })));
    }

    public static async Task<VivadoCalibrationStatus> StartAsync(string root, string launcher, string executable,
        bool stagedFailure = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSupportedHost()) throw Error("VivadoHostUnqualified");
        root = FullPath(root);
        (launcher, executable) = BindTools(launcher, executable, cancellationToken);
        using var slot = AcquireToolSlot();
        if (File.Exists(root) || Directory.Exists(root)) throw Error("VivadoWorkRootExists");
        Directory.CreateDirectory(root);
        using var owner = new FileStream(Path.Combine(root, "owner.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

        var plan = Describe(stagedFailure);
        string planHash = CanonicalJson.Hash(plan);
        File.WriteAllText(Path.Combine(root, "plan.json"), CanonicalJson.Canonical(plan));
        string work = Path.Combine(root, "work");
        Directory.CreateDirectory(work);
        foreach (var input in Inputs) File.WriteAllBytes(Path.Combine(work, input.Name), Material(input, stagedFailure));
        RejectLinks(work);
        Guid attempt = Guid.NewGuid();
        var watch = Stopwatch.StartNew();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int? nativeExit = null;

        VivadoCalibrationStatus Record(string state, string code, IReadOnlyList<EdaJobArtifact>? artifacts = null)
        {
            var result = new VivadoCalibrationStatus(planHash, attempt, state, code, nativeExit, watch.ElapsedMilliseconds, artifacts ?? []);
            WriteStatus(root, result);
            return result;
        }

        void Poll()
        {
            PollCancellation(root, attempt, cancel);
            MeasureWorkspace(work);
        }

        Record("Running", "VivadoCalibrationStarted");
        try
        {
            Poll();
            nativeExit = await VivadoWindowsProcess.RunAsync(launcher, work, TimeSpan.FromMilliseconds(StageMilliseconds), Poll, cancel.Token)
                .ConfigureAwait(false);
            Poll();
            CheckIdentity(launcher, LauncherHash, cancel.Token);
            CheckIdentity(executable, ExecutableHash, cancel.Token);
            foreach (var input in Inputs) CheckIdentity(Path.Combine(work, input.Name), Hash(Material(input, stagedFailure)), cancel.Token);
            if (nativeExit != 0) return Record("Failed", "VivadoNonzeroExit");
            if (stagedFailure) return Record("Failed", "VivadoFailureControlUnexpectedExit");
            var artifacts = Outputs.Select(path => ReadArtifact(work, path, cancel.Token)).ToArray();
            return Record("Completed", "VivadoCalibrationReportsProduced", artifacts);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Record("Cancelled", "VivadoCancellationConfirmed");
        }
        catch (EdaJobException failure)
        {
            return Record("Failed", failure.Code);
        }
        catch (IOException)
        {
            return Record("Failed", "VivadoWorkIo");
        }
    }

    public static VivadoCalibrationStatus Status(string root)
    {
        root = FullPath(root);
        string path = Path.Combine(root, "status.json");
        RejectLinks(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > 32768) throw Error("VivadoStatusShape");
        var status = JsonSerializer.Deserialize<VivadoCalibrationStatus>(file, Json) ?? throw Error("VivadoStatusShape");
        if ((status.PlanHash != CanonicalJson.Hash(Describe()) && status.PlanHash != CanonicalJson.Hash(Describe(stagedFailure: true))) || status.Attempt == Guid.Empty ||
            status.State is not ("Running" or "Completed" or "Cancelled" or "Failed")) throw Error("VivadoStatusShape");
        if (status.State != "Running") return status;
        return OwnerIsLive(root) ? status : status with { State = "Interrupted", Code = "VivadoOwnerLost" };
    }

    internal static bool OwnerIsLive(string root)
    {
        string ownerPath = Path.Combine(root, "owner.lock");
        RejectLinks(ownerPath);
        try
        {
            using var owner = new FileStream(ownerPath, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException failure) when (OperatingSystem.IsWindows() && (failure.HResult & 0xffff) == 32)
        {
            return true;
        }
    }

    public static void Cancel(string root, Guid attempt)
    {
        var status = Status(root);
        if (status.Attempt != attempt || status.State != "Running") throw Error("VivadoJobNotRunning");
        RequestCancellation(root, attempt);
    }

    internal static void WriteStatus<T>(string root, T status)
    {
        string path = Path.Combine(root, "status.json");
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, status, Json);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static void PollCancellation(string root, Guid attempt, CancellationTokenSource cancel)
    {
        string request = Path.Combine(root, "cancel.request");
        if (File.Exists(request))
        {
            RejectLinks(request);
            using var file = new FileStream(request, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (ReadAttempt(file) == attempt) cancel.Cancel();
        }
        cancel.Token.ThrowIfCancellationRequested();
    }

    internal static void RequestCancellation(string root, Guid attempt)
    {
        string request = Path.Combine(FullPath(root), "cancel.request");
        RejectLinks(request);
        string temporary = request + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(attempt.ToByteArray());
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, request);
        }
        catch (IOException) when (File.Exists(request))
        {
            // A concurrent request may already own the same cancellation marker.
            using var file = new FileStream(request, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (ReadAttempt(file) != attempt) throw;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static Guid ReadAttempt(Stream source)
    {
        if (source.Length != 16) throw Error("VivadoCancelShape");
        Span<byte> buffer = stackalloc byte[16];
        source.ReadExactly(buffer);
        return new Guid(buffer);
    }

    [System.Runtime.Versioning.SupportedOSPlatformGuard("windows")]
    internal static bool IsSupportedHost() => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        Environment.OSVersion.Version.Build == HostBuild;

    internal static (string Launcher, string Executable) BindTools(string launcher, string executable, CancellationToken token)
    {
        launcher = FullPath(launcher);
        executable = FullPath(executable);
        if (Path.GetFileName(launcher) != "vivado.bat" || Path.GetFileName(executable) != "vivado.exe" ||
            launcher.IndexOfAny(['%', '"', '\r', '\n']) >= 0)
            throw Error("VivadoToolPath");
        string bin = Path.GetDirectoryName(launcher)!;
        if (!executable.StartsWith(Path.TrimEndingDirectorySeparator(bin) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw Error("VivadoToolPath");
        CheckIdentity(launcher, LauncherHash, token);
        CheckIdentity(executable, ExecutableHash, token);
        return (launcher, executable);
    }

    internal static FileStream AcquireToolSlot()
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CSharpHDL", "VivadoCalibration");
        RejectLinks(directory);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "execution.lock");
        RejectLinks(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal static string FullPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw Error("VivadoAbsolutePathRequired");
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':'))
            throw Error("VivadoLocalPathRequired");
        RejectLinks(full);
        return full;
    }

    private static byte[] Material((string Name, string Resource) input, bool stagedFailure)
    {
        if (stagedFailure && input.Name == "stage.tcl")
            return "read_verilog counter.v\nerror CHDL_STAGED_FAILURE_CONTROL\n"u8.ToArray();
        using var source = typeof(VivadoCalibrationJob).Assembly.GetManifestResourceStream(input.Resource) ?? throw Error("VivadoFixtureResource");
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static void CheckIdentity(string path, string hash, CancellationToken cancellationToken)
    {
        if (ReadArtifact(Path.GetDirectoryName(path)!, Path.GetFileName(path), cancellationToken).Sha256 != hash)
            throw Error("VivadoIdentityMismatch");
    }

    internal static EdaJobArtifact ReadArtifact(string root, string path, CancellationToken token)
    {
        string full = Path.Combine(root, path);
        RejectLinks(full);
        if (!File.Exists(full)) throw Error("VivadoMissingArtifact");
        using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        long bytes = input.Length;
        long maximum = path is "stdout.txt" or "stderr.txt" ? LogBytes : WorkspaceBytes;
        if (bytes > maximum || (bytes == 0 && path != "stderr.txt")) throw Error("VivadoArtifactLength");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long count = 0;
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            count += read;
            if (count > bytes) throw Error("VivadoArtifactChanged");
            hash.AppendData(buffer, 0, read);
        }
        if (count != bytes) throw Error("VivadoArtifactChanged");
        return new(path, Convert.ToHexStringLower(hash.GetHashAndReset()), bytes);
    }

    internal static void MeasureWorkspace(string work)
    {
        long size = 0;
        int entries = 0;
        void Scan(string directory, int depth)
        {
            if (depth >= 16) throw Error("VivadoWorkspaceDepth");
            foreach (string item in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++entries > 4096) throw Error("VivadoWorkspaceEntries");
                if (!File.Exists(item) && !Directory.Exists(item)) continue;
                RejectLinks(item);
                try
                {
                    if (Directory.Exists(item)) Scan(item, depth + 1);
                    else
                    {
                        long bytes = new FileInfo(item).Length;
                        size += bytes;
                        if (size > WorkspaceBytes || (item.EndsWith(".txt", StringComparison.Ordinal) && bytes > LogBytes))
                            throw Error("VivadoWorkspaceLimit");
                    }
                }
                catch (FileNotFoundException) { /* Vivado removed its own temporary file. */ }
                catch (DirectoryNotFoundException) when (!Directory.Exists(item)) { }
            }
        }
        Scan(work, 0);
    }
}
