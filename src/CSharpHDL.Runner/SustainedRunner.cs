using System.Text.Json.Serialization;
using CSharpHDL.Runtime;

namespace CSharpHDL.Runner;

public sealed record SustainedRunResult(string Status, string Code, string? Message,
    string? LastCommittedFs, string? AttemptedFs, string? Phase, ulong CompletedTimestamps,
    IReadOnlyDictionary<string, string> FinalValues)
{
    public SustainedTraceCoverage Recording { get; init; } = SustainedTraceCoverage.Disabled;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SustainedClockCoverage? Clock { get; init; }
}

/// <summary>Runs a caller-paced input stream in one owned native session.</summary>
public static partial class SustainedRunner
{
    public static SustainedRunResult Run(LoadedModel model,
        Func<CancellationToken, IEnumerable<IReadOnlyList<RuntimeInputEvent>>> input,
        IReadOnlyDictionary<string, RuntimeValue>? seeds = null, IEnumerable<string>? finalSignals = null,
        RuntimeTime? until = null, TimeSpan? deadline = null, CancellationToken cancellationToken = default,
        SustainedTraceRecorder? recording = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(input);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (deadline == TimeSpan.Zero) stop.Cancel();
        else if (deadline is { } requested) stop.CancelAfter(requested);
        var token = stop.Token;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        SustainedSession? session = null;
        ulong completed = 0;
        RuntimeTime? attempted = null;
        SustainedRunResult Result(string status, string code, string? message = null, RuntimeDiagnostic? diagnostic = null) =>
            new(status, code, message, session?.LastCommittedTime?.ToString(),
                (diagnostic?.Time ?? attempted)?.ToString(), diagnostic?.Phase?.ToString(), completed, values)
                { Recording = recording?.Coverage ?? SustainedTraceCoverage.Disabled };
        SustainedRunResult Stopped() => cancellationToken.IsCancellationRequested
            ? Result("Canceled", "CallerCancel", "The caller canceled execution.")
            : Result("TimedOut", "Deadline", "The requested deadline elapsed.");
        void PreservePartialRecording()
        {
            if (token.IsCancellationRequested) return;
            try { recording?.Finish(succeeded: false, token); }
            catch (Exception error) when (error is SustainedTraceWriteException or OperationCanceledException or OutOfMemoryException)
            {
                // Earlier acknowledged records remain readable after a failed partial footer.
            }
        }

        try
        {
            var outputs = (finalSignals ?? []).Distinct(StringComparer.Ordinal).ToArray();
            if (outputs.Any(id => !model.Bindings.ContainsKey(id)))
                throw new RuntimeException(RuntimeFailure.InvalidValue, "Unknown final signal.");
            var observedSignals = recording?.Start(model, token);
            using var source = input(token).GetEnumerator();
            bool ReadNext()
            {
                token.ThrowIfCancellationRequested();
                if (!source.MoveNext()) return false;
                if (source.Current is not { Count: > 0 } batch || batch[0] is null)
                    throw new RuntimeException(RuntimeFailure.InvalidValue, "An input timestamp must contain at least one write.");
                attempted = batch[0].Time;
                return true;
            }
            bool available = ReadNext();
            bool reachedHorizon = available && until is { } firstHorizon && attempted!.Value.CompareTo(firstHorizon) > 0;
            session = model.CreateSustainedSession(available && !reachedHorizon ? source.Current : null, seeds,
                observedSignals, token);
            var startup = session.Start(token);
            recording?.Record(startup, startup: true, token);
            while (available && !reachedHorizon)
            {
                if (!session.HasPendingTimestamp) session.ScheduleNext(source.Current, token);
                var episode = session.Advance(token);
                completed = checked(completed + 1);
                recording?.Record(episode, startup: false, token);
                if (until is { } exact && session.LastCommittedTime == exact)
                {
                    reachedHorizon = true;
                    break;
                }
                attempted = null;
                available = ReadNext();
                reachedHorizon = available && until is { } horizon && attempted!.Value.CompareTo(horizon) > 0;
            }
            foreach (string id in outputs) values.Add(id, session.ReadCommitted(id, token).Bits);
            token.ThrowIfCancellationRequested();
            session.Complete();
            recording?.Finish(succeeded: true, token);
            attempted = null;
            return Result("Completed", reachedHorizon ? "RequestedHorizon" : "InputEnded");
        }
        catch (RuntimeException error) when (error.Failure == RuntimeFailure.Canceled && token.IsCancellationRequested)
        { values.Clear(); return Stopped(); }
        catch (RuntimeException error)
        {
            string status = error.Failure switch
            {
                RuntimeFailure.ResourceLimit => "ResourceLimit",
                RuntimeFailure.NonConvergence or RuntimeFailure.InternalFailure => "RuntimeFailed",
                _ => "Rejected"
            };
            values.Clear();
            PreservePartialRecording();
            return Result(status, error.Diagnostic.Code, error.Message, error.Diagnostic);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { values.Clear(); return Stopped(); }
        catch (OutOfMemoryException) { values.Clear(); return Result("ResourceLimit", "AllocationFailed", "Unable to allocate live simulation state."); }
        catch (OverflowException) { values.Clear(); return Result("RuntimeFailed", "TimestampCountOverflow", "Committed timestamp count exceeds its representation."); }
        catch (SustainedTraceWriteException error) { values.Clear(); return Result("Incomplete", "RecordingIo", error.Message); }
        catch (IOException error)
        { values.Clear(); PreservePartialRecording(); return Result("Incomplete", "InputReadFailed", error.Message); }
        finally { session?.Dispose(); }
    }
}
