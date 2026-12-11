using System.Globalization;
using System.Diagnostics;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

// Pure, value-independent lowering helpers shared by admission and strict v3 map validation.
internal static class VhdlMemory
{
    internal static string Kind(IrElement row) => row switch
    {
        MemoryDefinition => "Memory", MemoryReadPort => "MemoryReadPort", MemoryWritePort => "MemoryWritePort",
        MemoryImage => "MemoryImage", MemoryDepthBinding => "MemoryDepthBinding", MemoryFifoContract => "FifoContract",
        _ => row.GetType().Name[2..]
    };
    internal static string? TypeId(HardwareModel model, IrElement row)
    {
        string? memory = row switch { MemoryDefinition m => m.Id, MemoryReadPort p => p.MemoryId, MemoryWritePort p => p.MemoryId, MemoryImage i => i.MemoryId, _ => null };
        return memory is null ? row switch { IrStorage s => s.TypeId, IrExpression e => e.TypeId, IrLocal l => l.TypeId, _ => null }
            : model.MemoryMetadata.Memories.Single(m => m.Id == memory).WordTypeId;
    }
    internal static IrType? PhysicalType(HardwareModel model, IrElement row)
    {
        var id = TypeId(model, row);
        return id is null ? null : model.Metadata.Types.Single(t => t.Id == id).Type;
    }
    internal static long Work(HardwareModel model)
    {
        if (model.MemoryMetadata is not { } metadata) return 0;
        try
        {
            long result = checked(256L * metadata.DepthBindings.Count + 1024L * metadata.FifoContracts.Count);
            foreach (var memory in metadata.Memories)
            {
                int width = model.Metadata.Types.Single(t => t.Id == memory.WordTypeId).Type.Width;
                var image = metadata.Images.Single(i => i.Id == memory.ImageId);
                result = checked(result + 4096L + (long)memory.Depth * width + (long)image.ImageWords.Count * width +
                    256L * (image.Pages.Count == 0 ? image.ImageWords.Count : image.Pages.Count));
            }
            return result;
        }
        catch (OverflowException) { throw new VhdlContractException("MemoryWork", "Memory lowering work exceeds its finite range.", VhdlStatus.ResourceLimit); }
    }
    private static string N(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Cell(VerifiedVhdlModel input, string id) => input.Plan.Storage[id].ValueName;
    internal static void Declarations(VerifiedVhdlModel input, Action<string, IrElement, string> append)
    {
        if (input.Plan.Memories.Count == 0) return;
        var origin = input.Plan.Memories.Values.OrderBy(m => m.Original.Id, StringComparer.Ordinal).First().Original;
        append("function chdl_m16_binary(a: std_ulogic_vector) return boolean is\nbegin\n  for i in a'range loop\n    if a(i)/='0' and a(i)/='1' then return false; end if;\n  end loop;\n  return true;\nend function;\n", origin, "MemoryBinaryAddressFunction");
        foreach (var plan in input.Plan.Memories.Values.OrderBy(m => m.Original.Id, StringComparer.Ordinal))
        {
            append("type " + plan.Name + "_words is array(0 to " + N(plan.Original.Depth - 1) + ") of " + VhdlExpressions.TypeText(plan.WordType) + ";\n", plan.Original, "MemoryArrayType");
            if (plan.Image.Pages.Count != 0)
                PagedImage(plan, append);
            else if (plan.Image.Policy == MemoryImagePolicy.ProfileDefaultX)
                append("signal " + plan.Name + ": " + plan.Name + "_words := (others => (others => 'X'));\n", plan.Image, "MemoryDefaultUnknown");
            else
            {
                append("signal " + plan.Name + ": " + plan.Name + "_words := (\n", plan.Image, "MemoryImageStart");
                for (int index = 0; index < plan.Image.ImageWords.Count; index++)
                    append("  " + N(index) + " => " + VhdlExpressions.Literal(plan.WordType, plan.Image.ImageWords[index]) + (index == plan.Image.ImageWords.Count - 1 ? "\n" : ",\n"), plan.Image, "MemoryImageWord");
                append(");\n", plan.Image, "MemoryImageEnd");
            }
        }
    }
    private static void PagedImage(VhdlMemoryPlan plan, Action<string, IrElement, string> append)
    {
        string width = N(plan.WordType.Width);
        string array = plan.Name + "_words";
        string create = plan.Name + "_image";
        append("function " + create + " return " + array + " is\n" +
            "  variable result: " + array + ";\n" +
            "  procedure put(first: natural; states: std_ulogic_vector) is\n" +
            "  begin\n" +
            "    for word in 0 to states'length / " + width + " - 1 loop\n" +
            "      result(first + word) := states(states'left + word * " + width + " to states'left + (word + 1) * " + width + " - 1);\n" +
            "    end loop;\n" +
            "  end procedure;\n" +
            "begin\n", plan.Image, "MemoryImageStart");
        int offset = 0;
        foreach (var page in plan.Image.Pages)
        {
            append("  put(" + N(offset) + ", \"" + page.ReadStates() + "\");\n", plan.Image, "MemoryImagePage");
            offset += page.Count;
        }
        append("  return result;\nend function;\nsignal " + plan.Name + ": " + array + " := " + create + ";\n",
            plan.Image, "MemoryImageEnd");
    }
    private static void Guards(VerifiedVhdlModel input, Action<string, IrElement, string> emit)
    {
        string Binary(string id) { string value = Cell(input, id); return "(" + value + "/='0' and " + value + "/='1')"; }
        void Reject(string condition, string code, IrElement row)
            => emit("assert not " + condition + " report \"CHDL_M16:" + code + ":" + row.Id + "\" severity failure;", row, code);
        foreach (var fifo in input.Model.MemoryMetadata.FifoContracts.OrderBy(f => f.Id, StringComparer.Ordinal))
        {
            Reject(Binary(fifo.ResetId), "FifoControlUnknown", fifo);
            emit("if " + Cell(input, fifo.ResetId) + "='0' then", fifo, "FifoPriorityReset");
            Reject(Binary(fifo.FlushId), "FifoControlUnknown", fifo);
            emit("if " + Cell(input, fifo.FlushId) + "='0' then", fifo, "FifoPriorityFlush");
            Reject(Binary(fifo.AbortId), "FifoControlUnknown", fifo);
            emit("if " + Cell(input, fifo.AbortId) + "='0' then", fifo, "FifoPriorityAbort");
            var streams = input.Model.Metadata.Configuration.Streams;
            Reject(Binary(streams.Single(s => s.Id == fifo.InputStreamId).ValidId), "FifoControlUnknown", fifo);
            Reject(Binary(streams.Single(s => s.Id == fifo.OutputStreamId).ReadyId), "FifoControlUnknown", fifo);
            emit("end if;\nend if;\nend if;", fifo, "FifoDomainGuardEnd");
        }
        foreach (var plan in input.Plan.Memories.Values.OrderBy(m => m.Original.Id, StringComparer.Ordinal))
        {
            var read = plan.ReadPort; var write = plan.WritePort;
            Reject(Binary(read.ResetId), "MemoryResetUnknown", read);
            emit("if " + Cell(input, read.ResetId) + "='0' then", read, "MemoryResetPriority");
            Reject(Binary(read.EnableId), "MemoryEnableUnknown", read);
            if (write is not null) Reject(Binary(write.EnableId), "MemoryEnableUnknown", write);
            void Address(string id, string enable, IrElement row)
            {
                string value = Cell(input, id);
                emit("if " + Cell(input, enable) + "='1' then", row, "EnabledMemoryAddress");
                Reject("(not chdl_m16_binary(" + value + "))", "MemoryAddressUnknown", row);
                emit("if chdl_m16_binary(" + value + ") then", row, "BinaryMemoryAddress");
                Reject("(to_integer(unsigned(" + value + ")) >= " + N(plan.Original.Depth) + ")", "MemoryAddressOutOfRange", row);
                emit("end if;\nend if;", row, "EnabledMemoryAddressEnd");
            }
            Address(read.AddressId, read.EnableId, read);
            if (write is not null) Address(write.AddressId, write.EnableId, write);
            emit("end if;", read, "MemoryDomainGuardEnd");
        }
    }
    private static void Commit(VerifiedVhdlModel input, Action<string, IrElement, string> emit)
    {
        foreach (var plan in input.Plan.Memories.Values.OrderBy(m => m.Original.Id, StringComparer.Ordinal))
        {
            var read = plan.ReadPort; var write = plan.WritePort; string q = Cell(input, read.ResultRegisterId);
            emit("if " + Cell(input, read.ResetId) + "='1' then\n" + q + " <= (others => '0');\nelse", read, "MemoryReadReset");
            if (write is not null)
                emit("if " + Cell(input, write.EnableId) + "='1' then\n" + plan.Name + "(to_integer(unsigned(" + Cell(input, write.AddressId) + "))) <= chdl_guard(" + Cell(input, write.DataId) + ");\nend if;", write, "MemoryWriteCommit");
            emit("if " + Cell(input, read.EnableId) + "='1' then", read, "MemoryReadEnable");
            string value = "chdl_guard(" + plan.Name + "(to_integer(unsigned(" + Cell(input, read.AddressId) + "))))";
            if (write is not null && read.CollisionMode != MemoryCollisionPolicy.ReadFirst)
            {
                string collision = "(" + Cell(input, write.EnableId) + "='1' and " + Cell(input, read.AddressId) + "=" + Cell(input, write.AddressId) + ")";
                if (read.CollisionMode == MemoryCollisionPolicy.WriteFirst)
                    emit("if " + collision + " then\n" + q + " <= chdl_guard(" + Cell(input, write.DataId) + ");\nelse\n" + q + " <= " + value + ";\nend if;", read, "MemoryWriteFirstRead");
                else emit("if not " + collision + " then\n" + q + " <= " + value + ";\nend if;", read, "MemoryNoChangeRead");
            }
            else emit(q + " <= " + value + ";", read, "MemoryOldWordRead");
            emit("end if;\nend if;", read, "MemoryCommitEnd");
        }
    }
    internal static VhdlCombinationalFragment ClockedProcesses(VerifiedVhdlModel input, int maxBytes, long maxWork, CancellationToken token)
        => new ClockedBuilder(input, maxBytes, maxWork, token).Run();

    private sealed class ClockedBuilder(VerifiedVhdlModel input, int maxBytes, long maxWork, CancellationToken token)
    {
        private readonly Stopwatch timer = Stopwatch.StartNew();
        private readonly StringBuilder declarations = new(), body = new(), output = new();
        private readonly List<VhdlRtlRegion> declarationRegions = [], bodyRegions = [], regions = [];
        private readonly Dictionary<string, string> drivers = new(StringComparer.Ordinal);
        private long work, bytes; private int declarationLine = 1, bodyLine = 1, line = 1;
        private int Cap(string name) => input.Configuration.GetProperty("limits").GetProperty(name).GetInt32();
        private VhdlAdmissionException Error(string code, string message, IrElement row, VhdlStatus status = VhdlStatus.ResourceLimit)
            => new(code, message, status, row.Id, row.Instance, row.Source);
        private void Check(IrElement row, long count = 1)
        {
            if (token.IsCancellationRequested) throw Error("Canceled", "Combined memory/scalar process lowering canceled.", row, VhdlStatus.Canceled);
            if (!IrProfile.IsM17(input.Model.Profile) && (count < 0 || count > maxWork - work || timer.ElapsedMilliseconds > Cap("maxLoweringMilliseconds")))
                throw Error("M16SequentialWork", "Combined memory/scalar lowering exceeds its work/time cap.", row);
            if (IrProfile.IsM17(input.Model.Profile))
            {
                if (count < 0 || count > maxWork - work)
                    throw Error("M16SequentialWork", $"VHDL memory process lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {maxWork} units (used {work}, requested {count}, elapsed {timer.ElapsedMilliseconds} ms).", row);
                int milliseconds = Cap("maxLoweringMilliseconds");
                if (milliseconds > 0 && timer.ElapsedMilliseconds > milliseconds)
                    throw Error("M16SequentialDeadline", $"VHDL memory process lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its explicit limit of {milliseconds} ms after {timer.ElapsedMilliseconds} ms.", row);
            }
            work += count;
        }
        private void Part(StringBuilder target, List<VhdlRtlRegion> rows, ref int cursor, string data, IrElement row, string kind)
        {
            int size = Encoding.UTF8.GetByteCount(data); Check(row, size + 1L);
            if (size > maxBytes - bytes) throw Error("M16SequentialBytes", "Combined memory/scalar process exceeds its byte cap.", row);
            bytes += size; int start = cursor; target.Append(data); cursor += data.Count(c => c == '\n');
            rows.Add(new(row.Id, row.Instance, kind, row.Source, start, cursor - 1, Encoding.UTF8.GetByteCount(data.TrimEnd('\n').Split('\n')[^1]) + 1));
        }
        private void Declare(string data, IrElement row, string kind) => Part(declarations, declarationRegions, ref declarationLine, data + "\n", row, kind);
        private void Emit(string data, IrElement row, string kind) => Part(body, bodyRegions, ref bodyLine, data + "\n", row, kind);
        private void Append(string data, IrElement row, string kind) => Part(output, regions, ref line, data, row, kind);
        internal VhdlCombinationalFragment Run()
        {
            var root = input.Model.Instances.Single(i => i.Instance == input.Model.Root); Check(root);
            if (input.Plan.ClockId is null) return new("", [], new(StringComparer.Ordinal), work);
            if (maxBytes < 1 || maxBytes > Cap("maxGeneratedBytes") || maxWork < 1 || maxWork > Cap("maxLoweringWork")) throw Error("M16SequentialBudget", "Combined lowering caps must fit the admitted request.", root);
            var clock = input.Plan.Storage[input.Plan.ClockId];
            Emit("-- synthesis translate_off\n" + (IrProfile.IsM17(input.Model.Profile) ? "if not chdl_m17_synthesis then\n" : "") + "assert chdl_native(" + clock.ValueName + ") report \"M09_DOMAIN|clock|\" & std_ulogic'image(" + clock.ValueName + ") severity failure;\n" + (IrProfile.IsM17(input.Model.Profile) ? "end if;\n" : "") + "-- synthesis translate_on", clock.Original, "ClockDomainGuard");
            bool m17 = IrProfile.IsM17(input.Model.Profile);
            Emit(m17 ? "if (chdl_m17_synthesis and rising_edge(" + clock.ValueName + ")) or ((not chdl_m17_synthesis) and " + clock.ValueName + "'event and " + clock.ValueName + "='1' and " + clock.ValueName + "'last_value='0') then" : "if " + clock.ValueName + "'event and " + clock.ValueName + "='1' and " + clock.ValueName + "'last_value='0' then", clock.Original, "ExactClockGuard");
            Emit("-- synthesis translate_off", root, "SimulationDomainGuardsStart"); if (m17) { Emit("if not chdl_m17_synthesis then", root, "M17LogicalGuardSelection"); VhdlNativeRegisters.Guards(input, Emit); } Guards(input, Emit); if (m17) Emit("end if;", root, "M17LogicalGuardSelectionEnd"); Emit("-- synthesis translate_on", root, "SimulationDomainGuardsEnd");
            foreach (var process in input.Plan.Processes.Where(p => p.Kind == IrProcessKind.Clocked).OrderBy(p => p.Id, StringComparer.Ordinal)) Process(process);
            foreach (var storage in input.Plan.Storage.Values.Where(s => !s.IsAlias && s.Owner == VhdlCellOwner.Clocked).OrderBy(s => s.CanonicalId, StringComparer.Ordinal))
            {
                Emit(storage.ValueName + " <= chdl_guard(d_" + storage.CanonicalId + ");", storage.Original, "DeferredRegisterCommit");
                Check(storage.Original); drivers.Add(storage.CanonicalId, "d_" + storage.CanonicalId);
            }
            Commit(input, Emit); Emit("end if;", clock.Original, "ClockGuardEnd");
            // Account the final immutable result copies separately from the owned part buffers.
            Check(root, declarations.Length + body.Length);
            bytes = 0;
            Append("p_m16_" + input.Model.Id + ": process(" + clock.ValueName + ")\n", root, "CombinedProcessHeader");
            int declarationOffset = line - 1;
            if (declarations.Length != 0) Append(declarations.ToString(), root, "CombinedProcessDeclarations");
            foreach (var region in declarationRegions) { Check(root); regions.Add(region with { StartLine = region.StartLine + declarationOffset, EndLine = region.EndLine + declarationOffset }); }
            Append("begin\n", root, "CombinedProcessBegin"); int bodyOffset = line - 1;
            Append(body.ToString(), root, "CombinedProcessBody");
            foreach (var region in bodyRegions) { Check(root); regions.Add(region with { StartLine = region.StartLine + bodyOffset, EndLine = region.EndLine + bodyOffset }); }
            Append("end process;\n", root, "CombinedProcessEnd"); Check(root);
            return new(output.ToString(), regions, drivers, work);
        }
        private void Process(IrProcess process)
        {
            Check(process, input.Plan.Storage.Count + process.Locals.Count + 1L);
            if (process.Trigger != IrTrigger.ExactZeroToOne || process.Clock is null || input.Plan.Storage[process.Clock].CanonicalId != input.Plan.ClockId)
                throw Error("ClockDomain", "Scalar owner must use the single exact canonical clock.", process, VhdlStatus.UnsupportedModel);
            var owned = input.Plan.Storage.Values.Where(s => !s.IsAlias && s.OwnerId == process.Id).OrderBy(s => s.CanonicalId, StringComparer.Ordinal).ToArray();
            if (owned.Any(s => s.Owner != VhdlCellOwner.Clocked || s.Original.Kind != IrStorageKind.Register)) throw Error("ProcessOwner", "Scalar clocked ownership differs from verified layout.", process, VhdlStatus.UnsupportedModel);
            var locals = process.Locals.ToDictionary(l => l.Id, l => new VhdlLocalBinding(l.Type, input.Plan.Symbols[l.Id]), StringComparer.Ordinal);
            foreach (var local in process.Locals.OrderBy(l => l.Id, StringComparer.Ordinal)) Declare("variable " + locals[local.Id].Symbol + ": " + VhdlExpressions.TypeText(local.Type) + ";", local, "LocalDeclaration");
            foreach (var storage in owned)
            {
                Declare("variable d_" + storage.CanonicalId + ": " + VhdlExpressions.TypeText(storage.Original.Type) + ";", storage.Original, "ProposalDeclaration");
                Emit("d_" + storage.CanonicalId + " := chdl_guard(" + storage.ValueName + ");", storage.Original, "HoldProposal");
            }
            Emit("null;", process, "ClockedActivation");
            void Statements(IEnumerable<IrStatement> statements, int depth)
            {
                if (depth > Cap("maxExpressionDepth")) throw Error("StatementDepth", "Scalar statement nesting exceeds its cap.", process);
                foreach (var statement in statements)
                {
                    Check(statement, input.Model.Expressions.Count + locals.Count + 1L);
                    var fragment = VhdlExpressions.LowerAtExactEdge(input, statement.Value, statement.Id, locals, maxBytes, token);
                    Check(statement, fragment.Temporaries.Count);
                    foreach (var temporary in fragment.Temporaries)
                    {
                        var original = input.Model.Expressions.Single(e => e.Id == temporary.ExpressionId);
                        Declare(temporary.Declaration, original, "ExpressionDeclaration"); Emit(temporary.Assignment, original, "Expression");
                    }
                    if (statement.Kind == IrStatementKind.AssignLocal)
                    {
                        var local = process.Locals.Single(l => l.Id == statement.Target);
                        Emit(locals[local.Id].Symbol + " := " + fragment.Root + ";", local, "LocalAssignment");
                        bodyRegions.Add(new(statement.Id, statement.Instance, "LocalStatement", statement.Source, bodyLine - 1, bodyLine - 1, Encoding.UTF8.GetByteCount(locals[local.Id].Symbol + " := " + fragment.Root + ";") + 1));
                    }
                    else if (statement.Kind == IrStatementKind.Next)
                    {
                        var target = input.Plan.Storage[statement.Target!];
                        if (target.Owner != VhdlCellOwner.Clocked || target.OwnerId != process.Id) throw Error("ProcessOwner", "Next targets a foreign scalar owner.", statement, VhdlStatus.UnsupportedModel);
                        Emit("d_" + target.CanonicalId + " := " + fragment.Root + ";", statement, "NextProposal");
                    }
                    else if (statement.Kind == IrStatementKind.If)
                    {
                        if (!fragment.Type.Equals(IrType.Boolean)) throw Error("PredicateType", "Source branch requires a binary predicate.", statement, VhdlStatus.UnsupportedModel);
                        Emit("if " + fragment.Root + " then", statement, "Branch"); Statements(statement.WhenTrue, depth + 1);
                        if (statement.WhenTrue.Count == 0) Emit("null;", statement, "EmptyBranch");
                        Emit("else", statement, "BranchElse"); Statements(statement.WhenFalse, depth + 1);
                        if (statement.WhenFalse.Count == 0) Emit("null;", statement, "EmptyBranch"); Emit("end if;", statement, "BranchEnd");
                    }
                    else throw Error("ProcessStatement", "The clocked source body contains an unsupported statement.", statement, VhdlStatus.UnsupportedModel);
                }
            }
            Statements(process.Body, 0);
        }
    }
}
