using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

// No protocol state is implemented here: the decoder remains ordinary scalar IR.
internal static class VerilogNativeRegisters
{
    internal static string Kind(IrElement row) => row switch
    { NativeRegisterBank => "RegisterBank", NativeRegisterWord => "RegisterWord", NativeGeneratedArtifact => "GeneratedArtifact", NativeRegisterContract => "RegisterContract", _ => VerilogMemory.Kind(row) };
    internal static long Work(HardwareModel model)
        => checked(2048L * model.RegisterMetadata.Banks.Count + 64L * model.RegisterMetadata.Words.Count);
    internal static void Guards(VerifiedVerilogModel input, Action<string, IrElement, string> emit)
    {
        string Cell(string id) => input.Plan.Storage[id].CanonicalName;
        string Unknown(string id) => "((" + Cell(id) + " !== 1'b0) && (" + Cell(id) + " !== 1'b1))";
        void Fail(string condition, string code, NativeRegisterBank row)
            => emit("    if (" + condition + ") $fatal(1, \"CHDL_M17:" + code + ":" + row.Id + "\");\n", row, code);
        foreach (var row in input.Model.RegisterMetadata.Banks.OrderBy(b => b.Id, StringComparer.Ordinal))
        {
            Fail(Unknown(row.ResetId), "RegisterResetUnknown", row);
            emit("    if (" + Cell(row.ResetId) + " === 1'b0) begin\n", row, "RegisterResetPriority");
            Fail(Unknown(row.RequestValidId), "RegisterControlUnknown", row);
            Fail(Unknown(row.ResponseReadyId), "RegisterControlUnknown", row);
            emit("    if (" + Cell(row.RequestValidId) + " === 1'b1) begin\n", row, "RegisterRequestRelevant");
            Fail(Unknown(row.RequestReadyId), "RegisterControlUnknown", row);
            emit("    if (" + Cell(row.RequestReadyId) + " === 1'b1) begin\n", row, "RegisterAcceptedRequest");
            Fail(Unknown(row.RequestWriteId), "RegisterControlUnknown", row);
            Fail("((^" + Cell(row.AddressId) + ") === 1'bx)", "RegisterAddressUnknown", row);
            emit("    if (" + Cell(row.RequestWriteId) + " === 1'b1) begin\n", row, "RegisterWriteRelevant");
            Fail("((^" + Cell(row.WriteStrobesId) + ") === 1'bx)", "RegisterStrobeUnknown", row);
            for (int lane = 0; lane < 4; lane++)
                Fail("((" + Cell(row.WriteStrobesId) + "[" + lane + "] === 1'b1) && ((^" + Cell(row.WriteDataId) + "[" + (lane * 8 + 7) + ":" + (lane * 8) + "]) === 1'bx))", "RegisterDataUnknown", row);
            emit("    end\n    end\n    end\n    end\n", row, "RegisterGuardsEnd");
        }
    }
}
