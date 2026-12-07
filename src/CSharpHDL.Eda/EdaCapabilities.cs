using System.Text.Json;

namespace CSharpHDL.Eda;

/// <summary>Contract-layer discovery only. Real adapters must supply separately verified availability.</summary>
public static class EdaCapabilities
{
    public static EdaDocument Describe() => EdaWire.Create(new
    {
        schema = "chdl.eda.capability.v1", profile = EdaWire.Profile,
        operations = new[] { "plan", "start", "status", "cancel", "artifacts" },
        stages = new[] { "synthesis", "placeRoute", "bitstream" },
        metrics = new[] { "count", "ns", "ms", "bytes" },
        profileStates = new[] { "Unavailable", "Provisional", "Unsupported", "Qualified" },
        executionAvailable = false, programmingAvailable = false, checkpointResume = "Unsupported",
        retry = "NewAttemptAfterRevalidation", duplicateStart = "SameKeySameIdentitySameJob;DifferentIdentityConflict",
        cancel = "IdempotentOwnedAttemptOnly",
        limits = new { wallTimeMs = 3600000, terminateMs = 5000, processCount = 8, memoryBytes = 17179869184L,
            storageBytes = 34359738368L, stdoutBytes = 16777216, stderrBytes = 16777216, parallelJobs = 2,
            licenseSlots = 2, maxArtifacts = 32, maxQueryItems = 64 }
    });

    /// <summary>Pure consistency guard over metadata already re-read by a trusted local adapter.
    /// This method neither probes files nor authenticates caller-supplied evidence.</summary>
    public static void ValidateStartContext(EdaDocument request, EdaDocument retainedPlan,
        JsonElement freshlyVerifiedContext, string qualifiedEvidenceHash)
    {
        if (request.Schema != "chdl.eda.request.v1" || request.Data.GetProperty("operation").GetString() != "start")
            throw new EdaContractException("Operation", "An explicit start request is required.");
        EdaWire.ValidateForPlan(request, retainedPlan);
        var p = retainedPlan.Data;
        if (p.GetProperty("profileState").GetString() != "Qualified" || p.GetProperty("qualificationEvidenceHash").GetString() != qualifiedEvidenceHash)
            throw new EdaContractException("Qualification", "An absent, provisional, unsupported or mismatched actual qualification cannot authorize a start.");
        if (CSharpHDL.Protocol.CanonicalJson.Canonical(p.GetProperty("context")) != CSharpHDL.Protocol.CanonicalJson.Canonical(freshlyVerifiedContext))
            throw new EdaContractException("StaleContext", "Fresh actual source/model/export/target/tools/options/constraints/goal context differs.");
    }
}
