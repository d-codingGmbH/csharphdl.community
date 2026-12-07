using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

public sealed partial class RuntimeStorage
{
    // This boundary validates sampled domains only. Pending responses, decode,
    // byte merging and side effects remain ordinary generated hardware processes.
    private void ValidateRegisterDomains(RuntimeWork work, CancellationToken token)
    {
        var metadata = Model.Model.RegisterMetadata;
        if (metadata is null) return;
        var snapshot = Volatile.Read(ref bank);
        work.Charge(metadata.Banks.Count, token);
        foreach (var row in metadata.Banks.OrderBy(b => b.Id, StringComparer.Ordinal))
        {
            RuntimeException Unknown(string code, string endpoint)
                => new(new RuntimeDiagnostic(RuntimeFailure.InvalidValue,
                    "A relevant sampled register input contains X/Z.", code: code,
                    modelId: Model.ModelId, elementId: row.Id, instance: row.Instance,
                    sources: [row.Source, Model.Bindings[endpoint].Storage.Source]));
            string Read(string endpoint)
            {
                var value = snapshot.Values[Model.Bindings[endpoint].CanonicalId];
                work.Charge(value.Type.Width + 1L, token);
                return value.Bits;
            }
            bool Binary(string endpoint, string code)
            {
                var bits = Read(endpoint);
                if (bits is not ("0" or "1")) throw Unknown(code, endpoint);
                return bits == "1";
            }
            void Known(string bits, string endpoint, string code)
            {
                foreach (var bit in bits)
                    if (bit is not ('0' or '1')) throw Unknown(code, endpoint);
            }

            if (Binary(row.ResetId, "RegisterResetUnknown")) continue;
            bool valid = Binary(row.RequestValidId, "RegisterControlUnknown");
            _ = Binary(row.ResponseReadyId, "RegisterControlUnknown");
            if (!valid || !Binary(row.RequestReadyId, "RegisterControlUnknown")) continue;
            bool write = Binary(row.RequestWriteId, "RegisterControlUnknown");
            Known(Read(row.AddressId), row.AddressId, "RegisterAddressUnknown");
            if (!write) continue;
            var strobes = Read(row.WriteStrobesId);
            Known(strobes, row.WriteStrobesId, "RegisterStrobeUnknown");
            // Validate every asserted byte even for unmapped/RO addresses and
            // unused high FIFO bytes. Unstrobed payload bits remain irrelevant.
            var data = Read(row.WriteDataId);
            for (int lane = 0; lane < 4; lane++)
            {
                if (strobes[3 - lane] != '1') continue;
                int first = 24 - 8 * lane;
                for (int bit = first; bit < first + 8; bit++)
                    if (data[bit] is not ('0' or '1')) throw Unknown("RegisterDataUnknown", row.WriteDataId);
            }
        }
    }
}
