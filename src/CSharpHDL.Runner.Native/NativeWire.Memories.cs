using System.Text.Json;
using CSharpHDL.Model;
using CSharpHDL.Traces;

namespace CSharpHDL.Runner.Native;

public static partial class NativeWire
{
    // Pure directed alias derivation for data validation. It does not construct
    // a runtime plan or give a parsed map execution/receipt authority.
    private static IReadOnlyDictionary<string, string> CanonicalCells(HardwareModel model, CancellationToken token)
    {
        var work = new WireWork(token); work.Add(model.Connections.Count + model.Storage.Count);
        var incoming = model.Connections.ToDictionary(c => c.To, c => c.From, StringComparer.Ordinal);
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var storage in model.Storage.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            Check(token);
            if (roots.ContainsKey(storage.Id)) continue;
            var path = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal); string cursor = storage.Id;
            while (!roots.ContainsKey(cursor))
            {
                work.Add(2);
                if (!seen.Add(cursor)) throw Error("AliasCycle", "Directed scalar port aliases contain a cycle.");
                path.Add(cursor);
                if (!incoming.TryGetValue(cursor, out var parent)) break;
                cursor = parent;
            }
            string root = roots.TryGetValue(cursor, out var known) ? known : cursor;
            foreach (var id in path) { work.Add(1); roots[id] = root; }
        }
        return roots;
    }

    private static object MemoriesData(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> files, CancellationToken token)
    {
        var memory = model.MemoryMetadata!; var l = memory.Limits; var work = new WireWork(token);
        work.Add(memory.ItemCount); work.Add(memory.WorkCount); work.Add(model.Instances.Count);
        var owners = model.Instances.ToDictionary(i => i.Instance, i => i.Id, StringComparer.Ordinal);
        object Row(IrElement row, string origin, params (string Key, object? Value)[] values)
        {
            work.Add(7 + values.Length);
            var data = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = row.Id, ["instanceId"] = owners[row.Instance], ["instancePath"] = row.Instance,
                ["declarationKey"] = row.Key, ["originId"] = origin, ["source"] = SourceJson(row.Source, files)
            };
            foreach (var value in values) data.Add(value.Key, value.Value);
            return data;
        }
        object Image(MemoryImage image) => image.Pages.Count != 0
            ? Row(image, image.OriginId, ("memoryId", image.MemoryId), ("policy", image.Policy.ToString()), ("encoding", image.Encoding),
                ("pages", image.Pages.Select(page => { work.Add(1); return new { text = page.Text, source = SourceJson(page.Source, files) }; }).ToArray()))
            : Row(image, image.OriginId, ("memoryId", image.MemoryId), ("policy", image.Policy.ToString()), ("encoding", image.Encoding),
                ("imageWords", image.ImageWords),
                ("wordUseSources", image.WordUseSources.Select(s => { work.Add(1); return SourceJson(s, files); }).ToArray()),
                ("constantBindingIds", image.ConstantBindingIds));
        return new
        {
            version = l.UsesLargeNativeAggregate ? MemoryModelMetadata.LargeMemoriesVersion : MemoryModelMetadata.MemoriesVersion,
            limits = new { maxWordWidth = l.MaxWordWidth, maxMemoryDepth = l.MaxMemoryDepth, maxFifoDepth = l.MaxFifoDepth,
                maxMemories = l.MaxMemories, maxPorts = l.MaxPorts, maxWordSlots = l.MaxWordSlots, maxMemoryBits = l.MaxMemoryBits,
                maxImageWords = l.MaxImageWords, maxImageBits = l.MaxImageBits, maxCatalogItems = l.MaxCatalogItems,
                maxProducerWork = l.MaxProducerWork, maxDecodedWork = l.MaxDecodedWork, maxTextCharacters = l.MaxTextCharacters },
            depthBindings = memory.DepthBindings.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => Row(d, d.OriginId,
                ("depth", d.Depth), ("argumentDeclaration", d.ArgumentDeclaration), ("dependencies", d.Dependencies))).ToArray(),
            declarations = memory.Memories.OrderBy(m => m.Id, StringComparer.Ordinal).Select(m => Row(m, m.OriginId,
                ("kind", m.Kind.ToString()), ("wordTypeId", m.WordTypeId), ("depth", m.Depth), ("depthBindingId", m.DepthBindingId),
                ("imageId", m.ImageId), ("readPortId", m.ReadPortId), ("writePortId", m.WritePortId))).ToArray(),
            readPorts = memory.ReadPorts.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => Row(p, p.OriginId,
                ("memoryId", p.MemoryId), ("clockId", p.ClockId), ("resetId", p.ResetId), ("enableId", p.EnableId),
                ("addressId", p.AddressId), ("resultRegisterId", p.ResultRegisterId), ("latencyCycles", p.LatencyCycles),
                ("collisionMode", p.CollisionMode?.ToString()))).ToArray(),
            writePorts = memory.WritePorts.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => Row(p, p.OriginId,
                ("memoryId", p.MemoryId), ("clockId", p.ClockId), ("resetId", p.ResetId), ("enableId", p.EnableId),
                ("addressId", p.AddressId), ("dataId", p.DataId))).ToArray(),
            images = memory.Images.OrderBy(i => i.Id, StringComparer.Ordinal).Select(Image).ToArray()
        };
    }

    private static object FifoData(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> files, CancellationToken token)
    {
        var memory = model.MemoryMetadata!; var work = new WireWork(token); work.Add(memory.FifoContracts.Count);
        return new { version = MemoryModelMetadata.FifoContractsVersion,
            declarations = memory.FifoContracts.OrderBy(f => f.Id, StringComparer.Ordinal).Select(f =>
            {
                work.Add(1 + f.Key.Length);
                return new { id = f.Id, instanceId = f.InstanceId, instancePath = f.Instance, declarationKey = f.Key,
                    originId = f.OriginId, source = SourceJson(f.Source, files), memoryId = f.MemoryId,
                    inputStreamId = f.InputStreamId, outputStreamId = f.OutputStreamId, resetId = f.ResetId,
                    flushId = f.FlushId, abortId = f.AbortId, capacity = f.Capacity, latencyCycles = f.LatencyCycles,
                    initiationInterval = f.InitiationInterval, domainGuard = f.DomainGuard };
            }).ToArray() };
    }
}
