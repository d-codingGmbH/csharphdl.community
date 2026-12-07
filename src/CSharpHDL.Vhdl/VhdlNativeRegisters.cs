using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

// No protocol state is implemented here: the decoder remains ordinary scalar IR.
internal static class VhdlNativeRegisters
{
    internal static string Kind(IrElement row) => row switch
    { NativeRegisterBank => "RegisterBank", NativeRegisterWord => "RegisterWord", NativeGeneratedArtifact => "GeneratedArtifact", NativeRegisterContract => "RegisterContract", _ => VhdlMemory.Kind(row) };
    internal static long Work(HardwareModel model)
        => checked(2048L * model.RegisterMetadata.Banks.Count + 64L * model.RegisterMetadata.Words.Count);
    internal static void Declarations(VerifiedVhdlModel input, Action<string, IrElement, string> emit)
    {
        if (input.Model.RegisterMetadata.Banks.Count == 0) return;
        emit("function chdl_m17_binary(a: std_ulogic_vector) return boolean is\nbegin\n  for i in a'range loop\n    if a(i)/='0' and a(i)/='1' then return false; end if;\n  end loop;\n  return true;\nend function;\n", input.Model.RegisterMetadata.Banks[0], "RegisterBinaryFunction");
    }
    internal static void Guards(VerifiedVhdlModel input, Action<string, IrElement, string> emit)
    {
        string Cell(string id) => input.Plan.Storage[id].ValueName;
        string Unknown(string id) => "(" + Cell(id) + "/='0' and " + Cell(id) + "/='1')";
        void Fail(string condition, string code, NativeRegisterBank row)
            => emit("assert not " + condition + " report \"CHDL_M17:" + code + ":" + row.Id + "\" severity failure;", row, code);
        foreach (var row in input.Model.RegisterMetadata.Banks.OrderBy(b => b.Id, StringComparer.Ordinal))
        {
            Fail(Unknown(row.ResetId), "RegisterResetUnknown", row);
            emit("if " + Cell(row.ResetId) + "='0' then", row, "RegisterResetPriority");
            Fail(Unknown(row.RequestValidId), "RegisterControlUnknown", row);
            Fail(Unknown(row.ResponseReadyId), "RegisterControlUnknown", row);
            emit("if " + Cell(row.RequestValidId) + "='1' then", row, "RegisterRequestRelevant");
            Fail(Unknown(row.RequestReadyId), "RegisterControlUnknown", row);
            emit("if " + Cell(row.RequestReadyId) + "='1' then", row, "RegisterAcceptedRequest");
            Fail(Unknown(row.RequestWriteId), "RegisterControlUnknown", row);
            Fail("(not chdl_m17_binary(" + Cell(row.AddressId) + "))", "RegisterAddressUnknown", row);
            emit("if " + Cell(row.RequestWriteId) + "='1' then", row, "RegisterWriteRelevant");
            Fail("(not chdl_m17_binary(" + Cell(row.WriteStrobesId) + "))", "RegisterStrobeUnknown", row);
            for (int lane = 0; lane < 4; lane++)
                Fail("(" + Cell(row.WriteStrobesId) + "(" + lane + ")='1' and not chdl_m17_binary(" + Cell(row.WriteDataId) + "(" + (lane * 8 + 7) + " downto " + (lane * 8) + ")))", "RegisterDataUnknown", row);
            emit("end if;\nend if;\nend if;\nend if;", row, "RegisterGuardsEnd");
        }
    }
}
