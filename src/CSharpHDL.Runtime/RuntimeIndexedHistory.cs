namespace CSharpHDL.Runtime;

/// <summary>Owner-scoped ring of completed native observations with stable encounter ordinals.</summary>
public sealed class RuntimeIndexedHistory
{
    private readonly RuntimeObservation?[] records;

    public RuntimeIndexedHistory(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        records = new RuntimeObservation[capacity];
    }

    public int Capacity => records.Length;
    public ulong Count { get; private set; }
    public ulong First => Count > (ulong)Capacity ? Count - (ulong)Capacity : 0;

    public RuntimeObservation Entry(ulong ordinal)
    {
        if (ordinal < First || ordinal >= Count) throw new ArgumentOutOfRangeException(nameof(ordinal));
        return records[(int)(ordinal % (ulong)Capacity)]!;
    }

    public void Commit(IReadOnlyList<RuntimeObservation> episode)
    {
        if (episode.Any(point => !point.IsComplete))
            throw new InvalidOperationException("The native episode did not commit every observation.");
        _ = checked(Count + (ulong)episode.Count);
        foreach (var point in episode)
        {
            records[(int)(Count % (ulong)Capacity)] = point;
            Count++;
        }
    }
}
