using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    // This audits neutral declaration data. It neither evaluates user code nor
    // supplies RAM/FIFO execution; the latter belongs to the native interpreter.
    internal static class MemoryVerifier
    {
        internal static string Kind(IrElement element)
        {
            if (element is MemoryDefinition) return MemoryDefinition.ElementKind;
            if (element is MemoryReadPort) return MemoryReadPort.ElementKind;
            if (element is MemoryWritePort) return MemoryWritePort.ElementKind;
            if (element is MemoryImage) return MemoryImage.ElementKind;
            if (element is MemoryDepthBinding) return MemoryDepthBinding.ElementKind;
            if (element is MemoryFifoContract) return MemoryFifoContract.ElementKind;
            return "unsupported-memory-row";
        }

        internal static IReadOnlyList<IrFinding> Preflight(HardwareModel model, CancellationToken token, IrVerificationLimits requested)
        {
            token.ThrowIfCancellationRequested();
            var findings = new List<IrFinding>();
            var at = model.Instances.FirstOrDefault()?.Source;
            var memory = model.MemoryMetadata;
            if (memory == null)
            { findings.Add(new IrFinding("MissingMetadata", "M16 requires its complete memory and FIFO catalogs, including explicit empty groups.", model.Id, at)); return findings; }
            var l = memory.Limits; bool m17 = IrProfile.IsM17(model.Profile);
            if (!ValidLimits(l, m17))
            { findings.Add(new IrFinding("InvalidConfiguration", "Memory limits must stay within the finite admitted envelope.", model.Id, at)); return findings; }
            if (memory.Memories.Count > l.MaxMemories)
            { findings.Add(new IrFinding("ResourceLimit", "Memory declaration count exceeds the effective catalog budget.", model.Id, at)); return findings; }
            if ((long)memory.ReadPorts.Count + memory.WritePorts.Count > l.MaxPorts)
            { findings.Add(new IrFinding("ResourceLimit", "Memory port count exceeds the effective catalog budget.", model.Id, at)); return findings; }
            if (memory.ItemCount > l.MaxCatalogItems || memory.ProducerWork > l.MaxProducerWork || memory.WorkCount > l.MaxDecodedWork || memory.TextCharacters > l.MaxTextCharacters)
            { findings.Add(new IrFinding("ResourceLimit", "Memory catalogs exceed their effective record/producer/decoded/text budget.", model.Id, at)); return findings; }
            var scalarLimits = model.Metadata?.Configuration?.Limits;
            int elementCap = Math.Min(requested.MaxElements, scalarLimits != null && scalarLimits.MaxElements > 0 ? scalarLimits.MaxElements : 100000);
            int depthCap = Math.Min(requested.MaxDepth, scalarLimits != null && scalarLimits.MaxDepth > 0 ? scalarLimits.MaxDepth : 128);
            long producerCap = Math.Min(l.MaxProducerWork, scalarLimits != null && scalarLimits.MaxExpansionWork > 0 ? scalarLimits.MaxExpansionWork : 100000);
            long rows = (long)model.Sources.Count + model.Instances.Count + model.Storage.Count + model.Expressions.Count +
                model.Processes.Count + model.Connections.Count + (m17 ? 0 : (model.Metadata?.ItemCount ?? 0) + memory.ItemCount);
            long producer = m17 ? rows + (model.Metadata?.ItemCount ?? 0) + memory.ProducerWork + (model.RegisterMetadata?.ProducerWork ?? 0) : rows - memory.ItemCount + memory.ProducerWork;
            bool Charge(long addedRows, long references, IrElement row = null)
            {
                token.ThrowIfCancellationRequested();
                if (addedRows > elementCap - rows || addedRows + references > producerCap - producer)
                {
                    findings.Add(new IrFinding("ResourceLimit", "Combined scalar/memory nested records or producer references exceed the effective budget before indexing.", row?.Id ?? model.Id, row?.Source ?? at));
                    return false;
                }
                rows += addedRows; producer += addedRows + references; return true;
            }
            if (!Charge(0, 0)) return findings;
            foreach (var expression in model.Expressions)
                if (!Charge(0, 1L + expression.Arguments.Count + (expression.Target == null ? 0 : 1), expression)) return findings;
            foreach (var connection in model.Connections)
                if (!Charge(0, 2, connection)) return findings;
            foreach (var process in model.Processes)
            {
                if (!Charge(process.Locals.Count, process.Clock == null ? 0 : 1, process)) return findings;
                var pending = new Stack<Tuple<IReadOnlyList<IrStatement>, int>>();
                pending.Push(Tuple.Create(process.Body, 0));
                while (pending.Count != 0)
                {
                    token.ThrowIfCancellationRequested(); var body = pending.Pop();
                    if (body.Item2 > depthCap)
                    { findings.Add(new IrFinding("ResourceLimit", "Statement nesting exceeds the effective depth before indexing.", process.Id, process.Source)); return findings; }
                    foreach (var statement in body.Item1)
                    {
                        // Value/target/argument references spend producer work,
                        // not additional semantic executable-element rows.
                        if (!Charge(1, 1L + (statement.Target == null ? 0 : 1), statement)) return findings;
                        if (statement.WhenFalse.Count != 0) pending.Push(Tuple.Create(statement.WhenFalse, body.Item2 + 1));
                        if (statement.WhenTrue.Count != 0) pending.Push(Tuple.Create(statement.WhenTrue, body.Item2 + 1));
                    }
                }
            }
            long sourceCharacters = 0;
            foreach (var source in model.Sources)
            { token.ThrowIfCancellationRequested(); sourceCharacters += Math.Max(0, source.Utf16Length); }
            if (sourceCharacters > (m17 ? NativeLimits.MaximumSourceCatalogCharacters : 16777216))
            { findings.Add(new IrFinding("ResourceLimit", "Memory profile source catalog exceeds the absolute UTF-16 text cap.", model.Id, at)); return findings; }
            return findings;
        }

        private static bool ValidLimits(MemoryLimits l, bool m17) => l != null &&
            l.MaxWordWidth > 0 && l.MaxWordWidth <= MemoryLimits.MaximumWordWidth && l.MaxMemoryDepth > 0 && l.MaxMemoryDepth <= MemoryLimits.MaximumDepth && l.MaxFifoDepth > 0 && l.MaxFifoDepth <= MemoryLimits.MaximumFifoDepth &&
            l.MaxMemories >= 0 && l.MaxMemories <= (m17 ? MemoryLimits.MaximumNativeMemories : MemoryLimits.MaximumLegacyMemories) &&
            l.MaxPorts >= 0 && l.MaxPorts <= (m17 ? MemoryLimits.MaximumNativePorts : MemoryLimits.MaximumLegacyPorts) &&
            l.MaxWordSlots >= 0 && l.MaxWordSlots <= (m17 ? MemoryLimits.MaximumNativeWordSlots : MemoryLimits.MaximumWordSlots) &&
            l.MaxMemoryBits >= 0 && l.MaxMemoryBits <= (m17 ? MemoryLimits.MaximumNativeMemoryBits : MemoryLimits.MaximumBits) &&
            l.MaxImageWords >= 0 && l.MaxImageWords <= (m17 ? MemoryLimits.MaximumNativeWordSlots : MemoryLimits.MaximumImageWords) &&
            l.MaxImageBits >= 0 && l.MaxImageBits <= (m17 ? MemoryLimits.MaximumNativeImageBits : MemoryLimits.MaximumBits) &&
            l.MaxCatalogItems > 0 && l.MaxCatalogItems <= (m17 ? 1000000 : 100000) && l.MaxProducerWork > 0 && l.MaxProducerWork <= (m17 ? 1000000 : 100000) &&
            l.MaxDecodedWork > 0 && l.MaxDecodedWork <= (m17 ? 67108864 : 4194304) && l.MaxTextCharacters > 0 && l.MaxTextCharacters <= (m17 ? 67108864 : 4194304);

        internal static IReadOnlyList<IrFinding> Verify(HardwareModel model, CancellationToken token, IrVerificationLimits requested, NativeAuditBudget budget = null)
        {
            try { return new Audit(model, token, requested, budget).Run(); }
            catch (NativeBudgetException error) { return new[] { error.Finding(model, "memory audit") }; }
            catch (BudgetException)
            { return new[] { new IrFinding("ResourceLimit", "Memory verification exceeds its effective producer/decoded work budget; no model is admitted.", model.Id, model.Instances.FirstOrDefault()?.Source) }; }
        }

        private sealed class BudgetException : Exception { }
        private sealed class Audit
        {
            private readonly HardwareModel model;
            private readonly MemoryModelMetadata metadata;
            private readonly MemoryLimits limits;
            private readonly CancellationToken token;
            private readonly IrVerificationLimits requested;
            private readonly List<IrFinding> findings = new List<IrFinding>();
            private readonly Dictionary<string, IrSourceFile> sources = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrInstance> instances = new Dictionary<string, IrInstance>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrInstance> instancePaths = new Dictionary<string, IrInstance>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrStorage> storage = new Dictionary<string, IrStorage>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredTypeDefinition> types = new Dictionary<string, StructuredTypeDefinition>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredBinding> constants = new Dictionary<string, StructuredBinding>(StringComparer.Ordinal);
            private readonly Dictionary<string, List<StructuredBinding>> constantDeclarations = new Dictionary<string, List<StructuredBinding>>(StringComparer.Ordinal);
            private readonly Dictionary<string, StructuredElementOrigin> origins = new Dictionary<string, StructuredElementOrigin>(StringComparer.Ordinal);
            private readonly Dictionary<string, MemoryDefinition> memories = new Dictionary<string, MemoryDefinition>(StringComparer.Ordinal);
            private readonly Dictionary<string, MemoryReadPort> reads = new Dictionary<string, MemoryReadPort>(StringComparer.Ordinal);
            private readonly Dictionary<string, MemoryWritePort> writes = new Dictionary<string, MemoryWritePort>(StringComparer.Ordinal);
            private readonly Dictionary<string, MemoryImage> images = new Dictionary<string, MemoryImage>(StringComparer.Ordinal);
            private readonly Dictionary<string, MemoryDepthBinding> depths = new Dictionary<string, MemoryDepthBinding>(StringComparer.Ordinal);
            private readonly Dictionary<string, int> depthValues = new Dictionary<string, int>(StringComparer.Ordinal);
            private readonly Dictionary<string, HashSet<string>> originBindings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            private long producer, additional; private readonly NativeAuditBudget shared;

            internal Audit(HardwareModel model, CancellationToken token, IrVerificationLimits requested, NativeAuditBudget budget)
            { this.model = model; this.token = token; this.requested = requested; metadata = model.MemoryMetadata; limits = metadata.Limits; shared = IrProfile.IsM17(model.Profile) ? budget ?? new NativeAuditBudget(model, token) : null; producer = shared == null ? metadata.ProducerWork : 0; }
            private void Check(long count = 1)
            {
                token.ThrowIfCancellationRequested();
                if (shared != null) { shared.Check(count); return; }
                if (count < 0 || count > limits.MaxProducerWork - producer || count > limits.MaxDecodedWork - metadata.WorkCount - additional) throw new BudgetException();
                producer += count; additional += count;
            }
            private void Error(string code, string message, IrElement row = null, IrSource source = null)
                => findings.Add(new IrFinding(code, message, row?.Id ?? model.Id, source ?? row?.Source ?? model.Instances.FirstOrDefault()?.Source));
            private static bool Text(string value) => !string.IsNullOrEmpty(value) && value.Length <= 4096 && !value.Any(char.IsControl);
            private static bool Under(string child, string parent) => child == parent || child.StartsWith(parent + "/", StringComparison.Ordinal);
            private static int AddressWidth(int depth) { int width = 1; while ((1L << width) < depth) width++; return width; }
            private static int CountWidth(int depth) { int width = 1; while ((1L << width) <= depth) width++; return width; }

            internal IReadOnlyList<IrFinding> Run()
            {
                // The core and M15 audits already proved unique IDs, source
                // closure, all scalar types and the full actual origin graph.
                foreach (var file in model.Sources) { Check(); sources.Add(file.Path, file); }
                foreach (var row in model.Instances) { Check(); instances.Add(row.Id, row); instancePaths.Add(row.Instance, row); }
                foreach (var row in model.Storage) { Check(); storage.Add(row.Id, row); }
                foreach (var row in model.Metadata.Types) { Check(); types.Add(row.Id, row); }
                foreach (var row in model.Metadata.Configuration.Bindings)
                {
                    Check(2); constants.Add(row.Id, row); List<StructuredBinding> same;
                    if (!constantDeclarations.TryGetValue(row.DeclarationKey, out same)) { same = new List<StructuredBinding>(); constantDeclarations.Add(row.DeclarationKey, same); }
                    same.Add(row);
                }
                foreach (var row in model.Metadata.Origins.Elements) { Check(); origins.Add(row.ElementId, row); }
                foreach (var row in metadata.Memories) { Check(); memories.Add(row.Id, row); }
                foreach (var row in metadata.ReadPorts) { Check(); reads.Add(row.Id, row); }
                foreach (var row in metadata.WritePorts) { Check(); writes.Add(row.Id, row); }
                foreach (var row in metadata.Images) { Check(); images.Add(row.Id, row); }
                foreach (var row in metadata.DepthBindings) { Check(); depths.Add(row.Id, row); }
                foreach (var row in metadata.Elements) RowOrigin(row);
                foreach (var row in metadata.DepthBindings) Depth(row);
                foreach (var row in model.Metadata.Configuration.Bindings) ComputedWidth(row);
                if (findings.Count != 0) return findings;
                long slots = 0, memoryBits = 0, imageWords = 0, imageBits = 0;
                foreach (var row in metadata.Memories)
                {
                    Memory(row);
                    StructuredTypeDefinition type;
                    if (row.Depth > 0 && types.TryGetValue(row.WordTypeId ?? "", out type) && type.Type != null && type.Type.Width > 0)
                    { slots += row.Depth; memoryBits += (long)row.Depth * type.Type.Width; }
                }
                foreach (var row in metadata.ReadPorts) Read(row);
                foreach (var row in metadata.WritePorts) Write(row);
                foreach (var row in metadata.Images)
                {
                    Image(row); MemoryDefinition memory; StructuredTypeDefinition type;
                    if (memories.TryGetValue(row.MemoryId ?? "", out memory) && types.TryGetValue(memory.WordTypeId ?? "", out type) && type.Type != null)
                    { imageWords += row.ImageWords.Count; imageBits += (long)row.ImageWords.Count * type.Type.Width; }
                }
                if (slots > limits.MaxWordSlots || memoryBits > limits.MaxMemoryBits || imageWords > limits.MaxImageWords || imageBits > limits.MaxImageBits)
                    Error("ResourceLimit", "Combined memory words/bits and explicit image words/bits exceed the effective caps.");
                long scalarBits = 0;
                foreach (var row in model.Storage) { Check(); scalarBits += row.Type.Width; }
                if (scalarBits + memoryBits > model.Metadata.Configuration.Limits.MaxStoredBits)
                    Error("ResourceLimit", "Scalar cells and one irreducible memory bank already exceed the stored-bit cap; execution additionally charges old/new banks, proposals and scratch.");
                if (findings.Count != 0) return findings;
                var fifoMemories = new HashSet<string>(StringComparer.Ordinal);
                var fifoStreams = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in metadata.FifoContracts)
                {
                    Fifo(row);
                    if (!fifoMemories.Add(row.MemoryId ?? "") || !fifoStreams.Add(row.InputStreamId ?? "") || !fifoStreams.Add(row.OutputStreamId ?? ""))
                        Error("MultipleOwners", "A FIFO memory or stream belongs to at most one declared FIFO contract.", row);
                }
                return findings;
            }

            private void RowOrigin(IrElement row)
            {
                Check(); string id = row is MemoryDefinition ? ((MemoryDefinition)row).OriginId : row is MemoryReadPort ? ((MemoryReadPort)row).OriginId :
                    row is MemoryWritePort ? ((MemoryWritePort)row).OriginId : row is MemoryImage ? ((MemoryImage)row).OriginId :
                    row is MemoryDepthBinding ? ((MemoryDepthBinding)row).OriginId : ((MemoryFifoContract)row).OriginId;
                StructuredElementOrigin origin;
                if (!origins.TryGetValue(row.Id, out origin) || origin.Id != id) { Error("InvalidOrigin", "Memory row must name its exact verified origin.", row); return; }
            }

            private HashSet<string> BindingSet(IrElement row)
            {
                HashSet<string> actual;
                if (originBindings.TryGetValue(row.Id, out actual)) return actual;
                actual = new HashSet<string>(StringComparer.Ordinal);
                foreach (var id in origins[row.Id].BindingIds) { Check(); actual.Add(id); }
                originBindings.Add(row.Id, actual); return actual;
            }

            private void RequireBindings(IrElement row, IEnumerable<string> references)
            {
                var required = new HashSet<string>(StringComparer.Ordinal);
                var pending = new Stack<string>(references.Where(r => r != null));
                while (pending.Count != 0)
                {
                    Check(); var id = pending.Pop(); if (!required.Add(id)) continue;
                    MemoryDepthBinding depth; StructuredBinding binding;
                    if (depths.TryGetValue(id, out depth)) foreach (var dependency in depth.Dependencies) { Check(); pending.Push(dependency); }
                    else if (constants.TryGetValue(id, out binding)) foreach (var dependency in binding.Dependencies) { Check(); pending.Push(dependency); }
                    else { Error("DanglingMetadataReference", "Memory provenance binding is missing.", row); continue; }
                    if (!BindingSet(row).Contains(id)) Error("InvalidOrigin", "Memory row must retain its complete depth/constant dependency closure.", row);
                }
            }

            private void Depth(MemoryDepthBinding row)
            {
                Check();
                if (row.Depth < 1 || !Text(row.ArgumentDeclaration) || !row.ArgumentDeclaration.StartsWith("global::", StringComparison.Ordinal)) Error("InvalidMemoryDeclaration", "Depth binding requires its actual closed declaration and positive value.", row);
                else if (row.Depth > limits.MaxMemoryDepth) Error("ResourceLimit", "Depth binding exceeds the selected memory depth cap.", row);
                if (!BindingSet(instancePaths[row.Instance]).Contains(row.Id))
                    Error("InvalidOrigin", "An instance must retain each actual depth argument in its binding closure.", row);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var id in row.Dependencies)
                {
                    Check(); MemoryDepthBinding depth; StructuredBinding binding;
                    if (id == null || !seen.Add(id)) { Error("InvalidConfiguration", "Depth dependency must be present exactly once.", row); continue; }
                    if (depths.TryGetValue(id, out depth))
                    {
                        if (depth.ArgumentDeclaration != row.ArgumentDeclaration || depth.Depth != row.Depth || !Under(row.Instance, depth.Instance))
                            Error("InvalidConfiguration", "Forwarded depth dependency must retain the same actual D argument/value in its ancestry.", row);
                    }
                    else if (!constants.TryGetValue(id, out binding)) Error("DanglingMetadataReference", "Depth dependency is absent.", row);
                    else if (!instances.ContainsKey(binding.OwnerId) || !Under(row.Instance, instances[binding.OwnerId].Instance)) Error("InvalidConfiguration", "Depth dependency belongs to a foreign instance.", row);
                }
                if (row.ArgumentDeclaration != null)
                {
                    Check(); int value;
                    if (depthValues.TryGetValue(row.ArgumentDeclaration, out value))
                    { if (value != row.Depth) Error("InvalidConfiguration", "The same actual depth marker cannot have conflicting values.", row); }
                    else depthValues.Add(row.ArgumentDeclaration, row.Depth);
                }
                RequireBindings(row, row.Dependencies);
            }

            private void ComputedWidth(StructuredBinding row)
            {
                if (row.Kind != StructuredBindingKind.Width) return;
                foreach (var id in row.Dependencies)
                {
                    Check(); MemoryDepthBinding depth; if (!depths.TryGetValue(id, out depth)) continue;
                    int width;
                    if (row.ArgumentDeclaration == "global::CSharpHDL.DepthAddress<" + depth.ArgumentDeclaration + ">") width = AddressWidth(depth.Depth);
                    else if (row.ArgumentDeclaration == "global::CSharpHDL.DepthCount<" + depth.ArgumentDeclaration + ">") width = CountWidth(depth.Depth);
                    else continue;
                    if (row.Value != width.ToString(CultureInfo.InvariantCulture)) Error("InvalidConfiguration", "Computed address/count width must match its actual depth argument.", depth);
                }
            }

            private bool BitsType(StructuredTypeDefinition type)
            {
                Check(); return type != null && type.Kind == StructuredTypeKind.Scalar && type.Type != null && type.Type.Domain == IrDomain.Bits4 && !type.Type.Signed &&
                    type.ClosedTypeArguments.Count == 1 && type.DeclarationKey == "global::CSharpHDL.Bits<" + type.ClosedTypeArguments[0] + ">";
            }
            private void Memory(MemoryDefinition row)
            {
                Check(); StructuredTypeDefinition type; MemoryDepthBinding depth; MemoryReadPort read; MemoryWritePort write; MemoryImage image;
                if (row.Source.Declaration != row.Key) Error("InvalidMemoryDeclaration", "Memory source must bind its actual containing field declaration.", row);
                if (!Enum.IsDefined(typeof(MemoryKind), row.Kind) || row.Depth < 1) Error("InvalidMemoryDeclaration", "Memory kind and positive depth are required.", row);
                if (row.Depth > limits.MaxMemoryDepth) Error("ResourceLimit", "Memory depth exceeds its effective cap.", row);
                if (!types.TryGetValue(row.WordTypeId ?? "", out type) || !BitsType(type)) Error("InvalidMemoryDeclaration", "Memory word requires an exact unsigned scalar Bits<W> catalog type.", row);
                else if (type.Type.Width > Math.Min(limits.MaxWordWidth, requested.MaxWidth)) Error("ResourceLimit", "Memory word width exceeds its effective cap.", row);
                if (!depths.TryGetValue(row.DepthBindingId ?? "", out depth)) Error("DanglingMetadataReference", "Memory depth binding is absent.", row);
                else if (depth.Instance != row.Instance || depth.Depth != row.Depth) Error("InvalidMemoryDeclaration", "Memory depth differs from its actual same-instance binding.", row);
                if (!reads.TryGetValue(row.ReadPortId ?? "", out read) || read.MemoryId != row.Id || read.Instance != row.Instance) Error("InvalidMemoryDeclaration", "Memory requires exactly its own read port.", row);
                if (!images.TryGetValue(row.ImageId ?? "", out image) || image.MemoryId != row.Id || image.Instance != row.Instance) Error("InvalidMemoryImage", "Memory requires exactly its own initialization policy/image.", row);
                if (row.Kind == MemoryKind.Ram)
                { if (!writes.TryGetValue(row.WritePortId ?? "", out write) || write.MemoryId != row.Id || write.Instance != row.Instance) Error("InvalidMemoryDeclaration", "RAM requires exactly its own write port.", row); }
                else if (row.WritePortId != null) Error("UnsupportedMemoryPattern", "ROM cannot carry a write port.", row);
                RequireBindings(row, new[] { row.DepthBindingId });
            }

            private IrStorage Endpoint(string id, IrElement row, bool clock = false, bool logic = false)
            {
                Check(); IrStorage item;
                if (id == null || !storage.TryGetValue(id, out item) || item.Instance != row.Instance ||
                    (clock ? item.Kind != IrStorageKind.Input : item.Kind == IrStorageKind.Register))
                { Error("InvalidMemoryDeclaration", "Memory endpoint must resolve an admitted same-instance scalar field/direction.", row); return null; }
                if (logic && (!item.Type.Equals(IrType.Logic) || types[item.TypeId].Kind != StructuredTypeKind.Scalar || types[item.TypeId].DeclarationKey != "global::CSharpHDL.Logic4"))
                { Error("InvalidMemoryDeclaration", "Memory control/clock requires genuine scalar Logic4.", row); return null; }
                return item;
            }
            private void Address(string id, MemoryDefinition memory, IrElement row)
            {
                var item = Endpoint(id, row); if (item == null) return;
                MemoryDepthBinding depth; if (!depths.TryGetValue(memory.DepthBindingId ?? "", out depth)) return;
                var type = types[item.TypeId]; var argument = "global::CSharpHDL.DepthAddress<" + depth.ArgumentDeclaration + ">";
                if (!BitsType(type) || type.ClosedTypeArguments[0] != argument || item.Type.Width != AddressWidth(memory.Depth))
                    Error("InvalidMemoryDeclaration", "Memory address must preserve its exact DepthAddress<D> type and checked width.", row);
            }
            private void Read(MemoryReadPort row)
            {
                Check(); MemoryDefinition memory;
                if (!memories.TryGetValue(row.MemoryId ?? "", out memory) || memory.ReadPortId != row.Id || memory.Instance != row.Instance)
                { Error("DanglingMetadataReference", "Read port is not the unique declared port of its memory.", row); return; }
                if (row.Source.Declaration != memory.Key) Error("InvalidMemoryDeclaration", "Read-port source must bind its actual memory field declaration.", row);
                Endpoint(row.ClockId, row, true, true); Endpoint(row.ResetId, row, logic: true); Endpoint(row.EnableId, row, logic: true); Address(row.AddressId, memory, row);
                if (row.LatencyCycles != 1 || (memory.Kind == MemoryKind.Ram ? !row.CollisionMode.HasValue || !Enum.IsDefined(typeof(MemoryCollisionPolicy), row.CollisionMode.Value) : row.CollisionMode.HasValue))
                    Error("UnsupportedMemoryPattern", "Read latency is exactly one; RAM declares one collision mode and ROM none.", row);
                IrStorage result;
                if (!storage.TryGetValue(row.ResultRegisterId ?? "", out result) || result.Instance != row.Instance || result.Kind != IrStorageKind.Register || result.TypeId != memory.WordTypeId || result.Initial != null)
                    Error("InvalidMemoryDeclaration", "ReadQ must be a dedicated exact-word register without scalar initialization.", row);
                RequireBindings(row, new[] { memory.DepthBindingId });
            }
            private void Write(MemoryWritePort row)
            {
                Check(); MemoryDefinition memory; MemoryReadPort read;
                if (!memories.TryGetValue(row.MemoryId ?? "", out memory) || memory.Kind != MemoryKind.Ram || memory.WritePortId != row.Id || memory.Instance != row.Instance)
                { Error("UnsupportedMemoryPattern", "Write port must be the unique declared RAM writer.", row); return; }
                if (row.Source.Declaration != memory.Key) Error("InvalidMemoryDeclaration", "Write-port source must bind its actual memory field declaration.", row);
                Endpoint(row.ClockId, row, true, true); Endpoint(row.ResetId, row, logic: true); Endpoint(row.EnableId, row, logic: true); Address(row.AddressId, memory, row);
                if (reads.TryGetValue(memory.ReadPortId ?? "", out read) && (read.ClockId != row.ClockId || read.ResetId != row.ResetId))
                    Error("UnsupportedMemoryPattern", "Read/write ports share their exact declared clock/reset fields.", row);
                var data = Endpoint(row.DataId, row);
                if (data != null && data.TypeId != memory.WordTypeId) Error("InvalidMemoryDeclaration", "Write data preserves the exact nominal memory word type.", row);
                RequireBindings(row, new[] { memory.DepthBindingId });
            }

            private void Source(IrSource source, IrElement row)
            {
                Check(); IrSourceFile file;
                if (source == null || !Text(source.Declaration) || source.Length <= 0) { Error("InvalidSource", "Each image word retains its actual nonempty argument use span.", row, source); return; }
                if (!sources.TryGetValue(source.Path, out file) || file.Hash != source.Hash) Error("StaleSource", "Image word use is absent or stale in the source catalog.", row, source);
                else if (source.Start < 0 || (long)source.Start + source.Length > file.Utf16Length) Error("InvalidSpan", "Image word use lies outside its exact UTF-16 source.", row, source);
            }
            private void Image(MemoryImage row)
            {
                Check(); MemoryDefinition memory; StructuredTypeDefinition type;
                if (!memories.TryGetValue(row.MemoryId ?? "", out memory) || memory.ImageId != row.Id || memory.Instance != row.Instance)
                { Error("InvalidMemoryImage", "Image must be the unique declared image/policy of its memory.", row); return; }
                if (row.Source.Declaration != memory.Key) Error("InvalidMemoryImage", "Image source must bind its actual containing memory field declaration.", row);
                if (!Enum.IsDefined(typeof(MemoryImagePolicy), row.Policy)) { Error("InvalidMemoryImage", "Unknown memory image policy.", row); return; }
                if (row.Policy == MemoryImagePolicy.ProfileDefaultX)
                {
                    if (memory.Kind != MemoryKind.Ram || row.ImageWords.Count != 0 || row.WordUseSources.Count != 0 || row.ConstantBindingIds.Count != 0)
                        Error("InvalidMemoryImage", "Only RAM may omit its image, with explicit default-X policy and no invented words/provenance.", row);
                    RequireBindings(row, new[] { memory.DepthBindingId }); return;
                }
                if (row.Pages.Count != 0)
                {
                    if (!IrProfile.IsM17(model.Profile) || !limits.UsesLargeNativeAggregate ||
                        row.ImageWords.Count != memory.Depth || !types.TryGetValue(memory.WordTypeId ?? "", out type) || type.Type == null)
                    { Error("InvalidMemoryImage", "Paged images require the exact M17 memory width, depth and aggregate format.", row); return; }
                    foreach (var page in row.Pages)
                    {
                        Check(); Source(page.Source, row);
                        if (page.Width != type.Type.Width || page.Source == null || page.Source.Declaration != memory.Key)
                            Error("InvalidMemoryImage", "Each page binds its exact memory word width and original literal use.", row, page.Source);
                    }
                    RequireBindings(row, new[] { memory.DepthBindingId });
                    return;
                }
                if (row.ImageWords.Count != memory.Depth || row.WordUseSources.Count != memory.Depth)
                { Error("InvalidMemoryImage", "Explicit image has exactly one exact word and actual use source per address.", row); return; }
                if (!types.TryGetValue(memory.WordTypeId ?? "", out type) || type.Type == null) return;
                var roots = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < row.ImageWords.Count; index++)
                {
                    Check(); var text = row.ImageWords[index]; var use = row.WordUseSources[index]; Source(use, row);
                    if (text == null || text.Length != type.Type.Width || text.Any(c => c != '0' && c != '1' && c != 'X' && c != 'Z')) Error("InvalidMemoryImage", "Image word must have exact width and uppercase 01XZ states.", row, use);
                    if (use == null) continue;
                    List<StructuredBinding> candidates;
                    if (!constantDeclarations.TryGetValue(use.Declaration ?? "", out candidates)) candidates = new List<StructuredBinding>();
                    Check(candidates.Count);
                    if (candidates.Count == 0)
                    { if (use.Declaration != memory.Key) Error("InvalidMemoryImage", "A literal word use retains its memory field declaration; a constant use names the actual constant.", row, use); }
                    else
                    {
                        // Source constants can be retained at several instances;
                        // only the applicable ancestor binding is a real use.
                        var actual = candidates.Where(b => instances.ContainsKey(b.OwnerId) && Under(row.Instance, instances[b.OwnerId].Instance)).ToArray();
                        if (actual.Length != 1 || actual[0].Kind != StructuredBindingKind.String || actual[0].Value != text) Error("InvalidMemoryImage", "Image word disagrees with its actual referenced constant value.", row, use);
                        else roots.Add(actual[0].Id);
                    }
                }
                var closure = new HashSet<string>(StringComparer.Ordinal); var pending = new Stack<string>(roots);
                while (pending.Count != 0)
                {
                    Check(); var id = pending.Pop(); if (!closure.Add(id)) continue; StructuredBinding binding;
                    if (!constants.TryGetValue(id ?? "", out binding)) { Error("InvalidMemoryImage", "Image constants require actual scalar constant bindings.", row); continue; }
                    foreach (var dependency in binding.Dependencies) { Check(); pending.Push(dependency); }
                }
                if (row.ConstantBindingIds.Distinct(StringComparer.Ordinal).Count() != row.ConstantBindingIds.Count || !closure.SetEquals(row.ConstantBindingIds))
                    Error("InvalidMemoryImage", "Image constant IDs must be exactly the actual transitive dependency closure.", row);
                RequireBindings(row, new[] { memory.DepthBindingId }.Concat(row.ConstantBindingIds));
            }

            private string StreamType(StructuredStreamMetadata stream)
            {
                Check(); IrStorage cell; if (storage.TryGetValue(stream.DataId ?? "", out cell)) return cell.TypeId;
                foreach (var aggregate in model.Metadata.Aggregates)
                {
                    Check(); if (aggregate.Id == stream.DataId) return aggregate.Kind == StructuredAggregateKind.Scalar && aggregate.Leaves.Count == 1 ? aggregate.TypeId : null;
                    foreach (var leaf in aggregate.Leaves)
                    { Check(); if (StructuredIdentity.AggregateValue(aggregate.Id, leaf.Index, leaf.MemberPath) == stream.DataId) return leaf.TypeId; }
                }
                return null;
            }
            private void Fifo(MemoryFifoContract row)
            {
                Check(); IrInstance owner; MemoryDefinition memory; MemoryReadPort read;
                if (!instances.TryGetValue(row.InstanceId ?? "", out owner) || owner.Instance != row.Instance || !memories.TryGetValue(row.MemoryId ?? "", out memory) || memory.Instance != row.Instance ||
                    memory.Kind != MemoryKind.Ram || !reads.TryGetValue(memory.ReadPortId ?? "", out read) || read.CollisionMode != MemoryCollisionPolicy.WriteFirst)
                { Error("InvalidMemoryDeclaration", "FIFO declaration binds its own actual WriteFirst RAM/instance.", row); return; }
                if (memory.Depth > limits.MaxFifoDepth) Error("ResourceLimit", "FIFO depth exceeds its selected bound.", row);
                if (row.Capacity != memory.Depth || row.LatencyCycles != 1 || row.InitiationInterval != 1 || row.DomainGuard != MemoryFifoContract.BinaryPriorityGuard)
                    Error("InvalidConfiguration", "FIFO contract declares exactly capacity D, latency1, II1 and the explicit binary/priority domain guard.", row);
                Endpoint(row.ResetId, row, logic: true); Endpoint(row.FlushId, row, logic: true); Endpoint(row.AbortId, row, logic: true);
                var input = model.Metadata.Configuration.Streams.FirstOrDefault(s => s.Id == row.InputStreamId);
                var output = model.Metadata.Configuration.Streams.FirstOrDefault(s => s.Id == row.OutputStreamId);
                if (input == null || output == null || input.InstanceId != row.InstanceId || output.InstanceId != row.InstanceId || input.Direction != StructuredStreamDirection.Sink || output.Direction != StructuredStreamDirection.Source)
                { Error("InvalidConfiguration", "FIFO binds exact same-instance Sink/Source stream groups.", row); return; }
                foreach (var stream in new[] { input, output })
                {
                    Check(); if (stream.ClockId != read.ClockId || stream.ResetId != row.ResetId || read.ResetId != row.ResetId || stream.EnableId != null ||
                        stream.Cycles != 1 || stream.InitiationInterval != 1 || stream.Capacity != row.Capacity || StreamType(stream) != memory.WordTypeId)
                        Error("InvalidConfiguration", "FIFO stream word/clock/reset/capacity/latency/II must match its memory contract, without an external Enable.", row);
                }
                foreach (var latency in model.Metadata.Configuration.Latencies.Where(l => l.InstanceId == row.InstanceId))
                {
                    Check(); if (latency.Cycles != 1 || latency.InitiationInterval != 1 || latency.Capacity != row.Capacity || latency.ClockId != read.ClockId || latency.ResetId != row.ResetId || latency.EnableId != null)
                        Error("InvalidConfiguration", "Explicit FIFO latency metadata must agree with the declared transaction contract.", row);
                }
                RequireBindings(row, new[] { memory.DepthBindingId });
            }
        }
    }
}
