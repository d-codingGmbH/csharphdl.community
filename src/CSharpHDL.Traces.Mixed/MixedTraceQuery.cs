using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Traces.Mixed;

public sealed record MixedWindowRequest(string Schema, string Profile, string ArtifactId, string SourceMode,
    string FromTimeFs, string ToTimeFs, IReadOnlyList<MixedSignalKey> Signals, int PageRecords, int PageBytes,
    string? Cursor, string? DisplayUnit, MixedRational? ResolvedQuantum, string? InterpolateTimeFs, int? DisplayRows);
public sealed record MixedMeasureRequest(string Schema, string Profile, string ArtifactId, string SourceMode,
    MixedAddress First, MixedAddress Second, string? DisplayUnit, MixedRational? ResolvedQuantum);
public sealed record MixedPointView(MixedAddress Address, string Origin, string? Bits, MixedRational? OriginalValue,
    string? OriginalUnit, MixedRational? DisplayValue, string? DisplayUnit, MixedRational? RetainedPrecision);
public sealed record MixedInterpolation(string DerivedId, string Origin, string Method, string TimeFs, string Unit,
    MixedRational Value, MixedAddress LeftOriginalAddress, MixedAddress RightOriginalAddress);
public sealed record MixedDisplayReduction(string Origin, int OriginalPointCount, int RetainedPointCount, IReadOnlyList<MixedAddress> Addresses);

/// <summary>Read-only exact windows and cursor measurements within an owned trace publication.</summary>
public sealed class MixedTraceQuery(MixedTraceStore store)
{
    private const int MaximumPages = 256;
    private const int MaximumPageRecords = 256;
    private const int MaximumPageBytes = 131072;
    private sealed record Position(string Binding, int Offset, int Page);

    public JsonElement Invoke(ReadOnlyMemory<byte> request, CancellationToken token = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(5000);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            JsonElement shape = CanonicalJson.Parse(request, MixedTraceWire.MaximumRequestBytes);
            string? schema = shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("schema", out var field) &&
                field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            return schema switch
            {
                MixedTraceWire.QuerySchema => Window(MixedTraceWire.Parse<MixedWindowRequest>(request, MixedTraceWire.MaximumRequestBytes, "QueryShape").Value,
                    CanonicalJson.Hash(shape, "cursor"), deadline.Token),
                MixedTraceWire.MeasurementSchema => Measure(MixedTraceWire.Parse<MixedMeasureRequest>(request, MixedTraceWire.MaximumRequestBytes, "MeasurementShape").Value, deadline.Token),
                _ => throw MixedTraceWire.Error("UnsupportedProfile", "Select a registered mixed request schema.", TraceOperationResult.Unsupported)
            };
        }
        catch (ProtocolContractException error)
        {
            throw MixedTraceWire.Error(error.Code, "A bounded closed mixed trace request is required.",
                error.Code == "PayloadLimit" ? TraceOperationResult.ResourceLimit : TraceOperationResult.InvalidRequest);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw MixedTraceWire.Error("ResourceLimit", "The finite mixed trace operation deadline elapsed.", TraceOperationResult.ResourceLimit); }
    }

    private JsonElement Window(MixedWindowRequest request, string binding, CancellationToken token)
    {
        CheckProfile(request.Profile);
        var mode = Mode(request.SourceMode);
        if (request.PageRecords is < 1 or > MaximumPageRecords || request.PageBytes is < 1 or > MaximumPageBytes ||
            request.DisplayRows.HasValue && request.DisplayRows is < 1 or > 2048 ||
            request.Signals is null || request.Signals.Count is < 1 or > 32)
            throw MixedTraceWire.Error("ResourceLimit", "The requested page, display or signal count exceeds its bound.", TraceOperationResult.ResourceLimit);
        UInt128 from = MixedTraceWire.Time(request.FromTimeFs), to = MixedTraceWire.Time(request.ToTimeFs);
        if (from > to) throw MixedTraceWire.Error("Window", "Trace window bounds are reversed.");
        var artifact = store.Open(request.ArtifactId, mode, token);
        CheckProfile(request.Profile, artifact.Document.Profile);
        long work = artifact.Document.Points.Sum(point => 1L + (point.Bits?.Length ??
            (point.Value!.Numerator.Length + point.Value.Denominator.Length)));
        if (work > 2_000_000) throw MixedTraceWire.Error("QueryBudget", "The original record work exceeds the selected profile.", TraceOperationResult.ResourceLimit);
        var keys = request.Signals.ToHashSet();
        if (keys.Count != request.Signals.Count || keys.Any(key => !MixedTraceWire.IsKey(key) || !artifact.Signals.ContainsKey(key)))
            throw MixedTraceWire.Error("SignalIdentity", "Every selection must identify a distinct admitted instance and signal.", TraceOperationResult.NotFound);
        var signals = artifact.Document.Signals.Where(signal => keys.Contains(signal.Key)).ToArray();
        CheckDisplay(signals, request.DisplayUnit, request.ResolvedQuantum);
        var selected = artifact.Document.Points.Where(point => keys.Contains(point.Address.Key) &&
            MixedTraceWire.Time(point.Address.TimeFs) is var time && time >= from && time <= to).ToArray();
        token.ThrowIfCancellationRequested();
        var gaps = artifact.Document.Gaps.Where(gap => keys.Contains(gap.Key) && MixedTraceWire.Time(gap.FromTimeFs) <= to &&
            MixedTraceWire.Time(gap.UntilTimeFs) > from).ToArray();
        bool complete = artifact.Document.Complete && from >= artifact.From && to <= artifact.To;
        if (to < artifact.From || from > artifact.To)
            throw MixedTraceWire.Error("NotCaptured", "The selected window is outside the captured span.", TraceOperationResult.NotCaptured);
        Position position = request.Cursor is null ? new(binding, 0, 1) : ReadCursor(request.Cursor, binding);
        if (position.Offset > selected.Length || position.Page > MaximumPages)
            throw MixedTraceWire.Error("Cursor", "The continuation is outside the retained sequence.");
        if ((long)(MaximumPages - position.Page + 1) * request.PageRecords < selected.Length - position.Offset)
            throw MixedTraceWire.Error("ResourceLimit", "The maximum page count cannot complete this selection.", TraceOperationResult.ResourceLimit);
        if (!complete && (request.InterpolateTimeFs is not null || request.DisplayRows.HasValue))
            throw MixedTraceWire.Error("Incomplete", "Derived observations require complete capture for their selected window.", TraceOperationResult.Incomplete);
        var interpolation = position.Page == 1 && request.InterpolateTimeFs is not null
            ? Interpolate(artifact, signals, request.InterpolateTimeFs, from, to, request.DisplayUnit, token) : null;
        var reduction = position.Page == 1 && request.DisplayRows is int max
            ? Reduce(artifact, selected, gaps, from, to, max, token) : null;
        var records = selected.Skip(position.Offset).Take(request.PageRecords)
            .Select(point => View(point, artifact.Signals[point.Address.Key], request.DisplayUnit)).ToArray();
        JsonElement Reply(int n)
        {
            bool more = position.Offset + n < selected.Length;
            string? next = more ? MakeCursor(new(binding, position.Offset + n, position.Page + 1)) : null;
            return MixedTraceWire.Encode(new { schema = "chdl.trace.mixed.result.v1", status = complete ? "Succeeded" : "Incomplete",
                profile = artifact.Document.Profile, artifactId = artifact.Identity, sourceMode = request.SourceMode,
                origin = artifact.Document.Origin, completeSelection = complete, pageComplete = true,
                originalCount = selected.Length, page = position.Page, hasMore = more, nextCursor = next,
                signals, originals = records.Take(n), gaps, interpolation, reduction });
        }
        int minimum = records.Length == 0 ? 0 : 1;
        int low = minimum, high = records.Length;
        var response = Reply(low);
        if (Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(response)) > request.PageBytes)
            throw MixedTraceWire.Error("ResourceLimit", "The response envelope and first original cannot fit the requested byte limit.", TraceOperationResult.ResourceLimit);
        while (low < high)
        {
            token.ThrowIfCancellationRequested();
            int middle = (low + high + 1) / 2;
            var trial = Reply(middle);
            if (Encoding.UTF8.GetByteCount(CanonicalJson.Canonical(trial)) <= request.PageBytes)
            { low = middle; response = trial; }
            else high = middle - 1;
        }
        if (position.Page == MaximumPages && position.Offset + low < selected.Length)
            throw MixedTraceWire.Error("ResourceLimit", "The finite continuation cannot complete this selection.", TraceOperationResult.ResourceLimit);
        store.MatchCurrent(artifact.Document.Origin, mode, token);
        return response;
    }

    private JsonElement Measure(MixedMeasureRequest request, CancellationToken token)
    {
        CheckProfile(request.Profile);
        var mode = Mode(request.SourceMode);
        var artifact = store.Open(request.ArtifactId, mode, token);
        CheckProfile(request.Profile, artifact.Document.Profile);
        if (!artifact.Document.Complete)
            throw MixedTraceWire.Error("Incomplete", "An incomplete capture cannot supply a complete cursor measurement.", TraceOperationResult.Incomplete);
        var first = Find(request.First);
        var second = Find(request.Second);
        var left = artifact.Signals[first.Address.Key];
        var right = artifact.Signals[second.Address.Key];
        if (left.Quantity != right.Quantity)
            throw MixedTraceWire.Error("IncompatibleAxis", "Cursor anchors must have compatible axes.", TraceOperationResult.Unsupported);
        CheckDisplay([left, right], request.DisplayUnit, request.ResolvedQuantum);
        UInt128 a = MixedTraceWire.Time(first.Address.TimeFs), b = MixedTraceWire.Time(second.Address.TimeFs);
        if (TouchesGap(artifact, left.Key, UInt128.Min(a, b), UInt128.Max(a, b)) ||
            TouchesGap(artifact, right.Key, UInt128.Min(a, b), UInt128.Max(a, b)))
            throw MixedTraceWire.Error("NotCaptured", "A cursor interval crosses a declared capture gap.", TraceOperationResult.NotCaptured);
        var delta = left.Quantity == "digital" ? null : ExactRational.Read(second.Value).Subtract(ExactRational.Read(first.Value))
            .Scale(1, MixedTraceWire.UnitFactor(left.Quantity, request.DisplayUnit ?? left.Unit)).Wire();
        var result = MixedTraceWire.Encode(new { schema = "chdl.trace.mixed.measurement-result.v1", status = "Succeeded", artifactId = artifact.Identity,
            sourceMode = request.SourceMode, origin = "Original", exact = true, first = View(first, left, request.DisplayUnit),
            second = View(second, right, request.DisplayUnit), signedTimeDeltaFs = ((BigInteger)b - (BigInteger)a).ToString(System.Globalization.CultureInfo.InvariantCulture),
            signedValueDelta = delta, displayUnit = left.Quantity == "digital" ? null : request.DisplayUnit ?? left.Unit });
        store.MatchCurrent(artifact.Document.Origin, mode, token);
        return result;

        MixedOriginalPoint Find(MixedAddress address) => artifact.Document.Points.FirstOrDefault(point => point.Address == address) ??
            throw MixedTraceWire.Error("MissingOriginalAddress", "The original cursor coordinates were never captured.", TraceOperationResult.NotFound);
    }

    private static MixedPointView View(MixedOriginalPoint point, MixedSignal signal, string? unit)
    {
        if (signal.Quantity == "digital") return new(point.Address, "Original", point.Bits, null, null, null, null, null);
        string display = unit ?? signal.Unit!;
        int factor = MixedTraceWire.UnitFactor(signal.Quantity, display);
        return new(point.Address, "Original", null, point.Value, signal.Unit,
            ExactRational.Read(point.Value).Scale(1, factor).Wire(), display, ExactRational.Read(signal.Precision).Scale(1, factor).Wire());
    }

    private static void CheckDisplay(IReadOnlyList<MixedSignal> signals, string? unit, MixedRational? quantum)
    {
        if (quantum is not null && ExactRational.Read(quantum).Numerator <= 0)
            throw MixedTraceWire.Error("PrecisionLimit", "The requested numerical quantum must be positive.");
        if ((unit is not null || quantum is not null) && signals.All(s => s.Quantity == "digital"))
            throw MixedTraceWire.Error("SampleUnit", "Digital records have no numerical display axis.", TraceOperationResult.Unsupported);
        foreach (var signal in signals.Where(s => s.Quantity != "digital"))
        {
            int factor = MixedTraceWire.UnitFactor(signal.Quantity, unit ?? signal.Unit);
            if (quantum is not null && ExactRational.Read(quantum).Scale(factor, 1).CompareTo(ExactRational.Read(signal.Precision)) < 0)
                throw MixedTraceWire.Error("PrecisionLimit", "Requested display precision exceeds the retained sample quantum.", TraceOperationResult.Unsupported);
        }
    }

    private static MixedInterpolation Interpolate(MixedArtifact artifact, IReadOnlyList<MixedSignal> signals, string text,
        UInt128 from, UInt128 to, string? unit, CancellationToken token)
    {
        if (signals.Count != 1 || signals[0].Quantity != "voltage" || !signals[0].Continuous)
            throw MixedTraceWire.Error("NotCaptured", "Interpolation requires one continuous numerical voltage axis.", TraceOperationResult.NotCaptured);
        UInt128 time = MixedTraceWire.Time(text);
        if (time < from || time > to) throw MixedTraceWire.Error("NotCaptured", "Interpolation time is outside the window.", TraceOperationResult.NotCaptured);
        var signal = signals[0];
        var originals = artifact.Document.Points.Where(point => point.Address.Key == signal.Key).ToArray();
        var left = originals.LastOrDefault(point => MixedTraceWire.Time(point.Address.TimeFs) < time);
        var right = originals.FirstOrDefault(point => MixedTraceWire.Time(point.Address.TimeFs) > time);
        if (left is null || right is null || originals.Any(point => point.Address.TimeFs == text))
            throw MixedTraceWire.Error("NotCaptured", "Use exact originals at captured times and interpolate only strictly between admitted brackets.", TraceOperationResult.NotCaptured);
        UInt128 a = MixedTraceWire.Time(left.Address.TimeFs), b = MixedTraceWire.Time(right.Address.TimeFs);
        if (TouchesGap(artifact, signal.Key, a, b))
            throw MixedTraceWire.Error("NotCaptured", "Interpolation cannot straddle a captured gap.", TraceOperationResult.NotCaptured);
        token.ThrowIfCancellationRequested();
        var start = ExactRational.Read(left.Value);
        int factor = MixedTraceWire.UnitFactor(signal.Quantity, unit ?? signal.Unit);
        var value = start.Add(ExactRational.Read(right.Value).Subtract(start).Scale((BigInteger)(time - a), (BigInteger)(b - a))).Scale(1, factor).Wire();
        string identity = CanonicalJson.Hash(MixedTraceWire.Encode(new { artifactId = artifact.Identity, timeFs = text, method = "Linear",
            left = left.Address, right = right.Address, unit = unit ?? signal.Unit }));
        return new(identity, "Interpolated", "Linear", text, unit ?? signal.Unit!, value, left.Address, right.Address);
    }

    private static MixedDisplayReduction Reduce(MixedArtifact artifact, MixedOriginalPoint[] selected, MixedGap[] gaps,
        UInt128 from, UInt128 to, int limit, CancellationToken token)
    {
        var keep = new HashSet<MixedAddress>();
        int buckets = Math.Max(1, limit / Math.Max(4, artifact.Signals.Count * 4));
        BigInteger span = (BigInteger)to - (BigInteger)from + 1;
        foreach (var signal in selected.GroupBy(point => point.Address.Key))
        {
            token.ThrowIfCancellationRequested();
            var points = signal.ToArray();
            if (artifact.Signals[signal.Key].Quantity == "digital")
            {
                var previous = points[0];
                keep.Add(previous.Address);
                foreach (var point in points.AsSpan(1))
                {
                    if (point.Bits != previous.Bits)
                        keep.Add(point.Address);
                    previous = point;
                }
                keep.Add(previous.Address);
            }
            else
            {
                foreach (var bucket in points.GroupBy(point => ((BigInteger)MixedTraceWire.Time(point.Address.TimeFs) - (BigInteger)from) * buckets / span))
                {
                    var first = bucket.First();
                    var min = first;
                    var max = first;
                    foreach (var point in bucket)
                    {
                        var value = ExactRational.Read(point.Value);
                        if (value.CompareTo(ExactRational.Read(min.Value)) < 0) min = point;
                        if (value.CompareTo(ExactRational.Read(max.Value)) > 0) max = point;
                    }
                    keep.Add(first.Address); keep.Add(min.Address); keep.Add(max.Address); keep.Add(bucket.Last().Address);
                }
            }
            foreach (var gap in gaps.Where(gap => gap.Key == signal.Key))
            {
                var left = points.LastOrDefault(point => MixedTraceWire.Time(point.Address.TimeFs) < MixedTraceWire.Time(gap.FromTimeFs));
                var right = points.FirstOrDefault(point => MixedTraceWire.Time(point.Address.TimeFs) >= MixedTraceWire.Time(gap.UntilTimeFs));
                if (left is not null) keep.Add(left.Address);
                if (right is not null) keep.Add(right.Address);
            }
        }
        if (keep.Count > limit)
            throw MixedTraceWire.Error("RequiredRecordsExceedBudget", "The display budget cannot retain the necessary edges, extremes and gap boundaries.", TraceOperationResult.ResourceLimit);
        return new("ReducedOriginalAddresses", selected.Length, keep.Count, selected.Where(point => keep.Contains(point.Address)).Select(point => point.Address).ToArray());
    }

    private static bool TouchesGap(MixedArtifact artifact, MixedSignalKey key, UInt128 from, UInt128 to) => artifact.Document.Gaps.Any(gap =>
        gap.Key == key && MixedTraceWire.Time(gap.FromTimeFs) <= to && MixedTraceWire.Time(gap.UntilTimeFs) > from);
    private static void CheckProfile(string requested, string? stored = null)
    {
        if (MixedTraceWire.ProfileHash(requested) is null || stored is not null && requested != stored)
            throw MixedTraceWire.Error("UnsupportedProfile", "The exact declared mixed trace profile is required.", TraceOperationResult.Unsupported);
    }
    private static TraceInspectionMode Mode(string text) => text switch
    {
        "CurrentCatalogVerified" => TraceInspectionMode.CurrentCatalogVerified,
        "ArtifactBoundHistorical" => TraceInspectionMode.ArtifactBoundHistorical,
        _ => throw MixedTraceWire.Error("SourceMode", "An explicit registered source mode is required.")
    };

    private string MakeCursor(Position position)
    {
        byte[] body = Encoding.UTF8.GetBytes(CanonicalJson.Canonical(MixedTraceWire.Encode(position)));
        return Convert.ToBase64String(body) + "." + Convert.ToHexStringLower(HMACSHA256.HashData(store.CursorKey(), body));
    }
    private Position ReadCursor(string text, string binding)
    {
        if (text.Length is < 66 or > 1024) throw MixedTraceWire.Error("Cursor", "A finite authenticated continuation is required.");
        string[] fields = text.Split('.');
        if (fields.Length != 2 || !MixedTraceWire.IsHash(fields[1])) throw MixedTraceWire.Error("Cursor", "Malformed continuation.");
        byte[] body;
        try { body = Convert.FromBase64String(fields[0]); }
        catch (FormatException) { throw MixedTraceWire.Error("Cursor", "Malformed continuation."); }
        if (Convert.ToBase64String(body) != fields[0] ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(fields[1]), HMACSHA256.HashData(store.CursorKey(), body)))
            throw MixedTraceWire.Error("Cursor", "Continuation does not belong to this owned trace resource.");
        var (position, _) = MixedTraceWire.Parse<Position>(body, 512, "Cursor");
        if (position.Binding != binding || position.Offset < 1 || position.Page < 2)
            throw MixedTraceWire.Error("Cursor", "Continuation differs from the original selection or position.");
        return position;
    }
}
