using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;

namespace CSharpHDL.Comparison;

internal static class AuthoredSimulatorPlan
{
    internal const string Schema = "chdl.native-comparison.plan.v1";
    internal const int MaximumBytes = 4 * 1024 * 1024;

    internal static JsonElement Read(JsonElement input, JsonElement parameters, CancellationToken token)
    {
        if (input.ValueKind != JsonValueKind.Object)
            throw Invalid("An authored comparison requires an object.");
        if (CanonicalJson.CountCanonicalUtf8(input, token) > MaximumBytes)
            throw Invalid("The authored comparison exceeds 4 MiB.");
        var plan = CanonicalJson.Parse(Encoding.UTF8.GetBytes(input.GetRawText()), MaximumBytes, token);
        Closed(plan, "schema", "id", "seed", "initialInputs", "stimulus", "expected", "requiredCheckIds");
        if (Text(plan.GetProperty("schema")) != Schema)
            throw Invalid("Select the explicit authored comparison plan schema.");
        Identifier(plan.GetProperty("id"));
        string seed = Text(plan.GetProperty("seed"));
        if (!ulong.TryParse(seed, NumberStyles.None, CultureInfo.InvariantCulture, out ulong numericSeed) ||
            numericSeed.ToString(CultureInfo.InvariantCulture) != seed)
            throw Invalid("The plan requires a canonical unsigned seed.");
        var seeds = plan.GetProperty("initialInputs");
        if (seeds.ValueKind != JsonValueKind.Object) throw Invalid("Complete typed input seeds are required.");
        var times = new HashSet<UInt128>();
        var eventIds = new HashSet<string>(StringComparer.Ordinal);
        UInt128 last = 0;
        foreach (var batch in Rows(plan.GetProperty("stimulus")))
        {
            token.ThrowIfCancellationRequested();
            Closed(batch, "time", "events");
            var time = Time(batch);
            if (time <= last) throw Invalid("Input times must be positive, unique and ordered.");
            last = time;
            times.Add(time);
            var events = batch.GetProperty("events");
            foreach (var e in Rows(events))
            {
                Closed(e, "id", "target", "value");
                if (!eventIds.Add(Identifier(e.GetProperty("id")))) throw Invalid("Input event IDs must be unique.");
                _ = Identifier(e.GetProperty("target"));
            }
            if (events.GetArrayLength() == 0) throw Invalid("Each input batch must contain an assignment.");
        }

        int count = 0, lastPhase = -1;
        last = 0;
        foreach (var sample in Rows(plan.GetProperty("expected")))
        {
            token.ThrowIfCancellationRequested();
            Closed(sample, "time", "phase", "values");
            var time = Time(sample);
            int phase = Text(sample.GetProperty("phase")) switch
            {
                "StartupSettled" when time == 0 => 0,
                "PreCommit" when times.Contains(time) => 1,
                "Settled" when times.Contains(time) => 2,
                _ => throw Invalid("Each observation requires a supported exact phase on an authored input boundary.")
            };
            if (time < last || time == last && phase <= lastPhase)
                throw Invalid("Observation batches must be unique and in simulator order.");
            (last, lastPhase) = (time, phase);
            var values = sample.GetProperty("values");
            if (values.ValueKind != JsonValueKind.Object) throw Invalid("Typed observation values require an object.");
            int width = values.EnumerateObject().Count();
            if (width == 0) throw Invalid("An observation batch must contain a typed value.");
            count += width;
        }

        var ids = Rows(plan.GetProperty("requiredCheckIds")).Select(Identifier).ToArray();
        if (count == 0 || count != ids.Length || ids.Distinct(StringComparer.Ordinal).Count() != count)
            throw Invalid("Exactly one unique mandatory check ID is required per authored value.");
        var normalized = JsonNode.Parse(plan.GetRawText())!.AsObject();
        normalized["parameters"] = JsonNode.Parse(parameters.GetRawText());
        normalized["seedPolicy"] = "authored-exact";
        normalized["requiredSampleRecords"] = count;
        return CanonicalJson.Parse(normalized.ToJsonString(), MaximumBytes);
    }

    private static void Closed(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != names.Length ||
            !names.All(name => value.TryGetProperty(name, out _)))
            throw Invalid("An authored plan object has unexpected or missing fields.");
    }

    private static string Identifier(JsonElement value)
    {
        string id = Text(value);
        if (id.Length is < 1 or > 96 ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '/')))
            throw Invalid("A bounded ASCII plan, event or check ID is required.");
        return id;
    }

    private static UInt128 Time(JsonElement value)
    {
        string text = Text(value.GetProperty("time"));
        if (!UInt128.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var time) ||
            time.ToString(CultureInfo.InvariantCulture) != text)
            throw Invalid("Canonical exact femtosecond timestamps are required.");
        return time;
    }

    private static JsonElement.ArrayEnumerator Rows(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray() : throw Invalid("An authored plan table must be an array.");
    private static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw Invalid("An authored plan field must be a string.");

    private static ProtocolContractException Invalid(string message) => new("AuthoredComparison", message);
}

internal sealed class SimulatorComparisonEvidence : IDisposable
{
    internal const string SummarySchema = "chdl.native-comparison.summary.v1";
    private const int MaximumRecordBytes = 32 * 1024;
    private const int MaximumEvidenceBytes = 16 * 1024 * 1024;
    private const string RecordsName = "records.ndjson";
    private readonly string target, staging;
    private readonly FileStream stream;
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly int maxBytes;
    private readonly CancellationToken token;
    private bool published;
    private int count;
    private JsonElement? firstMismatch;
    internal string RunId { get; } = Guid.NewGuid().ToString("N");

    internal SimulatorComparisonEvidence(string directory, int maxBytes, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new IOException("Comparison evidence requires an absolute output directory.");
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        for (var parent = Directory.GetParent(target); parent is not null; parent = parent.Parent)
            if ((parent.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Comparison evidence requires an existing ordinary parent directory.");
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException("Comparison evidence requires a fresh output directory.");

        this.maxBytes = Math.Min(maxBytes, MaximumEvidenceBytes);
        this.token = token;
        staging = target + "." + RunId + ".building";
        Directory.CreateDirectory(staging);
        try { stream = new FileStream(Path.Combine(staging, RecordsName), FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch { Directory.Delete(staging); throw; }
    }

    internal void Write(JsonElement record)
    {
        token.ThrowIfCancellationRequested();
        var row = JsonSerializer.SerializeToElement(new { ordinal = count, runId = RunId, record });
        string line = CanonicalJson.Canonical(row) + "\n";
        int length = Encoding.UTF8.GetByteCount(line);
        if (length > MaximumRecordBytes || length > maxBytes - stream.Position)
            throw new ProtocolContractException("ComparisonBytes", "Complete streamed comparison evidence exceeds its budget.");
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        stream.Write(bytes);
        hash.AppendData(bytes);
        count++;
        if (firstMismatch is null && record.GetProperty("state").GetString() == "Mismatch") firstMismatch = row;
    }

    internal JsonElement Publish(string backend, string requestIdentity, string receiptId, JsonElement manifest, string manifestIdentity, JsonElement context,
        string status, int required, int mismatches, string toolOutputHash, int harnessBytes, int toolOutputBytes, string executionProfileHash,
        int stimulusBytes=0)
    {
        token.ThrowIfCancellationRequested();
        if (count != required) throw new IOException("The complete ordered comparison was not written.");
        long bytes = stream.Position;
        stream.Dispose();
        string sha256 = Hex(hash.GetHashAndReset());
        using (var readback = File.OpenRead(Path.Combine(staging, RecordsName)))
        using (var verify = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            byte[] buffer = new byte[8192];
            int length;
            while ((length = readback.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                verify.AppendData(buffer.AsSpan(0, length));
            }
            if (readback.Length != bytes || Hex(verify.GetHashAndReset()) != sha256) throw new IOException("Comparison evidence changed before publication.");
        }
        var summary = JsonSerializer.SerializeToElement(new { schema = SummarySchema, backend, runId = RunId, requestIdentity,
            receiptId, manifestIdentity, identity = manifest.GetProperty("identity"), artifactSetHash = manifest.GetProperty("artifactSetHash"),
            map = manifest.GetProperty("map"), context, status, nativeOutcome = "Completed", requiredSamples = required,
            comparedSamples = count, mismatchCount = mismatches, firstMismatch, harnessBytes, stimulusBytes, toolOutputBytes, toolOutputHash, executionProfileHash,
            records = new { path = RecordsName, encoding = "canonical-jsonl-v1", byteLength = bytes, sha256 } });
        string json = CanonicalJson.Canonical(summary) + "\n";
        if (Encoding.UTF8.GetByteCount(json) > 65536) throw new ProtocolContractException("ComparisonBytes", "Comparison summary exceeds 64 KiB.");
        File.WriteAllText(Path.Combine(staging, "summary.json"), json);
        token.ThrowIfCancellationRequested();
        Directory.Move(staging, target);
        published = true;
        return summary;
    }

    private static string Hex(byte[] value) => Convert.ToHexString(value).ToLowerInvariant();

    public void Dispose()
    {
        stream.Dispose();
        hash.Dispose();
        if (!published && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
    }
}

internal static class SimulatorComparisonTransport
{
    internal static void Read(string stdout, string runId, int count, CancellationToken token,
        Action<int, string, string, string> observe, Func<string, bool, Exception> failure)
    {
        if (!stdout.EndsWith('\n')) throw failure("TruncatedTransport", true);
        int linesCount = stdout.AsSpan().Count('\n');
        if (linesCount < count + 1) throw failure("MissingSamples", true);
        if (linesCount > count + 1) throw failure("ExtraSamples", false);
        using var lines = new StringReader(stdout);
        for (int ordinal = 0; ordinal < count; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            string? line = lines.ReadLine();
            if (line is null || line.StartsWith("CHDL_END|", StringComparison.Ordinal))
                throw failure("MissingSamples", true);
            var fields = line.Split('|', 7);
            if (fields.Length != 6 || fields[0] != "CHDL" || fields[1] != runId ||
                fields[2] != ordinal.ToString(CultureInfo.InvariantCulture))
                throw failure("SampleTransport", false);
            observe(ordinal, fields[3], fields[4], fields[5]);
        }
        string footer = $"CHDL_END|{runId}|{count.ToString(CultureInfo.InvariantCulture)}";
        var last = lines.ReadLine();
        if (last != footer) throw failure(last is null ? "MissingFooter" : "SampleTransport", last is null);
        if (lines.ReadLine() is not null) throw failure("ExtraSamples", false);
    }
}
