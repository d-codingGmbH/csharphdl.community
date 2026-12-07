using System.Text.Json;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public interface IEdaHardwareMeasurementAdapter
{
    EdaDocument Revalidate(EdaDocument request, CancellationToken token);
    Task<EdaHardwareMeasurementExecution> CaptureAsync(EdaDocument request, string actionDirectory, CancellationToken token);
}
public sealed record EdaHardwareMeasurementExecution(string Code, byte[] RawCapture, byte[] Samples, long SampleRateHz,
    JsonElement Metadata, bool AcquisitionCompleted, bool TerminationConfirmed);
public sealed record EdaHardwareObservationPayload(byte[] RawCapture, byte[] Samples, long SampleRateHz, JsonElement Metadata);

/// <summary>Separate explicit acquisition. Its port has no programmer, reset or power operation.</summary>
public sealed class EdaHardwareMeasurement
{
    private readonly EdaHardwareProgrammer journal;
    public EdaHardwareMeasurement(EdaHardwareProgrammerOptions options, IEdaHardwareMeasurementAdapter capture,
        Func<string, EdaHardwareActionRecord?> readRetainedProgramReceipt)
    {
        ArgumentNullException.ThrowIfNull(capture); ArgumentNullException.ThrowIfNull(readRetainedProgramReceipt);
        journal = new(options, new CapturePort(capture, readRetainedProgramReceipt), "measure");
    }
    public Task<EdaHardwareActionRecord> MeasureAsync(EdaDocument request, EdaHardwareAuthorization permission, CancellationToken token = default) =>
        journal.MeasureAsync(request, permission, token);
    public EdaHardwareActionRecord? Status(Guid actionId) => journal.Status(actionId);
    public EdaJobArtifactPage Artifacts(Guid actionId, int offset, int limit) => journal.Artifacts(actionId, offset, limit);
    public EdaHardwareBytes ReadArtifact(Guid actionId, string name, long offset, int limit) => journal.ReadArtifact(actionId, name, offset, limit);
    public EdaHardwareActionRecord Recover(Guid actionId) => journal.Recover(actionId);
    public void ReconcileTermination(Guid actionId, Func<EdaHardwareActionRecord, CancellationToken, bool> trustedVerifier, CancellationToken token = default) =>
        journal.ReconcileTermination(actionId, trustedVerifier, token);

    private sealed class CapturePort(IEdaHardwareMeasurementAdapter adapter, Func<string, EdaHardwareActionRecord?> readReceipt) : IEdaHardwareProgrammerAdapter
    {
        public EdaDocument Revalidate(EdaDocument request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.Schema != "chdl.eda.hardware.request.v1" || S(request.Data, "operation") != "measure") throw Error("HardwareOperation");
            var measurement = request.Data.GetProperty("measurement");
            if (S(measurement, "expectedBehaviorHash") != EdaCounterUartObservation.GoalHash) throw Error("HardwareObservationGoal");
            ValidateOriginalLineage(request);
            string hash = S(measurement, "programReceiptHash");
            var program = readReceipt(hash) ?? throw Error("HardwareProgramReceiptMissing");
            EdaHardwareWire.ValidateForRequest(program.Status, program.Request);
            if (S(program.Request.Data, "operation") != "program" || S(program.Status.Data, "outcome") != "Succeeded" ||
                S(program.Status.Data, "programReceiptHash") != hash ||
                CanonicalJson.Canonical(program.Request.Data.GetProperty("target")) != CanonicalJson.Canonical(request.Data.GetProperty("target")) ||
                CanonicalJson.Canonical(program.Request.Data.GetProperty("artifact")) != CanonicalJson.Canonical(request.Data.GetProperty("artifact")))
                throw Error("HardwareProgramReceiptBinding");
            return adapter.Revalidate(request, token);
        }
        public async Task<EdaHardwareProgramExecution> ProgramAsync(EdaDocument request, string actionDirectory, CancellationToken token)
        {
            // Only the capture port is available here; this interface bridges the
            // existing journal internals and never registers a programming adapter.
            var result = await adapter.CaptureAsync(request, actionDirectory, token);
            var payload = new EdaHardwareObservationPayload(result.RawCapture.ToArray(), result.Samples.ToArray(), result.SampleRateHz,
                CanonicalJson.Parse(result.Metadata.GetRawText(), EdaHardwareWire.MaxBytes));
            bool completed = result.AcquisitionCompleted && result.Code == "CaptureCompleted";
            return new(completed ? "MeasurementCompleted" : result.Code, completed ? 0 : null, Array.Empty<byte>(), Array.Empty<byte>(),
                completed, result.TerminationConfirmed, payload);
        }
    }

    internal static bool ValidatePayload(EdaDocument request, EdaHardwareObservationPayload payload)
    {
        var d = payload.Metadata; var m = request.Data.GetProperty("measurement");
        if (d.ValueKind != JsonValueKind.Object || S(d, "schema") != "chdl.eda.hardware.capture-metadata.v1" ||
            S(d, "kind") is not ("ActualHardware" or "SyntheticFixture") ||
            S(d, "instrumentProfileHash") != S(m, "instrumentProfileHash") || S(d, "setupHash") != S(m, "setupHash") ||
            S(d, "expectedBehaviorHash") != EdaCounterUartObservation.GoalHash ||
            d.GetProperty("sampleRateHz").GetInt64() != payload.SampleRateHz || d.GetProperty("sampleCount").GetInt32() != payload.Samples.Length ||
            !d.GetProperty("uniformSimultaneous").GetBoolean() ||
            payload.SampleRateHz is < 10000000 or > 500000000 || payload.RawCapture.Length == 0 ||
            payload.Samples.Length != m.GetProperty("sampleCount").GetInt32() ||
            payload.Samples.Length > request.Data.GetProperty("limits").GetProperty("maxSamples").GetInt32())
            throw Error("HardwareObservationMetadata");
        decimal period = decimal.Parse(S(m, "samplePeriodPs"), System.Globalization.CultureInfo.InvariantCulture);
        if (Math.Abs(period * payload.SampleRateHz - 1000000000000m) > payload.SampleRateHz)
            throw Error("HardwareObservationTimebase"); // At most one declared ps of exact-rate representation error.
        int uncertainty = d.GetProperty("timebaseUncertaintyPpm").GetInt32();
        if (uncertainty is < 0 or > 1000) throw Error("HardwareObservationTimebase");
        return S(d, "kind") == "ActualHardware";
    }

    private static void ValidateOriginalLineage(EdaDocument request)
    {
        var accepted = EdaCounterUartObservation.Goal.GetProperty("acceptedInputs");
        var artifact = request.Data.GetProperty("artifact");
        foreach (string key in new[] { "modelHash", "rtlHash", "configurationHash", "parentPlanHash" })
            if (S(artifact, key) != S(accepted, key)) throw Error("HardwareObservationLineage");
        if (S(artifact, "sha256") != S(accepted, "bitstreamSha256") || artifact.GetProperty("bytes").GetInt64() != accepted.GetProperty("bitstreamBytes").GetInt64() ||
            S(artifact, "sourceHash") != S(accepted.GetProperty("source"), "sha256") ||
            S(artifact, "goalHash") != S(accepted.GetProperty("originalM13Goal"), "sha256") ||
            S(artifact, "constraintsHash") != S(accepted, "requirementsHash")) throw Error("HardwareObservationLineage");
        var target = request.Data.GetProperty("target");
        if (S(target, "boardRevision") != "v7.1" || S(target, "deviceModel") != "lfe5u-45f" || S(target, "package") != "cabga381" ||
            S(target, "speedGrade") != "6" || S(target, "idcode") != "0x41112043" || S(target, "mode") != "VolatileSram")
            throw Error("HardwareObservationTarget");
    }
    private static string S(JsonElement d, string name) => d.GetProperty(name).GetString()!;
    private static EdaJobException Error(string code) => EdaJobFiles.Error(code);
}
