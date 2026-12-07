namespace CSharpHDL.Verification;

public sealed record FifoVerificationCoverageObservation(string RunId, string ObservationId, int Edge, string Time, IReadOnlyList<string> HitIds);
public sealed record FifoVerificationLineage(string RunId, string StimulusIdentity, string GoalIdentity, string Status, bool EvidenceComplete, IReadOnlyList<string> ObservationIds);
public sealed record FifoVerificationCoverageBin(string Id, int Count, IReadOnlyList<string> ObservationIds);

public sealed class FifoVerificationCoverage
{
    internal FifoVerificationCoverage(string contextIdentity, string checkIdentity, string denominatorIdentity, string backend,
        int bound, IEnumerable<uint> orderedSeeds, bool evidenceComplete, string status,
        IEnumerable<FifoVerificationCoverageObservation> observations, IEnumerable<FifoVerificationLineage> lineage, string? contextDefinition = null)
    {
        ContextIdentity = contextIdentity; CheckIdentity = checkIdentity; DenominatorIdentity = denominatorIdentity; Backend = backend; Bound = bound; ContextDefinition = contextDefinition;
        OrderedSeeds = Array.AsReadOnly(orderedSeeds.ToArray()); EvidenceComplete = evidenceComplete; Status = status;
        Observations = Array.AsReadOnly(observations.Select(o => o with { HitIds = Array.AsReadOnly(o.HitIds.ToArray()) }).ToArray());
        Lineage = Array.AsReadOnly(lineage.Select(l => l with { ObservationIds = Array.AsReadOnly(l.ObservationIds.ToArray()) }).ToArray());
        Bins = Array.AsReadOnly(FifoContract.Covers.Select(id => { var hits = Observations.Where(o => o.HitIds.Contains(id)).Select(o => o.ObservationId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(); return new FifoVerificationCoverageBin(id, hits.Length, Array.AsReadOnly(hits)); }).ToArray());
        IsComplete = EvidenceComplete && Bins.All(b => b.Count > 0);
        if (EvidenceComplete) Status = IsComplete ? "Complete" : "Incomplete";
        Identity = FifoContract.Hash(new { contextIdentity, checkIdentity, denominatorIdentity, backend, bound, OrderedSeeds, evidenceComplete, Status, Observations, Lineage });
    }
    public string Identity { get; }
    public string? ContextDefinition { get; }
    public string ContextIdentity { get; }
    public string CheckIdentity { get; }
    public string DenominatorIdentity { get; }
    public string Backend { get; }
    public int Bound { get; }
    public IReadOnlyList<uint> OrderedSeeds { get; }
    public bool EvidenceComplete { get; }
    public bool IsComplete { get; }
    public string Status { get; }
    public IReadOnlyList<FifoVerificationCoverageObservation> Observations { get; }
    public IReadOnlyList<FifoVerificationLineage> Lineage { get; }
    public IReadOnlyList<FifoVerificationCoverageBin> Bins { get; }

    private void Validate()
    {
        FifoContract.Require(CheckIdentity == FifoContract.CheckIdentity && DenominatorIdentity == FifoContract.DenominatorIdentity &&
            Backend is "interpreter" or "managed-kernel" && Bound is > 0 and <= FifoVerification.MaximumOffers && OrderedSeeds.Count <= 16 &&
            ContextIdentity.Length == 64 && EvidenceComplete && Lineage.Count is > 0 and <= 64 && Observations.Count <= 32768,
            "CoverageContext", "Failed, stale, incomplete or malformed coverage cannot qualify or merge.");
        FifoContract.Require(Lineage.Select(l=>l.RunId).Distinct(StringComparer.Ordinal).Count() == Lineage.Count && Observations.Select(o => o.ObservationId).Distinct(StringComparer.Ordinal).Count() == Observations.Count,
            "CoverageConflict", "Run and observation identities must be unique within a coverage record.");
        var runs = Lineage.ToDictionary(l => l.RunId, StringComparer.Ordinal);
        foreach (var l in Lineage)
        {
            FifoContract.Require(l.Status == "Passed" && l.EvidenceComplete && l.RunId.Length == 32 && l.StimulusIdentity.Length == 64 && l.GoalIdentity.Length == 64 &&
                l.ObservationIds.SequenceEqual(Observations.Where(o => o.RunId == l.RunId).Select(o => o.ObservationId)), "CoverageConflict", "Coverage lineage does not bind its exact observed run.");
        }
        foreach (var o in Observations)
            FifoContract.Require(runs.ContainsKey(o.RunId) && o.Edge >= 0 && o.Edge < Bound && o.Time == ((2 * o.Edge + 1) * 10).ToString(System.Globalization.CultureInfo.InvariantCulture) &&
                o.ObservationId == FifoContract.Hash(new { o.RunId, o.Edge, o.Time }) && o.HitIds.Distinct(StringComparer.Ordinal).Count() == o.HitIds.Count &&
                o.HitIds.All(id => FifoContract.Covers.Contains(id, StringComparer.Ordinal)), "CoverageConflict", "Coverage observation identity/bin/source context is invalid.");
    }
    public static FifoVerificationCoverage Merge(IEnumerable<FifoVerificationCoverage> coverage)
    {
        ArgumentNullException.ThrowIfNull(coverage); var list = new List<FifoVerificationCoverage>();
        foreach (var row in coverage) { FifoContract.Require(row is not null && list.Count < 64, "CoverageContext", "Coverage merge input exceeds its finite bound."); list.Add(row); }
        FifoContract.Require(list.Count > 0, "EmptyCoverage", "Empty coverage is not a passing denominator.");
        var first = list[0]; var observations = new Dictionary<string, FifoVerificationCoverageObservation>(StringComparer.Ordinal); var lineage = new Dictionary<string, FifoVerificationLineage>(StringComparer.Ordinal);
        foreach (var row in list)
        {
            row.Validate();
            FifoContract.Require(row.ContextIdentity == first.ContextIdentity && row.CheckIdentity == first.CheckIdentity && row.DenominatorIdentity == first.DenominatorIdentity &&
                row.Backend == first.Backend && row.Bound == first.Bound && row.OrderedSeeds.SequenceEqual(first.OrderedSeeds), "CoverageContext", "Source/model/goal/backend/bound/ordered-seed identities differ.");
            foreach (var l in row.Lineage) { if (lineage.TryGetValue(l.RunId, out var old)) FifoContract.Require(FifoContract.Hash(old) == FifoContract.Hash(l), "CoverageConflict", "Same run has conflicting lineage."); else lineage.Add(l.RunId, l); }
            foreach (var o in row.Observations) { if (observations.TryGetValue(o.ObservationId, out var old)) FifoContract.Require(FifoContract.Hash(old) == FifoContract.Hash(o), "CoverageConflict", "Same observation has conflicting coverage."); else observations.Add(o.ObservationId, o); }
        }
        FifoContract.Require(lineage.Count <= 64 && observations.Count <= 32768, "CoverageContext", "Merged coverage exceeds its finite bound.");
        foreach(var row in list)
        {
            FifoContract.Require(row.ContextDefinition is { Length: >0 and <=16384 }, "CoverageContext", "Actual run context definition is missing.");
            using var parsed=System.Text.Json.JsonDocument.Parse(row.ContextDefinition!);var c=parsed.RootElement;
            FifoContract.Require(FifoContract.Hash(c)==row.ContextIdentity && c.GetProperty("CheckIdentity").GetString()==row.CheckIdentity &&
                c.GetProperty("DenominatorIdentity").GetString()==row.DenominatorIdentity && c.GetProperty("Backend").GetString()==row.Backend &&
                c.GetProperty("bound").GetInt32()==row.Bound && c.GetProperty("OrderedSeeds").EnumerateArray().Select(v=>v.GetUInt32()).SequenceEqual(row.OrderedSeeds),
                "CoverageContext", "Coverage fields disagree with the hash-bound actual run context.");
        }
        // Keep each run's declared observation order while deduplicating exactly.
        var lines = lineage.Values.ToArray(); var ordered = lines.SelectMany(l => l.ObservationIds.Select(id => observations[id])).ToArray();
        return new(first.ContextIdentity, first.CheckIdentity, first.DenominatorIdentity, first.Backend, first.Bound, first.OrderedSeeds, true, "Passed", ordered, lines, first.ContextDefinition);
    }
}
