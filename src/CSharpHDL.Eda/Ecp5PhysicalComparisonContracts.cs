namespace CSharpHDL.Eda;

/// <summary>Portable identity of a trusted read-only registry, not execution authority.</summary>
public sealed record Ecp5PhysicalComparisonRegistrationInfo(string CampaignId,string LedgerRootHash,IReadOnlyDictionary<string,string> VariantMaterialIdentities);

/// <summary>Closed retention profiles. Selecting a profile grants no candidate execution,
/// timing qualification, attempt refund, or authority to promote a failed campaign.</summary>
public enum Ecp5PhysicalComparisonArchiveProfile { Original8MiBV1=1, Reviewed10MiBV1=2, Reviewed16MiBV1=3 }

public enum Ecp5PhysicalPreflightFailure { SourceAdmission,SourceFunction,PreparedFunction,Mapping,Deadline,Cancelled,Controller,AdmissionBudget }
public sealed record Ecp5PhysicalComparisonStageMeasurement(string StageId,long ElapsedMilliseconds,string ProcessCode,int? ExitCode,
    string StdoutHash,string StderrHash,string Boundary="WorkerWatchAfterValidationSnapshotsObserverAndFinalChecksBeforeMeasurementCommit",int MaximumMilliseconds=60000);
internal sealed record Ecp5OwnedComparisonTerminal(Ecp5OwnedJobStatus Status,IReadOnlyList<Ecp5StageStatus> Stages,IReadOnlyList<EdaJobArtifact> Artifacts,
    IReadOnlyList<Ecp5PhysicalComparisonStageMeasurement> StageMeasurements,string? PreflightSnapshotHash,string SnapshotHash);
internal sealed record Ecp5ComparisonPreflightBinding(string Root,long Bytes,IReadOnlyDictionary<string,string> Files,string ProofIdentity);
internal sealed record Ecp5OwnedComparisonSelection(string DecisionHash,string InputHash,string Candidate,string Variant,int Seed,string ConfigurationHash,string DecisionJson);

public sealed record Ecp5PhysicalComparisonArchiveFile(string LogicalPath,string ProducerStage,string Sha256,long Bytes,string Storage,string RelativePath);
public sealed record Ecp5PhysicalComparisonArchive(string Schema,Guid JobId,Guid AttemptId,string JobPlanHash,string TerminalSnapshotHash,
    IReadOnlyList<Ecp5PhysicalComparisonArchiveFile> Files,string ManifestHash);
