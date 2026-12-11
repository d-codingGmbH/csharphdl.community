namespace CSharpHDL.Runtime;

/// <summary>Finite prototype budgets; none changes the native semantic width/time rules.</summary>
public sealed class RuntimeLimits
{
    /// <summary>Explicit finite schema4 composition profile; existing defaults remain unchanged.</summary>
    public static RuntimeLimits ForM17() => new(maxCanonicalChars: 67_108_864,
        maxEvents: 262_144, maxTimestamps: 65_536, maxObservations: 262_144,
        maxObservationBits: 268_435_456, maxWork: 1_000_000_000);
    /// <summary>Finite M17 resource request for a verified large memory aggregate.</summary>
    public static RuntimeLimits ForM17LargeMemory() => new(maxCanonicalChars: 67_108_864,
        maxStoredBits: CSharpHDL.Model.MemoryLimits.MaximumNativeStoredBits,
        maxEvents: 262_144, maxTimestamps: 65_536, maxObservations: 262_144,
        maxObservationBits: 268_435_456, maxWork: 1_000_000_000);
    /// <summary>Explicit scalar schema5 domain profile; legacy defaults remain unchanged.</summary>
    public static RuntimeLimits ForM30() => new(maxCanonicalChars: 67_108_864,
        maxEvents: 8192, maxTimestamps: 4096, maxObservations: 262_144,
        maxObservationBits: 268_435_456, maxWork: 1_000_000_000);
    /// <summary>Explicit schema6 resolution profile; retained M30 finite session caps.</summary>
    public static RuntimeLimits ForM31() => ForM30();

    public RuntimeLimits(int maxWidth = 1_048_576, int maxModelElements = 100_000, int maxDepth = 128,
        int maxCanonicalChars = 16_777_216, long maxStoredBits = 4_194_304, int maxEvents = 4096,
        int maxTimestamps = 1024, int maxObservations = 4096, long maxObservationBits = 33_554_432,
        long maxWork = 10_000_000, int deltaBudget = 32, int maxDiagnostics = 256,
        long maxQueuedBits = 4_194_304, int maxEventIdChars = 128, int maxDiagnosticChars = 4096)
    {
        MaxWidth = Positive(maxWidth, nameof(maxWidth));
        MaxModelElements = Positive(maxModelElements, nameof(maxModelElements));
        MaxDepth = Positive(maxDepth, nameof(maxDepth));
        MaxCanonicalChars = Positive(maxCanonicalChars, nameof(maxCanonicalChars));
        MaxStoredBits = Positive(maxStoredBits, nameof(maxStoredBits));
        MaxEvents = Positive(maxEvents, nameof(maxEvents));
        MaxTimestamps = Positive(maxTimestamps, nameof(maxTimestamps));
        MaxObservations = Positive(maxObservations, nameof(maxObservations));
        MaxObservationBits = Positive(maxObservationBits, nameof(maxObservationBits));
        MaxWork = Positive(maxWork, nameof(maxWork));
        if (deltaBudget < 1) throw new RuntimeException(RuntimeFailure.InvalidDeltaBudget, "Delta budget must be positive.");
        DeltaBudget = deltaBudget;
        MaxDiagnostics = Positive(maxDiagnostics, nameof(maxDiagnostics));
        MaxQueuedBits = Positive(maxQueuedBits, nameof(maxQueuedBits));
        MaxEventIdChars = Positive(maxEventIdChars, nameof(maxEventIdChars));
        MaxDiagnosticChars = Positive(maxDiagnosticChars, nameof(maxDiagnosticChars));
        // Very large caps must not overflow the allocations/count arithmetic that enforces them.
        if (MaxWidth > int.MaxValue / 2 || MaxModelElements > int.MaxValue / 2 ||
            MaxCanonicalChars > int.MaxValue / 2 || MaxEvents > int.MaxValue / 2 ||
            MaxObservations > int.MaxValue / 2 || MaxDepth > 1024 ||
            MaxEventIdChars > 4096 || MaxDiagnosticChars > 65536 || MaxDiagnostics > 65536)
            throw new RuntimeException(RuntimeFailure.InvalidOptions, "Budget exceeds the explicit safe configuration range.");
    }

    public int MaxWidth { get; }
    public int MaxModelElements { get; }
    public int MaxDepth { get; }
    public int MaxCanonicalChars { get; }
    public long MaxStoredBits { get; }
    public int MaxEvents { get; }
    public int MaxTimestamps { get; }
    public int MaxObservations { get; }
    public long MaxObservationBits { get; }
    public long MaxWork { get; }
    public int DeltaBudget { get; }
    public int MaxDiagnostics { get; }
    public long MaxQueuedBits { get; }
    public int MaxEventIdChars { get; }
    public int MaxDiagnosticChars { get; }

    private static int Positive(int value, string name) => value > 0 ? value : throw new RuntimeException(RuntimeFailure.InvalidOptions, name + " must be positive.");
    private static long Positive(long value, string name) => value > 0 ? value : throw new RuntimeException(RuntimeFailure.InvalidOptions, name + " must be positive.");
}
