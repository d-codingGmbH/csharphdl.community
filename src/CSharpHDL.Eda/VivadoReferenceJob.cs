using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.EdaJobFiles;
using static CSharpHDL.Eda.VivadoCalibrationJob;
using static CSharpHDL.Eda.VivadoReferencePlan;

namespace CSharpHDL.Eda;

public sealed record VivadoReferenceStage(string Name, int? ToolExit, IReadOnlyList<EdaJobArtifact> Inputs,
    IReadOnlyList<EdaJobArtifact> Outputs);

public sealed record VivadoReferenceStatus(string PlanHash, Guid Attempt, string State, string Code, string? Stage, long ElapsedMs);

public sealed record VivadoReferenceRun(string PlanHash, Guid Attempt, VivadoInstallationReceipt Installation,
    string State, string Code, IReadOnlyList<VivadoReferenceStage> Stages, VivadoReferenceMetrics? Metrics)
{
    public bool PhysicalQualified => false;
    public bool ProgrammingAuthority => false;
}

/// <summary>Runs the fixed reference stages in fresh, isolated directories with pinned stage boundaries.</summary>
public static class VivadoReferenceJob
{
    public static async Task<VivadoReferenceRun> StartAsync(VivadoReferencePlan plan, string root, string launcher,
        string executable, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!IsSupportedHost()) throw Error("VivadoHostUnqualified");
        cancellationToken.ThrowIfCancellationRequested();
        root = FullPath(root);
        (launcher, executable) = BindTools(launcher, executable, cancellationToken);
        string installationRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(launcher)))!;
        if (root.Equals(installationRoot, StringComparison.OrdinalIgnoreCase) ||
            root.StartsWith(installationRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw Error("VivadoWorkInsideInstallation");
        CanonicalJson.VerifyIntegrity(plan.Document);
        string expectedClosure = plan.Document.GetProperty("installation").GetProperty("expectedClosureSha256").GetString()!;
        using var slot = AcquireToolSlot();
        if (Directory.Exists(root) || File.Exists(root)) throw Error("VivadoWorkRootExists");
        VivadoInstallationReceipt closure = VivadoInstallation.Capture(launcher, executable, cancellationToken);
        if (closure.Sha256 != expectedClosure) throw Error("VivadoInstallIdentity");

        Directory.CreateDirectory(root);
        using var owner = new FileStream(Path.Combine(root, "owner.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        File.WriteAllText(Path.Combine(root, "plan.json"), CanonicalJson.Canonical(plan.Document));
        var stageReceipts = new List<VivadoReferenceStage>();
        var produced = new Dictionary<string, (string Directory, EdaJobArtifact Artifact)>(StringComparer.Ordinal);
        var attempt = Guid.NewGuid();
        var watch = Stopwatch.StartNew();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = cancel.Token;
        string? activeStage = null;
        VivadoReferenceMetrics? metrics = null;

        void Record(string state, string code) => WriteStatus(root,
            new VivadoReferenceStatus(plan.Identity, attempt, state, code, activeStage, watch.ElapsedMilliseconds));

        void Poll()
        {
            PollCancellation(root, attempt, cancel);
            MeasureWorkspace(root);
        }

        void VerifyReports()
        {
            var reports = produced.Where(entry => entry.Key.StartsWith("reports/", StringComparison.Ordinal))
                .ToDictionary(entry => entry.Key[8..], entry => ReadReport(entry.Value.Directory, entry.Value.Artifact, token), StringComparer.Ordinal);
            metrics = VivadoReferenceReports.Read(reports);
            if (!metrics.MeetsTiming) throw Error("VivadoTimingUnmet");
            if (!metrics.MeetsResources) throw Error("VivadoResourceLimit");
        }

        VivadoReferenceRun Finish(string state, string code)
        {
            var result = new VivadoReferenceRun(plan.Identity, attempt, closure, state, code, stageReceipts.AsReadOnly(), metrics);
            using var receipt = new FileStream(Path.Combine(root, "receipt.json"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            JsonSerializer.Serialize(receipt, result, Json);
            receipt.Flush();
            Record(state, code);
            return result;
        }

        Record("Running", "VivadoReferenceStarted");
        try
        {
            foreach (JsonElement stage in plan.Document.GetProperty("stages").EnumerateArray())
            {
                Poll();
                _ = BindTools(launcher, executable, token);
                string name = stage.GetProperty("name").GetString()!;
                if (name == "pack") VerifyReports();
                activeStage = name;
                Record("Running", "VivadoReferenceStageStarted");
                string work = Path.Combine(root, name);
                Directory.CreateDirectory(work);
                var inputs = new List<EdaJobArtifact>();
                var outputs = new List<EdaJobArtifact>();
                int? exit = null;

                void Write(string logical, string actual, string text)
                {
                    string path = Path.Combine(work, actual);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    byte[] bytes = Encoding.UTF8.GetBytes(text);
                    using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(bytes);
                    EdaJobArtifact current = ReadArtifact(work, actual, token);
                    if (current.Sha256 != Hash(bytes) || current.Bytes != bytes.Length) throw Error("VivadoStageInputChanged");
                    inputs.Add(current with { LogicalPath = logical });
                }

                try
                {
                    string script = stage.GetProperty("script").GetString()!;
                    Write(script, "stage.tcl", plan.Material[script]);
                    foreach (JsonElement input in stage.GetProperty("inputArtifacts").EnumerateArray())
                    {
                        string logical = input.GetString()!;
                        if (plan.Material.TryGetValue(logical, out string? text))
                        {
                            Write(logical, logical, text);
                            continue;
                        }
                        var previous = produced[logical];
                        string path = Path.Combine(work, logical);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        File.Copy(Path.Combine(previous.Directory, logical), path, overwrite: false);
                        EdaJobArtifact current = ReadArtifact(work, logical, token);
                        if (current != previous.Artifact) throw Error("VivadoStageInputChanged");
                        inputs.Add(current);
                    }
                    string[] declared = stage.GetProperty("outputArtifacts").EnumerateArray().Select(o => o.GetString()!).ToArray();
                    foreach (var output in declared) Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(work, output))!);
                    Poll();
                    exit = await VivadoWindowsProcess.RunAsync(launcher, work, TimeSpan.FromMinutes(4), Poll, token).ConfigureAwait(false);
                    outputs.Add(ReadArtifact(work, "stdout.txt", token));
                    outputs.Add(ReadArtifact(work, "stderr.txt", token));
                    if (exit != 0) throw Error("VivadoNonzeroExit");
                    foreach (EdaJobArtifact input in inputs)
                    {
                        string actual = input.LogicalPath == script ? "stage.tcl" : input.LogicalPath;
                        if (ReadArtifact(work, actual, token) with { LogicalPath = input.LogicalPath } != input)
                            throw Error("VivadoStageInputChanged");
                    }
                    foreach (string output in declared)
                    {
                        EdaJobArtifact artifact = ReadArtifact(work, output, token);
                        produced.Add(output, (work, artifact));
                        outputs.Add(artifact);
                    }
                }
                finally
                {
                    stageReceipts.Add(new(name, exit, inputs.AsReadOnly(), outputs.AsReadOnly()));
                }
            }
            activeStage = "verification";
            Record("Running", "VivadoReferenceVerificationStarted");
            if (VivadoInstallation.Capture(launcher, executable, token, () => PollCancellation(root, attempt, cancel)) != closure)
                throw Error("VivadoInstallChanged");
            Poll();
            VerifyReports();
            if (produced.TryGetValue(BitstreamPath, out var bitstream))
            {
                if (ReadArtifact(bitstream.Directory, BitstreamPath, token) != bitstream.Artifact)
                    throw Error("VivadoArtifactChanged");
                return Finish("Completed", "VivadoArtyReferenceBitstreamVerified");
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Finish("Cancelled", "VivadoCancellationConfirmed");
        }
        catch (EdaJobException failure)
        {
            return Finish("Failed", failure.Code);
        }
        catch (Exception failure) when (failure is DecoderFallbackException or RegexMatchTimeoutException)
        {
            return Finish("Failed", "VivadoReportMalformed");
        }
        catch (IOException)
        {
            return Finish("Failed", "VivadoWorkIo");
        }
        return Finish("Completed", "VivadoReferenceReportsVerified");
    }

    public static VivadoReferenceStatus Status(string root)
    {
        root = FullPath(root);
        using var file = Open("status.json", 32768);
        var result = JsonSerializer.Deserialize<VivadoReferenceStatus>(file, Json) ?? throw Error("VivadoStatusShape");
        using var plan = Open("plan.json", VivadoReferencePlan.LargePlanBytes);
        using var document = JsonDocument.Parse(plan);
        CanonicalJson.VerifyIntegrity(document.RootElement);
        string? schema = document.RootElement.GetProperty("schema").GetString();
        if (schema is not (VivadoReferencePlan.ReferenceSchema or VivadoReferencePlan.LargeSourceSchema) ||
            (schema == VivadoReferencePlan.ReferenceSchema && plan.Length > VivadoReferencePlan.ReferencePlanBytes) ||
            result.PlanHash != CanonicalJson.Hash(document.RootElement) || result.Attempt == Guid.Empty ||
            result.State is not ("Running" or "Completed" or "Cancelled" or "Failed")) throw Error("VivadoStatusShape");
        return result.State != "Running" || OwnerIsLive(root) ? result : result with { State = "Interrupted", Code = "VivadoOwnerLost" };

        FileStream Open(string name, int limit)
        {
            string path = Path.Combine(root, name);
            RejectLinks(path);
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 0 && stream.Length <= limit) return stream;
            stream.Dispose();
            throw Error("VivadoStatusShape");
        }
    }

    public static void Cancel(string root, Guid attempt)
    {
        var status = Status(root);
        if (status.Attempt != attempt || status.State != "Running") throw Error("VivadoJobNotRunning");
        RequestCancellation(root, attempt);
    }

    private static string ReadReport(string stage, EdaJobArtifact artifact, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string path = Path.Combine(stage, artifact.LogicalPath);
        RejectLinks(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (artifact.Bytes != input.Length || input.Length is <1 or >2_097_152) throw Error("VivadoReportMissingOrOversize");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1 || Hash(bytes) != artifact.Sha256) throw Error("VivadoArtifactChanged");
        return new UTF8Encoding(false, true).GetString(bytes);
    }
}
