using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed record ServiceVcdExport(string Vcd, string SidecarJson, string SidecarHash);
public sealed record ServiceImportedTrace(string Ndjson, string TraceHash, string TraceId,
    bool MetadataRestored, IReadOnlyList<string> Losses);

/// <summary>Bounded final-per-time projection. Imported metadata never restores native run authority.</summary>
public static partial class ServiceVcd
{
    private const int Limit = 2097152;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] DeclaredLosses = ["native phase/delta/intermediate values", "native source/instance/proof/run authority", "signedness and enum labels without verified sidecar", "native absolute time origin without verified sidecar"];
    private sealed record Variable(string Path, string[] Scope, string Name, string Code, int Width);
    private sealed record Frame(ulong Time, string[] Values);
    private sealed record Parsed(Variable[] Variables, Frame[] Frames);
    private static void Need(bool condition, string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest)
        => ServiceWire.Require(condition, code, message, outcome);
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(text)));
    private static void Bounded(string text)
        => Need(Utf8.GetByteCount(text) <= Limit, "FormatLimit", "Format payload exceeds 2 MiB.", TraceOperationResult.ResourceLimit);
    private static string Json(object value) => CanonicalJson.Canonical(JsonSerializer.SerializeToElement(value));
    private static T Guard<T>(Func<T> action)
    {
        try { return action(); }
        catch (ServiceContractException) { throw; }
        catch (TraceContractException e) { throw new ServiceContractException(e.Code, e.Message, e.Outcome); }
        catch (ProtocolContractException e) { throw new ServiceContractException(e.Code, e.Message, e.Code == "PayloadLimit" ? TraceOperationResult.ResourceLimit : TraceOperationResult.InvalidRequest); }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException or NullReferenceException)
        { throw new ServiceContractException("VcdFormat", "Malformed or unsupported bounded VCD projection."); }
    }
    private static string Name(string name)
        => name.Length > 0 && !name.StartsWith("chdl_", StringComparison.Ordinal) && (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$') ? name : "chdl_" + Convert.ToHexStringLower(Utf8.GetBytes(name));
    private static string Code(int index)
    { string code = ""; do { code = (char)('!' + index % 94) + code; index = index / 94 - 1; } while (index >= 0); return code; }

    public static ServiceVcdExport Export(ServiceTraceIndex index, ServiceTraceWindowRequest request,
        string origin, bool acknowledgeLoss) => Guard(() =>
    {
        Need(acknowledgeLoss, "LossAcknowledgement", "Projection requires explicit loss acknowledgement.");
        Need(!index.Header.IsWide, "TraceProjectionVersion", "This VCD sidecar requires a v1 recording.", TraceOperationResult.Unsupported);
        Need(request.Cursor == null && !request.CarryIn && request.Phase == null, "ProjectionSelection", "Export requires a complete unpaged window without phase filtering or carry-in.");
        var result = index.Query(request);
        Need(result.SelectionComplete && !result.HasMore && result.Cursor == null && result.Records.Count > 0,
            "IncompleteProjection", "Export requires a complete bounded window.", TraceOperationResult.Incomplete);
        var selected = request.SignalIds.Select(id => index.Header.Signals[index.Header.SignalIndices[id]])
            .Where(s => (request.InstanceId == null || request.InstanceId == s.InstanceId) && (request.ClockDomainId == null || request.ClockDomainId == s.ClockDomainId)).ToArray();
        var mapping = selected.Select((s, i) => new { code = Code(i), path = string.Join('/', s.InstancePath.Split('/').Select(Name).Append(Name(s.SignalId.Split('/')[^1]))), signalId = s.SignalId }).ToArray();
        Need(mapping.Select(m => m.path).Distinct(StringComparer.Ordinal).Count() == mapping.Length, "VcdNameCollision", "Distinct logical signals must have distinct exported hierarchy names.");
        UInt128 baseTime = TraceTime.Parse(origin).Femtoseconds;
        var text = new StringBuilder("$version CSharpHDL bounded projection $end\n$timescale 1fs $end\n");
        string[] activeScope = [];
        foreach (int i in Enumerable.Range(0, selected.Length).OrderBy(i => mapping[i].path, StringComparer.Ordinal))
        {
            string[] parts = mapping[i].path.Split('/');
            string[] scope = parts[..^1]; int common = 0;
            while (common < activeScope.Length && common < scope.Length && activeScope[common] == scope[common]) common++;
            for (int n = activeScope.Length; n > common; n--) text.Append("$upscope $end\n");
            foreach (string part in scope[common..]) text.Append("$scope module ").Append(part).Append(" $end\n");
            text.Append("$var wire ").Append(selected[i].Width).Append(' ').Append(mapping[i].code).Append(' ').Append(parts[^1]).Append(" $end\n");
            activeScope = scope;
        }
        foreach (string _ in activeScope) text.Append("$upscope $end\n");
        text.Append("$enddefinitions $end\n");
        foreach (var group in result.Records.GroupBy(r => r.Sample.GetProperty("time").GetString()!))
        {
            UInt128 time = TraceTime.Parse(group.Key).Femtoseconds;
            Need(time >= baseTime && time - baseTime <= long.MaxValue, "RelativeTimeRange", "Relative 1-fs ticks must fit signed 64 bits.");
            var final = group.Where(r => r.Sample.GetProperty("phase").GetString() is "Settled" or "StartupSettled")
                .GroupBy(r => r.Sample.GetProperty("signalId").GetString()!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
            Need(final.Count == selected.Length && selected.All(s => final.ContainsKey(s.SignalId)), "MissingSettledFrame", "Every projected time requires complete settled selected state.", TraceOperationResult.Incomplete);
            text.Append('#').Append((time - baseTime).ToString(CultureInfo.InvariantCulture)).Append('\n');
            for (int i = 0; i < selected.Length; i++) text.Append('b').Append(final[selected[i].SignalId].Sample.GetProperty("value").GetProperty("bits").GetString()!.ToLowerInvariant()).Append(' ').Append(mapping[i].code).Append('\n');
        }
        string vcd = text.ToString(); Bounded(vcd);
        string sidecar = Json(new { schema = "chdl.services.vcd-sidecar.v1", vcdHash = Hash(vcd), semanticHash = SemanticHash(vcd), origin,
            header = index.Header.Data, mapping, nativeAuthority = false, nativeLossless = false, losses = DeclaredLosses });
        Bounded(sidecar); return new ServiceVcdExport(vcd, sidecar, Hash(sidecar));
    });

    public static string SemanticHash(string vcd) => Guard(() => Digest(Parse(vcd)));
    private static string Digest(Parsed parsed)
    {
        int[] order = Enumerable.Range(0, parsed.Variables.Length).OrderBy(i => parsed.Variables[i].Path, StringComparer.Ordinal).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(object item) => hash.AppendData(Utf8.GetBytes(Json(item) + "\n"));
        Add(new { definitions = order.Select(i => new { path = parsed.Variables[i].Path, width = parsed.Variables[i].Width }).ToArray() });
        foreach (var frame in parsed.Frames) Add(new { time = frame.Time.ToString(CultureInfo.InvariantCulture), values = order.Select(i => frame.Values[i]).ToArray() });
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static Parsed Parse(string vcd)
    {
        Bounded(vcd); string[] tokens = vcd.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int at = 0; var frames = new List<Frame>();
        var variables = ParseTokens(() => at < tokens.Length ? tokens[at++] : null, (count, frame) =>
        {
            Need((long)(frames.Count + 1) * count <= 8192, "FormatLimit", "Imported snapshot count exceeds its bounded profile.", TraceOperationResult.ResourceLimit);
            frames.Add(frame);
        });
        return new(variables, frames.ToArray());
    }

    private static Variable[] ParseTokens(Func<string?> read, Action<int, Frame> accept)
    {
        bool timescale = false, definitions = false, dump = false; ulong time = 0; bool hasValues = false, any = false;
        var scopes = new List<string>(); var variables = new List<Variable>(); var paths = new HashSet<string>(StringComparer.Ordinal);
        var widths = new Dictionary<string, int>(StringComparer.Ordinal); var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string Next() => read() ?? throw ServiceWire.Error("TruncatedVcd", "Truncated VCD token sequence.", TraceOperationResult.Incomplete);
        void End() => Need(Next() == "$end", "VcdDirective", "Directive terminator required.");
        void Skip() { while (Next() != "$end") { } }
        void Flush()
        {
            if (!hasValues) return;
            Need(widths.Keys.All(values.ContainsKey), "IncompleteInitialValues", "Initial projected state must define every code.", TraceOperationResult.Incomplete);
            accept(variables.Count, new Frame(time, variables.Select(v => values[v.Code]).ToArray()));
            any = true;
        }
        while (read() is { } token)
        {
            if (!definitions)
            {
                if (token is "$date" or "$version" or "$comment") { Skip(); continue; }
                if (token == "$timescale")
                {
                    Need(!timescale, "VcdTimescale", "One exact timescale required.");
                    string unit = "";
                    for (string part; (part = Next()) != "$end";)
                    {
                        Need(unit.Length + part.Length <= 3, "VcdTimescale", "Only exact 1fs VCD is supported.", TraceOperationResult.Unsupported);
                        unit += part;
                    }
                    Need(unit == "1fs", "VcdTimescale", "Only exact 1fs VCD is supported.", TraceOperationResult.Unsupported);
                    timescale = true; continue;
                }
                if (token == "$scope")
                { Need(Next() is "module" or "begin" or "fork" or "function" or "task", "VcdScope", "Unsupported scope kind."); string name = Next(); Need(name.Length is > 0 and <= 512 && !name.Contains('/'), "VcdScope", "Bounded hierarchy component required."); scopes.Add(name); Need(scopes.Count <= 32, "VcdScope", "Scope nesting exceeds 32."); End(); continue; }
                if (token == "$upscope") { Need(scopes.Count > 0, "VcdScope", "Unmatched upscope."); scopes.RemoveAt(scopes.Count - 1); End(); continue; }
                if (token == "$var")
                {
                    Need(Next() is "wire" or "reg" or "logic" or "tri" or "integer" or "parameter" or "time" or "bit", "VcdVariable", "Only binary logic declarations are supported.", TraceOperationResult.Unsupported);
                    string widthText = Next(); Need(int.TryParse(widthText, NumberStyles.None, CultureInfo.InvariantCulture, out int width) && width is >= 1 and <= 4096 && widthText == width.ToString(CultureInfo.InvariantCulture), "VcdWidth", "Canonical bounded width required.");
                    string code = Next(), name = Next(), end = Next();
                    Need(code.Length is > 0 and <= 16 && code.All(c => c is >= '!' and <= '~') && name.Length is > 0 and <= 512 && !name.Contains('/'), "VcdVariable", "Bounded printable code/reference required.");
                    if (end != "$end")
                    {
                        Need(end.StartsWith('[') && end.EndsWith(']'), "VcdRange", "Unsupported reference suffix.");
                        string[] range = end[1..^1].Split(':');
                        Need(range.Length is 1 or 2 && range.All(r => int.TryParse(r, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n <= 1048576), "VcdRange", "Bounded index range required.");
                        if (range.Length == 1) { Need(width == 1, "VcdRange", "Single index is scalar."); name += end; }
                        else Need(Math.Abs(int.Parse(range[0], CultureInfo.InvariantCulture) - int.Parse(range[1], CultureInfo.InvariantCulture)) + 1 == width, "VcdRange", "Range/width mismatch.");
                        End();
                    }
                    string path = string.Join('/', scopes.Append(name));
                    Need(paths.Add(path) && variables.Count < 32, "VcdVariable", "Duplicate hierarchy or more than 32 variables.");
                    Need(!widths.TryGetValue(code, out int prior) || prior == width, "VcdAlias", "Aliased codes must have identical widths.");
                    widths[code] = width; variables.Add(new(path, scopes.ToArray(), name, code, width)); continue;
                }
                if (token == "$enddefinitions") { End(); Need(timescale && scopes.Count == 0 && variables.Count > 0, "VcdDefinitions", "Complete balanced definitions and exact timescale required."); definitions = true; continue; }
                throw new ServiceContractException("VcdDirective", "Unknown or misplaced VCD definition.");
            }
            if (token == "$comment") { Skip(); continue; }
            if (token is "$dumpvars" or "$dumpall" or "$dumpon" or "$dumpoff") { Need(!dump, "VcdDump", "Nested dump directives are unsupported."); dump = true; continue; }
            if (token == "$end") { Need(dump, "VcdDump", "Unmatched dump terminator."); dump = false; continue; }
            if (token.StartsWith('#'))
            {
                string number = token[1..]; Need(number.Length > 0 && number.Length <= 19 && number.All(char.IsAsciiDigit) &&
                    (number == "0" || number[0] != '0') && ulong.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out ulong next) && next <= long.MaxValue,
                    "VcdTime", "Canonical signed-64 nonnegative ticks required.");
                ulong nextTime = ulong.Parse(number, CultureInfo.InvariantCulture); Need(nextTime >= time, "VcdTime", "Ticks must be monotonic.");
                if (nextTime != time) Flush(); time = nextTime; continue;
            }
            string bits, id;
            if (token[0] is 'b' or 'B') { bits = token[1..].ToUpperInvariant(); id = Next(); }
            else { Need(token.Length >= 2 && token[0] is '0' or '1' or 'x' or 'X' or 'z' or 'Z', "VcdValue", "Only binary/scalar 01XZ changes are supported.", TraceOperationResult.Unsupported); bits = token[..1].ToUpperInvariant(); id = token[1..]; }
            Need(widths.TryGetValue(id, out int declared) && bits.Length > 0 && bits.Length <= declared && bits.All(c => c is '0' or '1' or 'X' or 'Z'), "VcdValue", "Value must bind a declared exact-width code.");
            if (token[0] is not ('b' or 'B')) Need(declared == 1, "VcdValue", "Scalar changes require scalar declarations.");
            values[id] = bits.PadLeft(declared, bits[0] is 'X' or 'Z' ? bits[0] : '0'); hasValues = true;
        }
        Need(definitions && !dump, "TruncatedVcd", "Complete VCD definitions/dump terminator required.", TraceOperationResult.Incomplete);
        Flush(); Need(any, "IncompleteInitialValues", "A complete initial state is required.", TraceOperationResult.Incomplete);
        return variables.ToArray();
    }

    private static void Closed(JsonElement value, params string[] fields)
        => Need(value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == fields.Length && fields.All(f => value.TryGetProperty(f, out _)), "SidecarSchema", "Closed complete projection sidecar required.");

    public static ServiceImportedTrace Import(string vcd, string? sidecar, string? expectedSidecarHash, bool acknowledgeLoss) => Guard(() =>
    {
        Need(acknowledgeLoss, "LossAcknowledgement", "Import requires explicit loss acknowledgement.");
        var parsed = Parse(vcd); string rawHash = Hash(vcd), traceId = "imported-" + rawHash[..24];
        UInt128 origin = 0; JsonObject header; bool restored = sidecar != null;
        var losses = DeclaredLosses.Take(restored ? 2 : DeclaredLosses.Length).ToList();
        if (sidecar != null)
        {
            Bounded(sidecar);
            Need(expectedSidecarHash != null && TraceWire.IsHash(expectedSidecarHash) && Hash(sidecar) == expectedSidecarHash,
                "SidecarIntegrity", "Sidecar needs an exact trusted-host commitment.", TraceOperationResult.IntegrityMismatch);
            var s = CanonicalJson.Parse(sidecar, Limit);
            Closed(s, "schema", "vcdHash", "semanticHash", "origin", "header", "mapping", "nativeAuthority", "nativeLossless", "losses");
            Need(s.GetProperty("schema").GetString() == "chdl.services.vcd-sidecar.v1" && !s.GetProperty("nativeAuthority").GetBoolean() && !s.GetProperty("nativeLossless").GetBoolean(), "SidecarSchema", "Projection cannot claim native authority or losslessness.");
            Need(TraceWire.IsHash(s.GetProperty("vcdHash").GetString()!) && s.GetProperty("semanticHash").GetString() == Digest(parsed),
                "SidecarProjection", "Sidecar final projection differs from the imported VCD.", TraceOperationResult.IntegrityMismatch);
            Need(s.GetProperty("losses").EnumerateArray().Select(v => v.GetString()).SequenceEqual(DeclaredLosses), "SidecarSchema", "Declared projection losses differ.");
            origin = TraceTime.Parse(s.GetProperty("origin").GetString()!).Femtoseconds;
            var original = ServiceTraceFormat.ParseHeader(Utf8.GetBytes(s.GetProperty("header").GetRawText()));
            var mapping = new Dictionary<string, string>(StringComparer.Ordinal); var logicalIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in s.GetProperty("mapping").EnumerateArray())
            {
                Closed(item, "code", "path", "signalId"); string path = item.GetProperty("path").GetString()!, id = item.GetProperty("signalId").GetString()!, code = item.GetProperty("code").GetString()!;
                Need(code.Length is > 0 and <= 16 && code.All(c => c is >= '!' and <= '~') && mapping.TryAdd(path, id) && logicalIds.Add(id) && original.SignalIndices.ContainsKey(id), "SidecarMapping", "Unique exact original signal mapping required.");
            }
            Need(mapping.Count == parsed.Variables.Length && parsed.Variables.All(v => mapping.TryGetValue(v.Path, out var id) && original.Signals[original.SignalIndices[id]].Width == v.Width), "SidecarMapping", "Sidecar hierarchy/width differs from VCD.");
            header = JsonNode.Parse(original.Data.GetRawText())!.AsObject();
            header["signals"] = new JsonArray(parsed.Variables.Select(v => JsonNode.Parse(original.Data.GetProperty("signals")[original.SignalIndices[mapping[v.Path]]].GetRawText())).ToArray());
            var selected = header["signals"]!.AsArray();
            void Filter(string collection, string key, string selectionKey)
            {
                var ids = selected.Select(v => v![selectionKey]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                header[collection] = new JsonArray(header[collection]!.AsArray().Where(v => ids.Contains(v![key]!.GetValue<string>())).Select(v => v!.DeepClone()).ToArray());
            }
            Filter("instances", "instanceId", "instanceId"); Filter("types", "id", "typeId");
            var clockIds = header["instances"]!.AsArray().Select(i => i!["clockId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var domainIds = header["instances"]!.AsArray().Select(i => i!["clockDomainId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            header["clocks"] = new JsonArray(header["clocks"]!.AsArray().Where(c => clockIds.Contains(c!["clockId"]!.GetValue<string>())).Select(c => c!.DeepClone()).ToArray());
            header["clockDomains"] = new JsonArray(header["clockDomains"]!.AsArray().Where(c => domainIds.Contains(c!["clockDomainId"]!.GetValue<string>())).Select(c => c!.DeepClone()).ToArray());
            if (s.GetProperty("vcdHash").GetString() != rawHash) losses.Add("VCD bytes normalized; verified final projection unchanged");
        }
        else
        {
            Need(expectedSidecarHash == null, "MissingSidecar", "A sidecar commitment without its data is unusable.");
            header = SyntheticHeader(parsed.Variables, rawHash, traceId);
        }
        header["traceId"] = traceId; header["synthetic"] = true; header["sourceWitnessOnly"] = true;
        header["sampleCount"] = checked(parsed.Frames.Length * parsed.Variables.Length).ToString(CultureInfo.InvariantCulture);
        foreach (string name in new[] { "clocks", "clockDomains" }) foreach (var declaration in header[name]!.AsArray()) declaration!["synthetic"] = true;
        string headerText = CanonicalJson.Canonical(CanonicalJson.Parse(header.ToJsonString(), 16384));
        var importedHeader = ServiceTraceFormat.ParseHeader(Utf8.GetBytes(headerText)); var ndjson = new StringBuilder(headerText).Append('\n'); ulong ordinal = 0;
        foreach (var frame in parsed.Frames)
        {
            Need((UInt128)frame.Time <= UInt128.MaxValue - origin, "OriginOverflow", "Restored origin and relative time overflow exact UInt128.");
            for (int i = 0; i < parsed.Variables.Length; i++)
            {
                string row = SampleRow(importedHeader.Signals[i], ordinal++, origin + frame.Time, frame.Values[i]);
                ndjson.Append(row).Append('\n'); Need(ndjson.Length <= Limit, "FormatLimit", "Imported NDJSON exceeds 2 MiB.", TraceOperationResult.ResourceLimit);
            }
        }
        string output = ndjson.ToString(); Bounded(output);
        return new ServiceImportedTrace(output, Hash(output), traceId, restored, Array.AsReadOnly(losses.ToArray()));
    });

    private static JsonObject SyntheticHeader(Variable[] variables, string rawHash, string traceId)
    {
        string text = "Imported VCD " + rawHash + ". No original source or native execution authority.\n";
        var source = new { path = "ImportedVcd.txt", hash = Hash(text), sourceUtf16Length = text.Length, start = 0, length = text.Length };
        string Instance(Variable v) => v.Scope.Length == 0 ? "chdl_root" : string.Join('/', v.Scope.Select(Name));
        var instances = variables.Select(Instance).Distinct(StringComparer.Ordinal).Select((path, i) => new { instanceId = "imported/instance-" + i, path }).ToArray();
        var cells = variables.Select(v => v.Code).Distinct(StringComparer.Ordinal).Select((code, i) => (code, id: "imported/cell-" + i)).ToDictionary(p => p.code, p => p.id, StringComparer.Ordinal);
        return JsonNode.Parse(Json(new { schema = ServiceTraceFormat.Schema, traceId, synthetic = true, timeUnit = "fs", sampleCount = "1", sourceWitnessOnly = true,
            sources = new[] { new { path = source.path, hash = source.hash, utf16Length = text.Length, text } },
            clockDomains = new[] { new { clockDomainId = "imported/domain", synthetic = true } }, clocks = new[] { new { clockId = "imported/clock", clockDomainId = "imported/domain", synthetic = true } },
            instances = instances.Select(i => new { i.instanceId, i.path, declaration = "ImportedVcd.Signal", source, clockDomainId = "imported/domain", clockId = "imported/clock" }).ToArray(),
            types = variables.Select(v => v.Width).Distinct().Select(w => new { id = "imported/bits-" + w, kind = "Bits", width = w, signed = false, valueDomain = "Bits4" }).ToArray(),
            signals = variables.Select((v, i) => new { signalId = "imported/signal-" + i, instanceId = instances.Single(n => n.path == Instance(v)).instanceId,
                instancePath = Instance(v), canonicalCellId = cells[v.Code], typeId = "imported/bits-" + v.Width, width = v.Width, signed = false, valueDomain = "Bits4", source }).ToArray() }))!.AsObject();
    }

    private static string SampleRow(ServiceTraceSignal signal, ulong ordinal, UInt128 time, string bits)
    {
        var value = new TraceValue(signal.Width, signal.Signed, signal.ValueDomain, bits);
        string row = Json(new { ordinal = ordinal.ToString(CultureInfo.InvariantCulture), time = time.ToString(CultureInfo.InvariantCulture),
            clockDomainId = signal.ClockDomainId, clockId = signal.ClockId, delta = 0, phase = "Settled", instanceId = signal.InstanceId,
            signalId = signal.SignalId, typeId = signal.TypeId, width = value.Width, signed = value.Signed, valueDomain = value.Domain, bits = value.Bits });
        Need(Utf8.GetByteCount(row) + 1 <= 4096, "FormatLimit", "Imported sample exceeds the NDJSON row bound.", TraceOperationResult.ResourceLimit);
        return row;
    }
}
