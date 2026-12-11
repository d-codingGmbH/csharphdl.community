using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    public static partial class NativeRegisterSourceWriter
    {
        private static string HostName(string name)
        {
            string raw = name.TrimStart('@');
            switch (raw)
            {
                case "PWM_SHADOW": return "PwmDuty";
                case "PWM_ACTIVE": return "PwmActive";
                case "ACQ_COUNT": return "AcqCount";
                case "TX_COUNT": return "TxCount";
            }
            return string.Concat(raw.Split('_').Where(p => p.Length != 0).Select(p =>
                char.ToUpperInvariant(p[0]) + (p.Skip(1).All(c => !char.IsLetter(c) || char.IsUpper(c)) ? p.Substring(1).ToLowerInvariant() : p.Substring(1))));
        }
        private static NativeGeneratedSource Host(NativeBankPlan bank, CancellationToken token)
        {
            var text = new SourceText(token); Open(text, bank);
            text.Line("public sealed class RegisterAccessors {");
            bool shared = bank.SharedContractHashes != null;
            bool wide = bank.BusProfile == NativeRegisterBank.WideBusVersion;
            string capability = wide
                ? "if (!(transport is global::CSharpHDL.IRegisterAddressTransport addressed) || addressed.AddressBits != AddressBits) throw new global::System.ArgumentException(\"RegisterAddressWidthMismatch\",nameof(transport)); "
                : "";
            if (wide) text.Line("public const int AddressBits = 16;");
            if (!shared) text.Line("public const string ContractSha256 = \"" + bank.ContractSha256 + "\";");
            text.Line("private readonly global::CSharpHDL.IRegisterTransport __transport;");
            if (!shared)
                text.Line("public RegisterAccessors(global::CSharpHDL.IRegisterTransport transport) { if (transport == null) throw new global::System.ArgumentNullException(nameof(transport)); " + capability + "__transport = transport; }");
            else
            {
                text.Line("public string ContractSha256 { get; }");
                text.Line("public RegisterAccessors(global::CSharpHDL.IRegisterTransport transport, string contractSha256) {");
                text.Line("if (transport == null) throw new global::System.ArgumentNullException(nameof(transport));");
                if (wide) text.Line(capability.TrimEnd());
                text.Line("switch (contractSha256) {");
                foreach (string hash in bank.SharedContractHashes)
                    text.Line("case \"" + hash + "\":");
                text.Line("break; default: throw new global::System.ArgumentException(\"UnknownRegisterContract\",nameof(contractSha256)); }");
                text.Line("__transport = transport; ContractSha256 = contractSha256; }");
            }
            text.Line("public async global::System.Threading.Tasks.Task CheckContractAsync(global::System.Threading.CancellationToken token = default(global::System.Threading.CancellationToken)) {");
            text.Line("token.ThrowIfCancellationRequested(); using (var operation = global::CSharpHDL.RegisterTransportOperations.Enter(__transport)) { await __CheckContractCoreAsync(operation,token).ConfigureAwait(false); } }");
            text.Line("private " + (shared ? "" : "static ") + "async global::System.Threading.Tasks.Task __CheckContractCoreAsync(global::CSharpHDL.IRegisterTransport operation, global::System.Threading.CancellationToken token) {");
            for (int i = 0; i < 8; i++)
            {
                string index = i.ToString(CultureInfo.InvariantCulture);
                text.Line("token.ThrowIfCancellationRequested(); var word" + index + " = await operation.TransactAsync(new global::CSharpHDL.RegisterRequest(" + (4 * i).ToString(CultureInfo.InvariantCulture) + ",false,0U,0),token).ConfigureAwait(false);");
                string word = shared ? "__ContractWord(" + index + ")" : bank.ContractWord(i).ToString(CultureInfo.InvariantCulture) + "U";
                text.Line("if (word" + index + ".Error || word" + index + ".ReadData != " + word + ") throw new global::System.InvalidOperationException(\"RegisterContractMismatch\");");
            }
            text.Line("}");
            if (shared)
            {
                text.Line("private uint __ContractWord(int index) { uint value = 0;");
                text.Line("for (int i = 0; i < 4; i++) value |= uint.Parse(ContractSha256.Substring(index * 8 + i * 2, 2), global::System.Globalization.NumberStyles.HexNumber, global::System.Globalization.CultureInfo.InvariantCulture) << (8 * i);");
                text.Line("return value; }");
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var word in bank.Words)
            {
                token.ThrowIfCancellationRequested(); string stem = HostName(word.Name);
                string offset = (wide ? "(ushort)" : "") + word.ByteOffset.ToString(CultureInfo.InvariantCulture);
                string read = "Read" + (word.Name.TrimStart('@') == "PWM_SHADOW" ? "PwmShadow" : stem) + "Async";
                if (!names.Add(read)) throw new InvalidIrException(new[] { new IrFinding("InvalidRegisterDeclaration", "Generated host method names collide.", "", word.Source) });
                text.Line("public async global::System.Threading.Tasks.Task<uint> " + read + "(global::System.Threading.CancellationToken token = default(global::System.Threading.CancellationToken)) {");
                text.Line("token.ThrowIfCancellationRequested(); using (var operation = global::CSharpHDL.RegisterTransportOperations.Enter(__transport)) {");
                text.Line("await __CheckContractCoreAsync(operation,token).ConfigureAwait(false); token.ThrowIfCancellationRequested(); var response = await operation.TransactAsync(new global::CSharpHDL.RegisterRequest(" + offset + ",false,0U,0),token).ConfigureAwait(false);");
                text.Line("if (response.Error) throw new global::System.InvalidOperationException(\"RegisterResponseError\"); return response.ReadData; } }");
                if (word.Access == NativeRegisterAccess.ReadOnly) continue;
                string write = (word.Access == NativeRegisterAccess.WriteOneToClear ? "Clear" : "Write") + stem + "Async";
                if (!names.Add(write)) throw new InvalidIrException(new[] { new IrFinding("InvalidRegisterDeclaration", "Generated host method names collide.", "", word.Source) });
                string type = word.Access == NativeRegisterAccess.FifoData ? "byte" : "uint";
                text.Line("public async global::System.Threading.Tasks.Task " + write + "(" + type + " value, byte strobes = " + (word.Access == NativeRegisterAccess.FifoData ? "1" : "15") + ", global::System.Threading.CancellationToken token = default(global::System.Threading.CancellationToken)) {");
                text.Line("token.ThrowIfCancellationRequested(); using (var operation = global::CSharpHDL.RegisterTransportOperations.Enter(__transport)) {");
                text.Line("await __CheckContractCoreAsync(operation,token).ConfigureAwait(false); token.ThrowIfCancellationRequested(); var response = await operation.TransactAsync(new global::CSharpHDL.RegisterRequest(" + offset + ",true,value,strobes),token).ConfigureAwait(false);");
                text.Line("if (response.Error) throw new global::System.InvalidOperationException(\"RegisterResponseError\"); } }");
            }
            text.Line("}"); Close(text, bank); return text.Complete(bank, "Host", bank.HostPath);
        }

        private static NativeGeneratedSource Documentation(NativeBankPlan bank, CancellationToken token)
        {
            var text = new SourceText(token);
            text.Line("# Register declaration contract"); text.Line("");
            if (bank.SharedContractHashes == null)
            {
                text.Line("Bank: `" + bank.ClosedTypeKey + "`; instance: `" + bank.InstancePath + "`.");
                text.Line("Declaration contract SHA256: `" + bank.ContractSha256 + "`.");
            }
            else
            {
                text.Line("Shared bank definition: `" + bank.DefinitionTypeKey + "`.");
                text.Line("The host accessor requires the concrete instance's digest from the native register contract catalog.");
                foreach (string hash in bank.SharedContractHashes) text.Line("- `" + hash + "`");
            }
            text.Line(bank.BusProfile == NativeRegisterBank.WideBusVersion
                ? "Profile: `m17-v1`; bus: `reg32-addr16-v1`; 32-bit data, 16-bit byte addresses, four little-endian strobes, one pending response and II2."
                : "Profile: `m17-v1`; bus: `r1-reg32-v1`; data32, byte addresses, four little-endian strobes, one pending response and II2.");
            text.Line("Requests are accepted before the edge; response payload is held after acceptance until ResponseReady. Reads snapshot old state. Reset cancels pending responses.");
            text.Line(""); text.Line("| Offset | Declaration | Access | Reset | Write mask | Maximum |");
            text.Line("| --- | --- | --- | --- | --- | --- |");
            for (int i = 0; i < 8; i++)
                text.Line("| 0x" + (4 * i).ToString("x2", CultureInfo.InvariantCulture) + " | CONTRACT_ID" + i + " | ReadOnly | declaration digest word | 0 | 0xffffffff |");
            foreach (var word in bank.Words)
            {
                token.ThrowIfCancellationRequested();
                text.Line("| 0x" + word.ByteOffset.ToString("x2", CultureInfo.InvariantCulture) + " | " + word.Name + " | " + word.Access + " | 0x" + word.Reset.ToString("x8", CultureInfo.InvariantCulture) + " | 0x" + word.WriteMask.ToString("x8", CultureInfo.InvariantCulture) + " | " + word.Maximum.ToString(CultureInfo.InvariantCulture) + " |");
            }
            text.Line(""); text.Line("RW merges selected bytes and applies WriteMask before checking Maximum. Zero strobes are a successful RW/W1C no-op. W1C clears selected written-one bits; hardware set wins on the same edge.");
            text.Line("DATA reads pop once and writes push once at request acceptance; byte lane0 controls DATA writes. RO writes, missing/misaligned addresses, unavailable DATA transfers and rejected ranges return Error=1/Data=0 without a software effect.");
            text.Line("Relevant X/Z inputs fail atomically through the native domain guard. Each host operation checks all eight contract words without caching success, then performs its request under one fail-fast transport operation scope. Concurrent accessors sharing that transport object receive RegisterOperationBusy; requests are not queued or retried.");
            text.Line("A provider operation lease also protects native session ownership; a generic transport's direct raw calls remain the provider/caller's coordination responsibility. Interrupted accepted transactions are not described as rolled back.");
            text.Line("This generated table is normative declaration data. Full current-source/native/configuration identities belong to separately qualified contexts; embedding a hash of this artifact in itself would be circular.");
            return text.Complete(bank, "Documentation", bank.DocumentationPath);
        }
    }
}
