using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;

namespace CSharpHDL.Eda;

/// <summary>Trusted fresh scanner result. One entry per matching USB interface; no private locator is exported.</summary>
public sealed record Ecp5SramProbe(string DeviceId, string ConnectionEpoch, string DeviceEvidenceHash,
    string Idcode, ushort VendorId, ushort ProductId, int InterfaceNumber, string Transport);

/// <summary>Selected macOS openFPGALoader adapter. Construction/discovery never programs; only ProgramAsync does.</summary>
public sealed class Ecp5SramProgrammer : IEdaHardwareProgrammerAdapter
{
    public const string ProgrammerHash = "535dce80c16c81084458442917d9836b8e3871416739b89aae41329a69fd5330";
    public const string ProgrammerSource = "befbab4f646207dbaf1daf8b144dd980ad283dd5";
    public const string SelectedIdcode = "0x41112043";
    private const ushort Vid = 0x0d28, Pid = 0x0204;
    private readonly EdaDocument registeredInventory;
    private readonly Dictionary<string, string> artifactPaths;
    private readonly EdaLocalWorker programmer;
    private readonly EdaJobOptions options;
    private readonly Func<CancellationToken, IReadOnlyList<Ecp5SramProbe>> scan;
    private readonly Action<CancellationToken> validateInstallationAndAcceptedLineage;

    /// <param name="trustedInventory">Independently registered accepted target/lineage, never the caller's request inventory.</param>
    /// <param name="artifactPaths">Private registered candidate-to-file map, outside portable wire data.</param>
    /// <param name="scan">Trusted current complete VID/PID cohort scanner, including HID and bulk interfaces.</param>
    /// <param name="validateInstallationAndAcceptedLineage">Trusted registration must authenticate the full pinned programmer/runtime closure and every accepted board/artifact/source/configuration/constraint/goal parentage input. It must honor cancellation.</param>
    public Ecp5SramProgrammer(EdaDocument trustedInventory, IReadOnlyDictionary<string, string> artifactPaths,
        EdaLocalWorker programmer, EdaJobOptions options,
        Func<CancellationToken, IReadOnlyList<Ecp5SramProbe>> scan,
        Action<CancellationToken> validateInstallationAndAcceptedLineage)
    {
        ArgumentNullException.ThrowIfNull(trustedInventory); ArgumentNullException.ThrowIfNull(artifactPaths);
        ArgumentNullException.ThrowIfNull(programmer); ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scan); ArgumentNullException.ThrowIfNull(validateInstallationAndAcceptedLineage);
        if (trustedInventory.Schema != "chdl.eda.hardware.inventory.v1" ||
            programmer.ExecutableHash != ProgrammerHash || programmer.Arguments.Count != 0 ||
            !Path.IsPathFullyQualified(programmer.Executable) || !Path.IsPathFullyQualified(options.PythonExecutable))
            throw Error("SramRegistration");
        registeredInventory = EdaHardwareWire.Parse(trustedInventory.Data);
        this.artifactPaths = new(artifactPaths, StringComparer.Ordinal);
        var candidates = registeredInventory.Data.GetProperty("artifacts").EnumerateArray()
            .Select(a => S(a, "candidateId")).ToHashSet(StringComparer.Ordinal);
        if (!candidates.SetEquals(this.artifactPaths.Keys) || this.artifactPaths.Values.Any(p => !Path.IsPathFullyQualified(p)))
            throw Error("SramArtifactRegistration");
        this.programmer = programmer with { Arguments = Array.Empty<string>(), TrustedFiles = programmer.TrustedFiles is null
            ? null : new Dictionary<string, string>(programmer.TrustedFiles, StringComparer.Ordinal) };
        this.options = options with { Workers = Array.Empty<EdaLocalWorker>() };
        this.scan = scan; this.validateInstallationAndAcceptedLineage = validateInstallationAndAcceptedLineage;
    }

    public EdaDocument Revalidate(EdaDocument request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsMacOS() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64)
            throw Error("SramHostUnqualified");
        if (request.Schema != "chdl.eda.hardware.request.v1" || S(request.Data, "operation") != "program")
            throw Error("SramOperation");
        validateInstallationAndAcceptedLineage(token);
        if (Ecp5JobRegistration.FileHash(programmer.Executable, 134217728, token) != ProgrammerHash ||
            Ecp5JobRegistration.FileHash(options.PythonExecutable, 134217728, token) != options.PythonHash)
            throw Error("SramExecutableChanged");
        foreach (var file in programmer.TrustedFiles ?? new Dictionary<string, string>())
            if (Ecp5JobRegistration.FileHash(file.Key, 1048576, token) != file.Value) throw Error("SramClosureChanged");

        var observed = SelectPhysicalProbeCohort(scan(token) ?? throw Error("SramDiscoveryUnavailable"));
        var inventory = JsonNode.Parse(registeredInventory.Data.GetRawText())!.AsObject();
        inventory.Remove("recordIntegrity");
        foreach (var row in inventory["devices"]!.AsArray())
        {
            var target = row!["target"]!.AsObject();
            if (target["deviceId"]!.GetValue<string>() != observed.DeviceId ||
                target["deviceModel"]!.GetValue<string>() != "lfe5u-45f" || target["package"]!.GetValue<string>() != "cabga381" ||
                target["speedGrade"]!.GetValue<string>() != "6" || target["mode"]!.GetValue<string>() != "VolatileSram" ||
                target["programmerExecutableHash"]!.GetValue<string>() != ProgrammerHash)
                throw Error("SramRegisteredTargetUnavailable");
            target["connectionEpoch"] = observed.ConnectionEpoch;
            target["deviceEvidenceHash"] = observed.DeviceEvidenceHash;
            target["idcode"] = observed.Idcode;
        }
        foreach (var row in inventory["artifacts"]!.AsArray())
        {
            token.ThrowIfCancellationRequested();
            var artifact = row!["artifact"]!.AsObject();
            byte[] bytes = Read(artifactPaths[row["candidateId"]!.GetValue<string>()], 16777216);
            if (bytes.LongLength != artifact["bytes"]!.GetValue<long>() || Hash(bytes) != artifact["sha256"]!.GetValue<string>())
                throw Error("SramArtifactChanged");
        }
        var fresh = EdaHardwareWire.Parse(CanonicalJson.Seal(CanonicalJson.Parse(inventory.ToJsonString())));
        EdaHardwareWire.ValidateSelection(request, fresh);
        token.ThrowIfCancellationRequested();
        return fresh;
    }

    internal static Ecp5SramProbe SelectPhysicalProbeCohort(IReadOnlyList<Ecp5SramProbe> probes)
    {
        ArgumentNullException.ThrowIfNull(probes);
        if (probes.Count > 64) throw Error("SramDiscoveryLimit");
        var cohort = probes.Where(p => p.VendorId == Vid && p.ProductId == Pid).ToArray();
        if (cohort.Length == 0) throw Error("SramDeviceUnavailable");
        if (cohort.Length > 2) throw Error("SramAmbiguousProbe");
        if (cohort.Any(p => p.InterfaceNumber is < 0 or > 255 || p.Idcode != SelectedIdcode ||
            p.Transport is not ("CMSIS-DAP-v1-HID" or "CMSIS-DAP-v2-USB") ||
            string.IsNullOrWhiteSpace(p.DeviceId) || string.IsNullOrWhiteSpace(p.ConnectionEpoch) || string.IsNullOrWhiteSpace(p.DeviceEvidenceHash)))
            throw Error("SramUnsupportedProbe");
        var hid = cohort.Where(p => p.Transport == "CMSIS-DAP-v1-HID").ToArray();
        var bulk = cohort.Where(p => p.Transport == "CMSIS-DAP-v2-USB").ToArray();
        if (hid.Length == 0 && cohort.Length == 1) throw Error("SramUnsupportedProbe");
        if (hid.Length != 1 || bulk.Length > 1 || cohort.Select(p => p.InterfaceNumber).Distinct().Count() != cohort.Length)
            throw Error("SramAmbiguousProbe");
        var observed = hid[0];
        if (cohort.Any(p => p.DeviceId != observed.DeviceId || p.ConnectionEpoch != observed.ConnectionEpoch ||
            p.DeviceEvidenceHash != observed.DeviceEvidenceHash))
            throw Error("SramAmbiguousProbe");
        // Pinned bulk selection precedes HID fallback. Both interfaces must belong to this one physical device.
        // cable-index is an HID interface number, not a physical probe selector, so no such argument is supplied.
        return observed;
    }

    public async Task<EdaHardwareProgramExecution> ProgramAsync(EdaDocument request, string actionDirectory, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw Error("SramHostUnqualified");
        // The application journals EffectStarted and holds the exclusive target lease before this entry.
        Revalidate(request, token);
        if (!Path.IsPathFullyQualified(actionDirectory)) throw Error("SramActionDirectory");
        RejectLinks(actionDirectory);
        string control = Path.Combine(actionDirectory, "control"), work = Path.Combine(actionDirectory, "work");
        foreach (string directory in new[] { control, work })
        {
            RejectLinks(directory);
            if (!Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any()) throw Error("SramFreshActionDirectory");
        }
        Regular(Path.Combine(actionDirectory, ".session"));
        string source = artifactPaths[S(request.Data, "artifactCandidateId")], bitstream = Path.Combine(work, "design.bit");
        byte[] bytes = Read(source, 16777216);
        var artifact = request.Data.GetProperty("artifact");
        if (bytes.LongLength != artifact.GetProperty("bytes").GetInt64() || Hash(bytes) != S(artifact, "sha256")) throw Error("SramArtifactChanged");
        using (var f = new FileStream(bitstream, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(bytes); f.Flush(true); }
        File.SetUnixFileMode(bitstream, UnixFileMode.UserRead);
        string scratch = Path.Combine(actionDirectory, "scratch");
        RejectLinks(scratch);
        if (Directory.Exists(scratch) || File.Exists(scratch)) throw Error("SramFreshScratch");
        Directory.CreateDirectory(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var declared = request.Data.GetProperty("limits");
        int outputLimit = declared.GetProperty("maxOutputBytes").GetInt32();
        int streamLimit = Math.Max(1, outputLimit / 2);
        var limits = CanonicalJson.Parse(JsonSerializer.Serialize(new
        {
            wallTimeMs = declared.GetProperty("wallTimeMs").GetInt32(), terminateMs = declared.GetProperty("terminateMs").GetInt32(),
            processCount = 4, memoryBytes = 268435456, storageBytes = bytes.LongLength + outputLimit,
            stdoutBytes = streamLimit, stderrBytes = streamLimit
        }));
        string[] arguments = ["--cable", "cmsisdap", "--vid", Vid.ToString(CultureInfo.InvariantCulture),
            "--pid", Pid.ToString(CultureInfo.InvariantCulture), "--write-sram", "--verbose", "--freq", "1000000", bitstream];
        var worker = programmer with { Arguments = arguments };
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = "/usr/bin:/bin", ["TMPDIR"] = scratch,
            ["XDG_CONFIG_HOME"] = Path.Combine(scratch, "config"), ["XDG_CACHE_HOME"] = Path.Combine(scratch, "cache"),
            ["XDG_DATA_HOME"] = Path.Combine(scratch, "data")
        };
        // Re-read actual device/tool/parentage immediately before the guarded spawn.
        Revalidate(request, token);
        if (Hash(Read(bitstream, 16777216)) != S(artifact, "sha256")) throw Error("SramCopiedArtifactChanged");
        var result = await EdaJobProcess.RunCommand(options, worker, control, work, limits,
            new HashSet<string>(StringComparer.Ordinal) { "design.bit" }, token, environment, scratch, 1048576);
        bool terminated = result.Code != "GuardianLost";
        if ((long)result.Output.Length + result.Error.Length > outputLimit)
            return new("OutputLimit", result.ExitCode, result.Output, result.Error, false, terminated);
        bool complete = result.Code == "ProcessCompleted" && result.ExitCode == 0 &&
            Hash(Read(bitstream, 16777216)) == S(artifact, "sha256") && HasVerifiedSramCompletion(result.Output, result.Error);
        return new(complete ? "ProgrammerCompleted" : result.Code == "ProcessCompleted" ? "ProgrammerCompletionUnverified" : result.Code,
            result.ExitCode, result.Output, result.Error, complete, terminated);
    }

    /// <summary>Pinned-source completion interpretation; configuration status is not measured design behavior or full bitstream readback.</summary>
    public static bool HasVerifiedSramCompletion(byte[] stdout, byte[] stderr)
    {
        if (stdout.Length > 16777216 || stderr.Length > 16777216) return false;
        string output, error;
        try
        {
            var utf8 = new UTF8Encoding(false, true);
            output = Regex.Replace(utf8.GetString(stdout), "\u001b\\[[0-9;]*m", "", RegexOptions.CultureInvariant).Replace('\r', '\n');
            error = Regex.Replace(utf8.GetString(stderr), "\u001b\\[[0-9;]*m", "", RegexOptions.CultureInvariant).Replace('\r', '\n');
        }
        catch (DecoderFallbackException) { return false; }
        if (output.Contains('\u001b') || error.Contains('\u001b')) return false;
        // Pinned verbose CMSIS-DAP may report unavailable informational strings on stderr.
        foreach (string line in error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!Regex.IsMatch(line, "^(VID|PID|serial number|firmware version|target device vendor|target device name|hardware capabilities|test domain timer parameter|SWO trace buffer size|max packet cnt|max packet size) : NA$", RegexOptions.CultureInvariant))
                return false;
        string[] required = ["(?m)^write to ram$", "Parse file: *DONE", "(?m)^IDCode : 41112043$",
            "Enable configuration: *DONE", "SRAM erase: *DONE", "Loading: *\\[[= ]+\\] +100\\.00%\\s+Done", "Disable configuration: *DONE"];
        int next = 0;
        foreach (string pattern in required)
        {
            var match = Regex.Match(output[next..], pattern, RegexOptions.CultureInvariant);
            if (!match.Success) return false;
            next += match.Index + match.Length;
        }
        int finalStatus = output.LastIndexOf("displayReadReg\n", StringComparison.Ordinal);
        if (finalStatus < next) return false;
        string[] status = output[(finalStatus + "displayReadReg\n".Length)..].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return status.Contains("Done Flag", StringComparer.Ordinal) && status.Contains("BSE Error Code", StringComparer.Ordinal) &&
            status.Contains("No err", StringComparer.Ordinal) && !status.Any(line => line is "ISC Enable" or "Busy Flag" or "Fail Flag" or
                "ID ERR" or "CMD ERR" or "CRC ERR" or "Preamble ERR" or "Abort ERR" or "Overflow ERR" or "SDM EOF");
    }

    private static string S(JsonElement d, string key) => d.GetProperty(key).GetString()!;
}
