using System.Globalization;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

// Pure, value-independent lowering helpers shared by admission and strict v3 map validation.
internal static class VerilogMemory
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
        catch (OverflowException) { throw new VerilogContractException("MemoryWork", "Memory lowering work exceeds its finite range.", VerilogStatus.ResourceLimit); }
    }
    private static string N(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Cell(VerifiedVerilogModel input, string id) => input.Plan.Storage[id].CanonicalName;

    internal static void Declarations(VerifiedVerilogModel input, Action<string, IrElement, string> append)
    {
        foreach (var plan in input.Plan.Memories.Values.OrderBy(p => p.Original.Id, StringComparer.Ordinal))
        {
            append("reg " + VerilogExpressions.TypeText(plan.WordType) + plan.Name + " [0:" + N(plan.Original.Depth - 1) + "];\n", plan.Original, "MemoryArrayDeclaration");
            if (plan.Image.Policy == MemoryImagePolicy.ProfileDefaultX || plan.Image.Pages.Count != 0)
                append("integer " + plan.Name + "_init;\n", plan.Image, "MemoryInitializationIndex");
            for (int page = 0; page < plan.Image.Pages.Count; ++page)
            {
                var packed = plan.Image.Pages[page];
                string states = packed.ReadStates().ToLowerInvariant();
                // Keep each token below the scanner limit of Verilog-2001 tools.
                const int literalBits = 1024;
                var literals = new List<string>();
                for (int offset = 0; offset < states.Length; offset += literalBits)
                {
                    int count = Math.Min(literalBits, states.Length - offset);
                    literals.Add(N(count) + "'b" + states.Substring(offset, count));
                }
                string value = literals.Count == 1 ? literals[0] : "{\n  " + string.Join(",\n  ", literals) + "\n}";
                append("localparam [" + N(states.Length - 1) + ":0] " + plan.Name + "_image_" + N(page) +
                    " = " + value + ";\n", plan.Image, "MemoryImagePage");
            }
        }
    }
    internal static void Initialize(VerifiedVerilogModel input, Action<string, IrElement, string> append)
    {
        foreach (var plan in input.Plan.Memories.Values.OrderBy(p => p.Original.Id, StringComparer.Ordinal))
        {
            if (plan.Image.Pages.Count != 0)
            {
                string index = plan.Name + "_init";
                int offset = 0;
                for (int page = 0; page < plan.Image.Pages.Count; ++page)
                {
                    var packed = plan.Image.Pages[page];
                    append("  for (" + index + " = 0; " + index + " < " + N(packed.Count) + "; " + index + " = " + index + " + 1) " +
                        plan.Name + "[" + N(offset) + " + " + index + "] = " + plan.Name + "_image_" + N(page) +
                        "[(" + N(packed.Count - 1) + " - " + index + ") * " + N(packed.Width) + " +: " + N(packed.Width) + "];\n",
                        plan.Image, "MemoryImagePageInitialization");
                    offset += packed.Count;
                }
            }
            else if (plan.Image.Policy == MemoryImagePolicy.ExplicitWords)
            {
                for (int index = 0; index < plan.Image.ImageWords.Count; index++)
                    append("  " + plan.Name + "[" + N(index) + "] = " + N(plan.WordType.Width) + "'b" + plan.Image.ImageWords[index].ToLowerInvariant() + ";\n", plan.Image, "MemoryImageWord");
            }
            else
                append("  for (" + plan.Name + "_init = 0; " + plan.Name + "_init < " + N(plan.Original.Depth) + "; " + plan.Name + "_init = " + plan.Name + "_init + 1) " + plan.Name + "[" + plan.Name + "_init] = {" + N(plan.WordType.Width) + "{1'bx}};\n", plan.Image, "MemoryDefaultUnknown");
        }
    }
    internal static void Guards(VerifiedVerilogModel input, Action<string, IrElement, string> append)
    {
        string Binary(string id) { string value = Cell(input, id); return "((" + value + " !== 1'b0) && (" + value + " !== 1'b1))"; }
        void Fail(string condition, string code, IrElement row, string indent = "    ")
            => append(indent + "if (" + condition + ") $fatal(1, \"CHDL_M16:" + code + ":" + row.Id + "\");\n", row, code);
        foreach (var fifo in input.Model.MemoryMetadata.FifoContracts.OrderBy(f => f.Id, StringComparer.Ordinal))
        {
            Fail(Binary(fifo.ResetId), "FifoControlUnknown", fifo);
            append("    else if (" + Cell(input, fifo.ResetId) + " === 1'b0) begin\n", fifo, "FifoPriorityReset");
            Fail(Binary(fifo.FlushId), "FifoControlUnknown", fifo, "      ");
            append("      else if (" + Cell(input, fifo.FlushId) + " === 1'b0) begin\n", fifo, "FifoPriorityFlush");
            Fail(Binary(fifo.AbortId), "FifoControlUnknown", fifo, "        ");
            append("        else if (" + Cell(input, fifo.AbortId) + " === 1'b0) begin\n", fifo, "FifoPriorityAbort");
            var streams = input.Model.Metadata.Configuration.Streams;
            Fail(Binary(streams.Single(s => s.Id == fifo.InputStreamId).ValidId), "FifoControlUnknown", fifo, "          ");
            Fail(Binary(streams.Single(s => s.Id == fifo.OutputStreamId).ReadyId), "FifoControlUnknown", fifo, "          ");
            append("        end\n      end\n    end\n", fifo, "FifoDomainGuardEnd");
        }
        foreach (var plan in input.Plan.Memories.Values.OrderBy(p => p.Original.Id, StringComparer.Ordinal))
        {
            var read = plan.ReadPort; var write = plan.WritePort;
            Fail(Binary(read.ResetId), "MemoryResetUnknown", read);
            append("    else if (" + Cell(input, read.ResetId) + " === 1'b0) begin\n", read, "MemoryResetPriority");
            Fail(Binary(read.EnableId), "MemoryEnableUnknown", read, "      ");
            if (write is not null) Fail(Binary(write.EnableId), "MemoryEnableUnknown", write, "      ");
            void Address(string id, string enable, IrElement row)
            {
                string address = Cell(input, id);
                append("      if (" + Cell(input, enable) + " === 1'b1) begin\n", row, "EnabledMemoryAddress");
                Fail("((^" + address + ") === 1'bx)", "MemoryAddressUnknown", row, "        ");
                append("        else if (" + address + " >= 32'd" + N(plan.Original.Depth) + ") $fatal(1, \"CHDL_M16:MemoryAddressOutOfRange:" + row.Id + "\");\n", row, "MemoryAddressOutOfRange");
                append("      end\n", row, "EnabledMemoryAddressEnd");
            }
            Address(read.AddressId, read.EnableId, read);
            if (write is not null) Address(write.AddressId, write.EnableId, write);
            append("    end\n", read, "MemoryDomainGuardEnd");
        }
    }
    internal static void Commit(VerifiedVerilogModel input, Action<string, IrElement, string> append)
    {
        foreach (var plan in input.Plan.Memories.Values.OrderBy(p => p.Original.Id, StringComparer.Ordinal))
        {
            var read = plan.ReadPort; var write = plan.WritePort; string q = Cell(input, read.ResultRegisterId);
            append("    if (" + Cell(input, read.ResetId) + " === 1'b1) begin\n      " + q + " <= {" + N(plan.WordType.Width) + "{1'b0}};\n    end else begin\n", read, "MemoryReadReset");
            if (write is not null)
                append("      if (" + Cell(input, write.EnableId) + " === 1'b1) " + plan.Name + "[" + Cell(input, write.AddressId) + "] <= " + Cell(input, write.DataId) + ";\n", write, "MemoryWriteCommit");
            append("      if (" + Cell(input, read.EnableId) + " === 1'b1) begin\n", read, "MemoryReadEnable");
            string value = plan.Name + "[" + Cell(input, read.AddressId) + "]";
            if (write is not null && read.CollisionMode != MemoryCollisionPolicy.ReadFirst)
            {
                string collision = "((" + Cell(input, write.EnableId) + " === 1'b1) && (" + Cell(input, read.AddressId) + " == " + Cell(input, write.AddressId) + "))";
                if (read.CollisionMode == MemoryCollisionPolicy.WriteFirst)
                    append("        if (" + collision + ") " + q + " <= " + Cell(input, write.DataId) + ";\n        else " + q + " <= " + value + ";\n", read, "MemoryWriteFirstRead");
                else append("        if (!" + collision + ") " + q + " <= " + value + ";\n", read, "MemoryNoChangeRead");
            }
            else append("        " + q + " <= " + value + ";\n", read, "MemoryOldWordRead");
            append("      end\n    end\n", read, "MemoryCommitEnd");
        }
    }
}
