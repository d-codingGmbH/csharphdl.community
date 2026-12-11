using System.Text.Json;
using CSharpHDL.Traces;

namespace CSharpHDL.Services;

public sealed partial class ServiceTraceIndex
{
    public object ClientHeader => Header.IsWide ? new
    {
        schema = ServiceTraceFormat.CatalogSchema, Header.TraceId, timeUnit = "fs", sourceWitnessOnly = true,
        catalogSha256 = body.CatalogHash, signalCount = Header.Signals.Count, pageSize = 64
    } : Header.Data;

    public object ReadCatalogPage(int offset, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Need(Header.IsWide, "CatalogVersion", "Select a wide capture for catalog paging.", TraceOperationResult.Unsupported);
        Need(offset >= 0 && offset < Header.Signals.Count, "CatalogPage", "Catalog offset is outside the complete signal table.", TraceOperationResult.NotCaptured);
        CheckSource(readBudget: options.MaxReadBytes);
        var sourceTexts = Header.Data.GetProperty("sources").EnumerateArray().ToDictionary(
            source => source.GetProperty("path").GetString()!, source => source.GetProperty("text").GetString()!, StringComparer.Ordinal);
        var page = Header.Signals.Skip(offset).Take(64).ToArray();
        var instanceIds = page.Select(signal => signal.InstanceId).ToHashSet(StringComparer.Ordinal);
        var instances = Header.Data.GetProperty("instances").EnumerateArray()
            .Where(item => instanceIds.Contains(item.GetProperty("instanceId").GetString()!)).ToArray();
        // The viewport needs layout and labels. Exact enum encodings and full source
        // texts remain indexed and never repeat in each catalog reply.
        var types = page.Select(signal => signal.TypeId).Distinct(StringComparer.Ordinal).Select(id =>
        {
            var type = Header.Types[id];
            return new { id, kind = type.GetProperty("kind").GetString(), width = type.GetProperty("width").GetInt32(),
                signed = type.GetProperty("signed").GetBoolean(), valueDomain = type.GetProperty("valueDomain").GetString() };
        }).ToArray();
        var signals = page.Select(signal =>
        {
            TraceSourceSpan span = signal.Source;
            string text = sourceTexts[span.Path];
            string label = text.Substring(span.Start, Math.Min(span.Length, 96));
            var projection = new { signal.SignalId, signal.InstanceId, signal.InstancePath, signal.CanonicalCellId, signal.TypeId,
                signal.Width, signal.Signed, signal.ValueDomain, signal.Source, label };
            if (!Header.IsMultiRoot) return (object)projection;
            return new { signal.SignalId, signal.InstanceId, signal.InstancePath, signal.CanonicalCellId, signal.TypeId,
                signal.Width, signal.Signed, signal.ValueDomain, signal.Source, label, signal.ClockId, signal.ClockDomainId };
        }).ToArray();
        int next = offset + page.Length;
        cancellation.ThrowIfCancellationRequested();
        return new { IndexIdentity, TraceHash, catalogSha256 = body.CatalogHash, offset, next = next < Header.Signals.Count ? (int?)next : null, instances, types, signals };
    }
}
