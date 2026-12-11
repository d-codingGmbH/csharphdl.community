using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.Verification;

public sealed record FifoVerificationGeometry
{
    public FifoVerificationGeometry(int width, int depth)
    {
        FifoContract.Require(width is >= 1 and <= MemoryLimits.MaximumWordWidth &&
            depth is >= 2 and <= MemoryLimits.MaximumFifoDepth, "Geometry", "Select an admitted FIFO word width and depth.");
        Width = width;
        Depth = depth;
    }

    public int Width { get; }
    public int Depth { get; }
    public int CountBits => BitOperations.Log2((uint)Depth) + 1;
    public int AddressBits => BitOperations.Log2((uint)Depth - 1) + 1;
}

public sealed record FifoStreamingCoverage(int Pushes, int Pops, int Full, int Empty, int ProducerStalls,
    int ConsumerStalls, int Simultaneous, int Resets, int Flushes, int Aborts, int HeadWraps, int TailWraps);

public sealed record FifoStreamingResult(FifoVerificationGeometry Geometry, string ModelHash, string BindingIdentity,
    string Status, int RequestedOffers, int MatchedOffers, string StimulusSha256, string ObservationSha256,
    FifoStreamingCoverage Coverage, FifoVerificationFinding? FirstFailure, RuntimeDiagnostic? RuntimeFailure,
    double ElapsedSeconds);

public static partial class FifoVerification
{
    public const string StreamingProfileId = "fifo-streaming-binary-v1";
    public const int MaximumStreamingOffers = 1_048_576;

    /// <summary>Checks an exact finite stream against a separate queue while retaining only the current native timestamp.</summary>
    public static FifoStreamingResult RunStreaming(FifoVerificationBinding binding, IEnumerable<FifoVerificationOffer> offers,
        int expectedOffers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(offers);
        FifoContract.Require(expectedOffers is >= 1 and <= MaximumStreamingOffers, "ResourceLimit", "An explicit finite offer count is required.");
        var geometry = binding.Geometry;
        var clock = binding.Roles["clock"];
        var inputs = new[] { "reset", "flush", "abort", "inputValid", "inputData", "outputReady" }
            .Select(role => binding.Roles[role]).ToArray();
        var count = binding.Roles["count"];
        var inputReady = binding.Roles["inputReady"];
        var outputValid = binding.Roles["outputValid"];
        var outputData = binding.Roles["outputData"];
        var seeds = inputs.Append(clock).ToDictionary(cell => cell.Id,
            cell => new RuntimeValue(cell.Type, cell.Id == inputs[0].Id ? "1" : new string('0', cell.Type.Width)), StringComparer.Ordinal);
        var observed = new[] { count.Id, inputReady.Id, outputValid.Id, outputData.Id };
        var queue = new Queue<string>(geometry.Depth);
        using var stimulus = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var observations = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string prefix = FormattableString.Invariant($"{StreamingProfileId}/{geometry.Width}/{geometry.Depth}\n");
        Append(stimulus, prefix);
        Append(observations, prefix);
        var elapsed = Stopwatch.StartNew();
        int matched = 0, pushes = 0, pops = 0, full = 0, empty = 0, producerStalls = 0, consumerStalls = 0,
            simultaneous = 0, resets = 0, flushes = 0, aborts = 0, headWraps = 0, tailWraps = 0, head = 0, tail = 0;
        string? pending = null;
        FifoVerificationFinding? first = null;
        RuntimeDiagnostic? runtimeFailure = null;
        string status;
        string Snapshot(RuntimeObservation frame)
        {
            string valid = Value(frame, outputValid).Bits;
            return Value(frame, count).Bits + "/" + Value(frame, inputReady).Bits + "/" + valid + "/" +
                (valid == "1" ? Value(frame, outputData).Bits : "-");
        }
        bool Check(RuntimeObservation frame, bool ready, bool valid, string? front)
        {
            void Expect(IrStorage cell, string expected, string property)
            {
                var actual = Value(frame, cell).Bits;
                if (actual != expected)
                    first ??= new("m22.prop." + property, matched, frame.Phase.ToString(), cell.Id, expected, actual, cell.Source);
            }
            Expect(count, Bits(queue.Count, geometry.CountBits), "capacity");
            Expect(inputReady, ready ? "1" : "0", "handshake");
            Expect(outputValid, valid ? "1" : "0", "handshake");
            if (valid) Expect(outputData, front!, "data-order");
            return first is null;
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var feed = offers.GetEnumerator();
            using var session = binding.Model.CreateSustainedSession(inputSeeds: seeds, observedSignals: observed, cancellationToken: cancellationToken);
            session.Start(cancellationToken);
            for (; matched < expectedOffers; matched++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FifoContract.Require(feed.MoveNext(), "IncompleteStimulus", "The declared offer stream ended early.", matched);
                var offer = feed.Current;
                FifoContract.Require(offer is not null, "InvalidInput", "An offer is missing.", matched);
                string[] bits = [offer!.Reset, offer.Flush, offer.Abort, offer.InputValid, offer.InputData, offer.OutputReady];
                FifoContract.Require(bits.Select((value, i) => value is not null && value.Length == inputs[i].Type.Width &&
                    value.All(b => b is '0' or '1')).All(valid => valid), "InvalidInput", "Every input must match the selected binary width.", matched);
                FifoContract.Require(matched != 0 || offer.Reset == "1", "InitialReset", "Edge zero requires asserted reset.", matched);
                string? clear = Clear(offer);
                FifoContract.Require(pending is null || clear is not null || offer.InputValid == "1" && offer.InputData == pending,
                    "ProducerHold", "A stalled offer changed before acceptance or clear.", matched);
                Append(stimulus, string.Join('/', bits) + "\n");
                var time = new RuntimeTime((UInt128)(20 * matched + 10));
                string eventPrefix = matched.ToString(CultureInfo.InvariantCulture) + "/";
                var events = inputs.Select((cell, i) => new RuntimeInputEvent(eventPrefix + i.ToString(CultureInfo.InvariantCulture),
                    time, cell.Id, new RuntimeValue(cell.Type, bits[i]))).Append(new(eventPrefix + "rise", time, clock.Id, new(clock.Type, "1")));
                session.ScheduleNext(events, cancellationToken);
                var episode = session.Advance(cancellationToken);
                var before = episode.Single(frame => frame.Phase == RuntimePhase.PreCommit && frame.IsComplete);
                var after = episode.Single(frame => frame.Phase == RuntimePhase.Settled && frame.IsComplete);
                bool sink = offer.OutputReady == "1", valid = clear is null && queue.Count != 0, pop = valid && sink;
                bool ready = clear is null && (queue.Count < geometry.Depth || pop), push = ready && offer.InputValid == "1";
                if (!Check(before, ready, valid, valid ? queue.Peek() : null)) break;
                if (clear is not null) { queue.Clear(); head = 0; tail = 0; }
                else
                {
                    if (pop)
                    {
                        queue.Dequeue();
                        if (++head == geometry.Depth) head = 0;
                    }
                    if (push)
                    {
                        queue.Enqueue(offer.InputData);
                        if (++tail == geometry.Depth) tail = 0;
                    }
                }
                bool validAfter = clear is null && queue.Count != 0;
                if (!Check(after, clear is null && (queue.Count < geometry.Depth || validAfter && sink),
                    validAfter, validAfter ? queue.Peek() : null)) break;
                var fall = new RuntimeTime(time.Femtoseconds + 10);
                session.ScheduleNext([new(eventPrefix + "fall", fall, clock.Id, new(clock.Type, "0"))], cancellationToken);
                session.Advance(cancellationToken);
                Append(observations, Snapshot(before) + "/" + Snapshot(after) + "\n");
                if (push) { pushes++; if (tail == 0) tailWraps++; }
                if (pop) { pops++; if (head == 0) headWraps++; }
                if (queue.Count == geometry.Depth) full++;
                if (queue.Count == 0) empty++;
                if (push && pop) simultaneous++;
                if (valid && !sink) consumerStalls++;
                if (clear == "reset") resets++;
                if (clear == "flush") flushes++;
                if (clear == "abort") aborts++;
                pending = clear is null && !ready && offer.InputValid == "1" ? offer.InputData : null;
                if (pending is not null) producerStalls++;
            }
            if (first is not null) status = "Failed";
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                FifoContract.Require(!feed.MoveNext(), "ResourceLimit", "The stream exceeded its declared offer count.", matched);
                session.Complete();
                status = "Passed";
            }
        }
        catch (OperationCanceledException) { status = "Canceled"; }
        catch (RuntimeException error)
        {
            runtimeFailure = error.Diagnostic;
            status = error.Failure switch { RuntimeFailure.Canceled => "Canceled", RuntimeFailure.ResourceLimit => "ResourceLimit", _ => "Incomplete" };
        }
        return new(geometry, binding.Model.ContentHash, binding.Identity, status, expectedOffers, matched,
            Digest(stimulus), Digest(observations), new(pushes, pops, full, empty, producerStalls, consumerStalls,
                simultaneous, resets, flushes, aborts, headWraps, tailWraps), first, runtimeFailure, elapsed.Elapsed.TotalSeconds);
    }

    private static void Append(IncrementalHash hash, string text) => hash.AppendData(Encoding.ASCII.GetBytes(text));
    private static string Digest(IncrementalHash hash) => Convert.ToHexStringLower(hash.GetHashAndReset());
}
