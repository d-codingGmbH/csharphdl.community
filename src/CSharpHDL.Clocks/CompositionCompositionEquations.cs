using CSharpHDL.Model;

namespace CSharpHDL.Clocks;

public static partial class CompositionInspector
{
    private sealed partial class Inspection
    {
        private int Reset(CdcDomain domain, string scope) => g.Binary(IrOp.Or, g.Read(domain.ResetRequestId, scope), g.Q(domain.ReleaseRegisters[^1]));
        private bool Register(string id, CdcDomain domain, IrType type)
        {
            bool valid = Cell(id, domain.Instance, IrStorageKind.Register, type);
            if (registerDomains.GetValueOrDefault(C(id)) != domain.Id)
            { Fail("RegisterDomainMismatch", "Actual register writer must belong to its selected realized local domain.", Raw(id), destination: id, targetDomain: domain.Id); return false; }
            return valid;
        }
        private void CheckDomains()
        {
            var expected = new[] { (review.ProducerDomainId, "producer", "producerClock", "producerRequest", "producerReset", "clockA"),
                (review.Fifo.SourceDomainId, "fifo", "fifoWriteClock", "fifoRequest", "fifoWriteReset", "clockA"),
                (review.Fifo.DestinationDomainId, "fifo", "fifoReadClock", "fifoRequest", "fifoReadReset", "clockB"),
                (review.ConsumerDomainId, "consumer", "consumerClock", "consumerRequest", "consumerReset", "clockB") };
            if (C(Role("clockA")) == C(Role("clockB"))) Fail("ClockRoots", "The actual two canonical clock roots must be distinct.");
            foreach (var (id, instance, clock, request, reset, rootClock) in expected)
            {
                var domain = domains[id];
                if (domain.Instance != Instance(instance) || domain.ClockId != C(Role(rootClock)) || domain.ClockId != C(Role(clock)) || domain.ResetRequestId != C(Role("request")) ||
                    domain.ResetRequestId != C(Role(request)) || domain.EffectiveResetId != C(Role(reset)) || domain.ReleaseRegisters.Count != review.Fifo.Stages)
                { Fail("DomainBindingMismatch", "Each realized local domain must bind its selected actual clock/request/effective-reset/stages.", model.ClockMetadata.Domains.Single(d => d.Id == id)); continue; }
                for (int index = 0; index < domain.ReleaseRegisters.Count; index++)
                {
                    string stage = domain.ReleaseRegisters[index];
                    Register(stage, domain, IrType.Logic);
                    Equation("reset.release." + id + "." + index, stage, g.Mux(g.Read(domain.ResetRequestId, domain.Instance), g.Literal(IrType.Logic, 1), index == 0 ? g.Zero(IrType.Logic) : g.Q(domain.ReleaseRegisters[index - 1])), domain.Instance);
                }
                Equation("reset.effective." + id, domain.EffectiveResetId, Reset(domain, domain.Instance), domain.Instance, false);
            }
            foreach (var p in model.Processes.Where(p => p.Kind == IrProcessKind.Clocked))
                if (!processDomains.TryGetValue(p.Id, out string? id) || domains[id].Instance != p.Instance || C(p.Clock!) != domains[id].ClockId)
                    Fail("ProcessDomainMismatch", "Every actual clocked process must use its own selected local domain and canonical clock.", p);
            foreach (var (instance, comb, clocked) in new[] { ("root", 0, 0), ("producer", 2, 2), ("consumer", 2, 2), ("fifo", 1, 2), ("joins", 1, 0) })
                if (model.Processes.Count(p => p.Instance == Instance(instance) && p.Kind == IrProcessKind.Combinational) != comb || model.Processes.Count(p => p.Instance == Instance(instance) && p.Kind == IrProcessKind.Clocked) != clocked)
                    Fail("ProcessRoster", "Actual per-instance process roster must equal the complete composition shape.", model.Instances.Single(i => i.Instance == Instance(instance)));
            if (review.InputDomains.Select(a => a.StorageId).Distinct(StringComparer.Ordinal).Count() != 2 ||
                !review.InputDomains.Select(a => C(a.StorageId)).ToHashSet(StringComparer.Ordinal).SetEquals([C(Role("writeEnable")), C(Role("readEnable"))]))
                Fail("InputDomainAssumption", "Exactly both actual external enable ports require explicit reviewed clock-domain assumptions.");
            foreach (var a in review.InputDomains)
                if (!domains.TryGetValue(a.DomainId, out var domain) || !g.AllStorage.ContainsKey(a.StorageId) || Raw(a.StorageId).Kind != IrStorageKind.Input ||
                    domain.ClockId != C(Role(C(a.StorageId) == C(Role("writeEnable")) ? "clockA" : "clockB"))) Fail("InputDomainAssumption", "Enable assumption must bind its actual canonical clock, not an unrelated domain row.");
        }
        private void CheckCountersAndJoins()
        {
            var word = new IrType(review.Fifo.Width);
            foreach (var (leaf, domainId, increment, knownOnly) in new[] {
                ("producer", review.ProducerDomainId, review.Variant == CompositionCounterVariant.ProducerIncrement2 ? 2 : 1, false),
                ("consumer", review.ConsumerDomainId, (review.Fifo.Width == 5 ? 1 : 2) + (review.Variant == CompositionCounterVariant.ConsumerIncrementPlus1 ? 1 : 0), true) })
            {
                var domain = domains[domainId]; string scope = Instance(leaf), state = Role(leaf + "State"); Register(state, domain, word);
                int reset = Reset(domain, scope), enable = g.Read(Role(leaf + "Enable"), scope);
                int Known(int node) => g.Unary(IrOp.Is1, g.Binary(IrOp.ExactEqual, node, g.Literal(IrType.Logic, 1)));
                int next = g.Mux(knownOnly ? Known(reset) : reset, g.Zero(word),
                    g.Mux(knownOnly ? Known(enable) : enable, g.Binary(IrOp.Add, g.Q(state), g.Literal(word, (ulong)increment)), g.Q(state)));
                Equation(leaf + ".counter", state, next, scope);
                Equation(leaf + ".count", Role(leaf + "Count"), g.Q(state), scope, false);
                Equation(leaf + ".resetOutput", Role(leaf + "ResetOutput"), reset, scope, false);
            }
            string joins = Instance("joins");
            Equation("join.producerEnable", Role("joinProducerEnable"), g.Binary(IrOp.And, g.Read(Role("joinWriteEnable"), joins), g.Read(Role("joinWriteReady"), joins)), joins, false);
            Equation("join.consumerEnable", Role("joinConsumerEnable"), g.Binary(IrOp.And, g.Unary(IrOp.Not, g.Read(Role("joinConsumerReset"), joins)), g.Read(Role("joinReadAccepted"), joins)), joins, false);
            Equation("join.fullWidthPayload", Role("joinFifoWriteData"), g.Make(IrOp.Slice, word, [g.Read(Role("joinProducerCount"), joins)], high: word.Width - 1, low: 0), joins, false);
        }
        private bool CheckFifo()
        {
            string scope = Instance("fifo"); var write = domains[review.Fifo.SourceDomainId]; var read = domains[review.Fifo.DestinationDomainId];
            var pointer = new IrType(review.Fifo.Depth == 4 ? 3 : 4); var wordType = new IrType(review.Fifo.Width);
            var slots = review.Fifo.Roles["slots"]; var readToWrite = review.Fifo.Roles["readToWrite"]; var writeToRead = review.Fifo.Roles["writeToRead"];
            bool valid = true;
            foreach (string key in new[] { "writeBinary", "writeGray" }) valid &= Register(S(key), write, pointer);
            foreach (string key in new[] { "readBinary", "readGray" }) valid &= Register(S(key), read, pointer);
            foreach (string key in new[] { "fullState", "writeAck" }) valid &= Register(S(key), write, IrType.Logic);
            foreach (string key in new[] { "emptyState", "readAck" }) valid &= Register(S(key), read, IrType.Logic);
            valid &= Register(S("readWord"), read, wordType);
            foreach (string slot in slots) valid &= Register(slot, write, wordType);
            foreach (string id in readToWrite) valid &= Register(id, write, pointer);
            foreach (string id in writeToRead) valid &= Register(id, read, pointer);
            foreach (string key in new[] { "writeEnable", "readEnable", "writeData" }) valid &= Cell(S(key), scope, IrStorageKind.Input, key == "writeData" ? wordType : IrType.Logic);
            foreach (string key in new[] { "writeReady", "readReady", "full", "empty", "writeAccepted", "readAccepted", "readData" }) valid &= Cell(S(key), scope, IrStorageKind.Output, key == "readData" ? wordType : IrType.Logic);
            foreach (string key in new[] { "slots", "readToWrite", "writeToRead" })
            {
                string iid = model.Instances.Single(i => i.Instance == scope).Id; var role = review.Fifo.Roles[key];
                bool array = model.Metadata.Aggregates.Any(a => a.InstanceId == iid && a.Kind == StructuredAggregateKind.Array && a.Leaves.Count == role.Count &&
                    a.Leaves.OrderBy(l => l.Index).Select(l => l.Index).SequenceEqual(Enumerable.Range(0, role.Count).Select(i => (int?)i)) && a.Leaves.OrderBy(l => l.Index).Select(l => l.StorageId).SequenceEqual(role));
                if (!array) { valid = false; Fail("FifoArrayRoles", "FIFO arrays must retain their complete actual ordered scalar leaves."); }
            }
            bool Eq(string role, string id, int expected, bool next = true) => Equation("fifo." + role, id, expected, scope, next);
            int wreset = Reset(write, scope), rreset = Reset(read, scope);
            int wready = g.Binary(IrOp.And, g.Unary(IrOp.Not, wreset), g.Unary(IrOp.Not, g.Q(S("fullState"))));
            int rready = g.Binary(IrOp.And, g.Unary(IrOp.Not, rreset), g.Unary(IrOp.Not, g.Q(S("emptyState"))));
            valid &= Eq("writeReady", S("writeReady"), wready, false) & Eq("readReady", S("readReady"), rready, false);
            int waccepted = g.Binary(IrOp.And, g.Read(S("writeEnable"), scope), wready), raccepted = g.Binary(IrOp.And, g.Read(S("readEnable"), scope), rready);
            int Increment(string id, int enable) => g.Mux(enable, g.Binary(IrOp.Add, g.Q(id), g.Literal(pointer, 1)), g.Q(id));
            int wb = Increment(S("writeBinary"), waccepted), rb = Increment(S("readBinary"), raccepted);
            int Gray(int binary) => g.Binary(IrOp.Xor, binary, g.Make(IrOp.LogicalShiftRight, pointer, [binary, g.Literal(new IrType(32), 1)]));
            int wg = Gray(wb), rg = Gray(rb);
            valid &= Eq("writeBinary", S("writeBinary"), g.Mux(wreset, g.Zero(pointer), wb)) & Eq("readBinary", S("readBinary"), g.Mux(rreset, g.Zero(pointer), rb));
            valid &= Eq("writeGray", S("writeGray"), g.Mux(wreset, g.Zero(pointer), wg)) & Eq("readGray", S("readGray"), g.Mux(rreset, g.Zero(pointer), rg));
            int full = g.Binary(IrOp.Equal, wg, g.Binary(IrOp.Xor, g.Q(readToWrite[^1]), g.Literal(pointer, (ulong)(review.Fifo.Depth | review.Fifo.Depth / 2))));
            int empty = g.Binary(IrOp.Equal, rg, g.Q(writeToRead[^1]));
            valid &= Eq("fullState", S("fullState"), g.Mux(wreset, g.Zero(IrType.Logic), full)) & Eq("emptyState", S("emptyState"), g.Mux(rreset, g.Literal(IrType.Logic, 1), empty));
            valid &= Eq("writeAck", S("writeAck"), g.Mux(wreset, g.Zero(IrType.Logic), waccepted)) & Eq("readAck", S("readAck"), g.Mux(rreset, g.Zero(IrType.Logic), raccepted));
            bool Chain(string source, IReadOnlyList<string> chain, CdcDomain destination)
            {
                bool ok = true;
                for (int index = 0; index < chain.Count; index++) ok &= Eq("sync." + source + "." + index, chain[index], g.Mux(Reset(destination, scope), g.Zero(pointer), g.Q(index == 0 ? source : chain[index - 1])));
                return ok;
            }
            valid &= Chain(S("readGray"), readToWrite, write) & Chain(S("writeGray"), writeToRead, read);
            int wa = g.Binary(IrOp.And, g.Q(S("writeBinary")), g.Literal(pointer, (ulong)review.Fifo.Depth - 1));
            int ra = g.Binary(IrOp.And, g.Q(S("readBinary")), g.Literal(pointer, (ulong)review.Fifo.Depth - 1)); int payload = g.Zero(wordType);
            for (int index = 0; index < slots.Count; index++)
            {
                int at = g.Binary(IrOp.Equal, wa, g.Literal(pointer, (ulong)index));
                valid &= Eq("slot." + index, slots[index], g.Mux(g.Binary(IrOp.And, waccepted, at), g.Read(S("writeData"), scope), g.Q(slots[index])));
                payload = g.Mux(g.Binary(IrOp.Equal, ra, g.Literal(pointer, (ulong)index)), g.Q(slots[index]), payload);
            }
            valid &= Eq("readWord", S("readWord"), g.Mux(raccepted, payload, g.Q(S("readWord"))));
            foreach (var (port, state) in new[] { ("full", "fullState"), ("empty", "emptyState"), ("writeAccepted", "writeAck"), ("readAccepted", "readAck"), ("readData", "readWord") }) valid &= Eq(port, S(port), g.Q(S(state)), false);
            return valid;
        }
        private void ApproveFifo()
        {
            approved[(C(S("readGray")), C(review.Fifo.Roles["readToWrite"][0]))] = "ApprovedGrayFirstStage";
            approved[(C(S("writeGray")), C(review.Fifo.Roles["writeToRead"][0]))] = "ApprovedGrayFirstStage";
            foreach (string slot in review.Fifo.Roles["slots"]) approved[(C(slot), C(S("readWord")))] = "ApprovedFifoPayload";
        }
        private void InventoryCrossings()
        {
            var inputDomains = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var a in review.InputDomains) if (g.Canonical.ContainsKey(a.StorageId) && domains.ContainsKey(a.DomainId)) inputDomains.TryAdd(C(a.StorageId), a.DomainId);
            var special = new[] { C(Role("clockA")), C(Role("clockB")), C(Role("request")) }.ToHashSet(StringComparer.Ordinal);
            foreach (var write in g.Next.Values)
            {
                string destination = registerDomains[write.Target];
                foreach (string source in g.Leaves(write.Value.Node))
                {
                    if (special.Contains(source)) continue;
                    string? origin = registerDomains.GetValueOrDefault(source) ?? inputDomains.GetValueOrDefault(source);
                    if (origin is null) { Fail("UnregisteredSource", "An actual register dependency lacks a reviewed synchronous input/registered origin.", write.Statement, source, write.Target, reader: write.Process.Id); continue; }
                    if (domains[origin].ClockId == domains[destination].ClockId) continue;
                    string classification = approved.GetValueOrDefault((source, write.Target)) ?? (g.Storage[source].Type.Width == 1 ? "RawSingleBitCrossing" : "RawMultiBitCrossing");
                    if (!approved.ContainsKey((source, write.Target))) Fail(classification, "An actual cross-clock dependency lies outside the entire exact FIFO graph.", write.Statement, source, write.Target, origin, destination, write.Process.Id);
                    crossings.Add(new(source, write.Target, origin, destination, g.Storage[source].Source, write.Statement.Source, write.Process.Id, write.Statement.Id, classification,
                        approved.ContainsKey((source, write.Target)) ? review.Fifo.Id : null, approved.ContainsKey((source, write.Target)) ? review.Fifo.Rationale : null));
                }
            }
        }
        private static IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> body)
        { foreach (var s in body) { yield return s; foreach (var c in Statements(s.WhenTrue)) yield return c; foreach (var c in Statements(s.WhenFalse)) yield return c; } }
        private void Coverage()
        {
            foreach (var w in g.Next.Values.Where(w => !matchedNext.Contains(w.Target))) Fail("UnrecognizedRegisterEquation", "Every actual register equation must belong to the complete composition shape.", w.Statement, destination: w.Target, reader: w.Process.Id);
            foreach (var w in g.Drives.Values.Where(w => !matchedDrives.Contains(w.Target))) Fail("UnrecognizedDriveEquation", "Every actual combinational driver must belong to the complete composition shape.", w.Statement, destination: w.Target, reader: w.Process.Id);
            foreach (var p in model.Processes)
            {
                if (!usedProcesses.Contains(p.Id)) Fail("UnrecognizedProcess", "No unaccounted or empty process is admitted.", p);
                foreach (var s in Statements(p.Body).Where(s => !usedStatements.Contains(s.Id))) Fail("UnrecognizedStatement", "Unused, overwritten or extra executable statements are outside the closed composition.", s);
                foreach (var l in p.Locals.Where(l => !usedLocals.Contains(l.Id))) Fail("UnrecognizedLocal", "Every actual local declaration must participate in a matched equation.", l);
            }
            foreach (var e in model.Expressions.Where(e => !usedExpressions.Contains(e.Id))) Fail("UnrecognizedExpression", "Every actual expression must participate in a matched equation.", e);
            foreach (var e in model.Expressions.Where(e => e.Type.Width > 8 || e.Type.Signed || e.Type.Domain is IrDomain.StdLogic9 or IrDomain.Binary2))
            {
                bool count = e.Op == IrOp.Literal && !e.Type.Signed && e.Type.Domain == IrDomain.Bits4 && e.Type.Width == 32 && e.Bits == new string('0', 31) + "1";
                var uses = model.Expressions.SelectMany(x => x.Arguments.Select((a, i) => (Expression: x, Argument: a, Index: i))).Where(u => u.Argument == e.Id).ToArray();
                count &= uses.Length > 0 && uses.All(u => u.Index == 1 && u.Expression.Op == IrOp.LogicalShiftRight && u.Expression.Arguments.Count == 2) && !model.Processes.SelectMany(p => Statements(p.Body)).Any(s => s.Value == e.Id);
                if (!count) Fail("UnsupportedType", "Data remains unsigned ordinary four-state widths1..8; only exact FIFO UInt32 shift-count1 is auxiliary control.", e);
            }
        }
    }
}
