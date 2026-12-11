using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    /// <summary>Pure ordinary-source generation from one immutable bound plan.</summary>
    public static partial class NativeRegisterSourceWriter
    {
        public static IReadOnlyList<NativeGeneratedSource> Generate(NativeBankPlan bank, CancellationToken token = default(CancellationToken))
        {
            if (bank == null) throw new ArgumentNullException(nameof(bank)); token.ThrowIfCancellationRequested();
            if (bank.ContractSha256 == null || bank.ContractSha256.Length != 64)
                throw new ArgumentException("An independently bound declaration projection must precede generation.", nameof(bank));
            var names = new[] { bank.DeclarationKey, bank.ClosedTypeKey, bank.NamespaceName,
                bank.ClockName, bank.ResetName, bank.RequestValidName, bank.RequestReadyName,
                bank.RequestWriteName, bank.AddressName, bank.WriteDataName, bank.WriteStrobesName,
                bank.ResponseValidName, bank.ResponseReadyName, bank.ReadDataName, bank.ErrorName,
                bank.DataWidthTypeName, bank.AddressWidthTypeName, bank.StrobesWidthTypeName }
                .Concat(bank.Words.SelectMany(w => new[] { w.DeclarationKey, w.Name, w.ValueName,
                    w.HardwareSetName, w.ReadDataName, w.ReadValidName, w.ReadPopName,
                    w.WriteReadyName, w.WritePushName, w.WriteDataName, w.FifoWidthTypeName }));
            foreach (var name in names)
            {
                token.ThrowIfCancellationRequested();
                if (name != null && name.Length > 4096) throw new InvalidIrException(new[] {
                    new IrFinding("ResourceLimit", "Bound generated names exceed the inherited nominal declaration envelope.", "", bank.Source) });
            }
            var sources = new[] { Decoder(bank, token), Host(bank, token), Documentation(bank, token) };
            long bytes = 0;
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested(); int count = new UTF8Encoding(false, true).GetByteCount(source.Text);
                bytes += count;
                if (count > 1048576 || bytes > 4194304) throw new InvalidIrException(new[] {
                    new IrFinding("ResourceLimit", "Generated register sources exceed frozen byte bounds.", "", bank.Source) });
            }
            return Array.AsReadOnly(sources);
        }
        private static string N(uint value) => value.ToString(CultureInfo.InvariantCulture) + "UL";
        private static string U(string width, uint value) => "global::CSharpHDL.Hw.U<" + width + ">(" + N(value) + ")";
        private static string Read(string name) => "global::CSharpHDL.Hw.Read(" + name + ")";
        private static string Q(string name) => "global::CSharpHDL.Hw.Q(" + name + ")";
        private static string One => "global::CSharpHDL.Logic4.One";
        private static string Zero => "global::CSharpHDL.Logic4.Zero";
        private static string Op(string name, params string[] args) => "global::CSharpHDL.Hw." + name + "(" + string.Join(",", args) + ")";
        private static string Is1(string value) => Op("Is1", value);
        private static string Is0(string value) => Op("Is0", value);
        private static string Bits(uint value) => Convert.ToString(value, 2).PadLeft(32, '0');
        private const string Pending = "__chdl_m17_pending", Reply = "__chdl_m17_reply", ReplyError = "__chdl_m17_error";
        private const string NextData = "__chdl_m17_next_data", NextError = "__chdl_m17_next_error";
        private const string ByteMask = "__chdl_m17_byte_mask";
        // An ordinary partial reference module can expose this private signal
        // through its own declared output when it needs same-edge status flags.
        private const string Fault = "__chdl_m17_error_now";
        private static string Candidate(NativeWordPlan word) => word.BackingName + "_next";
        private static string Address(NativeBankPlan bank, int offset) => Op("Equal", Read(bank.AddressName), U(bank.AddressWidthTypeName, (uint)offset));
        private static void DecodeAddresses(SourceText text, NativeBankPlan bank, List<(int Offset, Action<string> Write)> entries)
        {
            if (bank.BusProfile != NativeRegisterBank.WideBusVersion)
            {
                for (int i = 0; i < entries.Count; i++) entries[i].Write(i == 0 ? "if (" : "else if (");
                return;
            }

            void Emit(int first, int last)
            {
                if (first == last) { entries[first].Write("if ("); return; }
                int differing = entries[first].Offset ^ entries[last].Offset;
                uint bit = 1U << 15;
                while ((differing & bit) == 0) bit >>= 1;
                int split = first + 1;
                while ((entries[split].Offset & bit) == 0) split++;
                var zero = U(bank.AddressWidthTypeName, 0);
                var selected = Op("And", Read(bank.AddressName), U(bank.AddressWidthTypeName, bit));
                text.Line("if (" + Is1(Op("Equal", selected, zero)) + ") {");
                Emit(first, split - 1);
                text.Line("} else {");
                Emit(split, last);
                text.Line("}");
            }

            if (entries.Count > 0) Emit(0, entries.Count - 1);
        }
        private static string Lane(NativeBankPlan bank, int lane)
            => Op("Equal", Op("And", Read(bank.WriteStrobesName), U(bank.StrobesWidthTypeName, 1U << lane)), U(bank.StrobesWidthTypeName, 1U << lane));
        private static string SelectedMask(NativeBankPlan bank, NativeWordPlan word)
            => Op("And", Read(ByteMask), U(bank.DataWidthTypeName, word.WriteMask));
        private static string WithinMaximum(NativeBankPlan bank, NativeWordPlan word)
        {
            string value = Read(Candidate(word));
            string result = Op("Equal", value, U(bank.DataWidthTypeName, word.Maximum));
            for (int bit = 0; bit < 32; bit++)
            {
                if (((word.Maximum >> bit) & 1U) == 0) continue;
                uint mask = unchecked(uint.MaxValue << bit);
                uint before = bit == 31 ? 0 : unchecked(uint.MaxValue << (bit + 1));
                result = Op("Or", result, Op("Equal", Op("And", value, U(bank.DataWidthTypeName, mask)), U(bank.DataWidthTypeName, word.Maximum & before)));
            }
            return result;
        }
        private sealed class SourceText
        {
            private readonly StringBuilder text = new StringBuilder();
            private readonly CancellationToken token;
            private readonly UTF8Encoding utf8 = new UTF8Encoding(false, true);
            private int bytes;
            internal readonly List<NativeGeneratedSpanMap> Maps = new List<NativeGeneratedSpanMap>();
            internal SourceText(CancellationToken token) { this.token = token; }
            internal int Position => text.Length;
            internal void Line(string value)
            {
                token.ThrowIfCancellationRequested();
                int count = utf8.GetByteCount(value);
                if (count + 1 > 1048576 - bytes || value.Length + 1 > 1048576 - text.Length) throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", "Generated source text exceeds its finite cap before appending.", "", null) });
                bytes += count + 1;
                text.Append(value).Append('\n');
            }
            internal void Part(string declaration, Action body)
            { int start = Position; body(); Maps.Add(new NativeGeneratedSpanMap(start, Position - start, declaration, "Decoder")); }
            internal NativeGeneratedSource Complete(NativeBankPlan bank, string role, string path)
            {
                token.ThrowIfCancellationRequested();
                Maps.Add(new NativeGeneratedSpanMap(0, Position, bank.DeclarationKey, role));
                return new NativeGeneratedSource(role, path, text.ToString(), bank.DeclarationKey, Maps);
            }
        }
        private static void Open(SourceText text, NativeBankPlan bank)
        {
            text.Line("// <auto-generated/>");
            if (!string.IsNullOrEmpty(bank.NamespaceName)) text.Line("namespace " + bank.NamespaceName + " {");
            text.Line(bank.TypeDeclaration + " {");
        }
        private static void Close(SourceText text, NativeBankPlan bank)
        { text.Line("}"); if (!string.IsNullOrEmpty(bank.NamespaceName)) text.Line("}"); }
        private static NativeGeneratedSource Decoder(NativeBankPlan bank, CancellationToken token)
        {
            var text = new SourceText(token);
            text.Line("#pragma warning disable CS0649 // Empty declaration handles describe hardware; their CLR values are never executed.");
            Open(text, bank); string bits = "global::CSharpHDL.Bits<" + bank.DataWidthTypeName + ">";
            text.Line("[global::CSharpHDL.Initial(\"0\")] private global::CSharpHDL.Register<global::CSharpHDL.Logic4> " + Pending + ";");
            text.Line("[global::CSharpHDL.Initial(\"0\")] private global::CSharpHDL.Register<global::CSharpHDL.Logic4> " + ReplyError + ";");
            text.Line("[global::CSharpHDL.Initial(\"" + Bits(0) + "\")] private global::CSharpHDL.Register<" + bits + "> " + Reply + ";");
            text.Line("private global::CSharpHDL.Signal<" + bits + "> " + NextData + ";");
            text.Line("private global::CSharpHDL.Signal<" + bits + "> " + ByteMask + ";");
            for (int i = 0; i < 4; i++) text.Line("private global::CSharpHDL.Signal<" + bits + "> __chdl_m17_lane_mask_" + i.ToString(CultureInfo.InvariantCulture) + ";");
            text.Line("private global::CSharpHDL.Signal<global::CSharpHDL.Logic4> " + NextError + ";");
            text.Line("private global::CSharpHDL.Signal<global::CSharpHDL.Logic4> " + Fault + ";");
            for (int i = 0; i < 8; i++) text.Line("private global::CSharpHDL.Signal<" + bits + "> __chdl_id_" + i.ToString(CultureInfo.InvariantCulture) + ";");
            foreach (var word in bank.Words.Where(w => w.Access == NativeRegisterAccess.ReadWrite || w.Access == NativeRegisterAccess.WriteOneToClear))
                text.Part(word.DeclarationKey, () => {
                    text.Line("[global::CSharpHDL.Initial(\"" + Bits(word.Reset) + "\")] private global::CSharpHDL.Register<" + bits + "> " + word.BackingName + ";");
                    text.Line("private global::CSharpHDL.Signal<" + bits + "> " + Candidate(word) + ";");
                });
            text.Line("[global::CSharpHDL.Combinational] private void __chdl_m17_comb() {");
            Drive(text, bank.RequestReadyName, Op("Mux", Read(bank.ResetName), Zero, Op("Not", Q(Pending))));
            Drive(text, bank.ResponseValidName, Op("Mux", Read(bank.ResetName), Zero, Q(Pending)));
            Drive(text, bank.ReadDataName, Q(Reply)); Drive(text, bank.ErrorName, Q(ReplyError));
            Drive(text, NextData, U(bank.DataWidthTypeName, 0)); Drive(text, NextError, One);
            // Private request work has explicit idle defaults. It is consumed
            // only at acceptance; public values and hardware updates stay live.
            for (int i = 0; i < 4; i++) Drive(text, "__chdl_m17_lane_mask_" + i.ToString(CultureInfo.InvariantCulture), U(bank.DataWidthTypeName, 0));
            Drive(text, ByteMask, U(bank.DataWidthTypeName, 0));
            if (bank.SharedContractHashes != null)
                text.Line("// The compiler binds these eight generated placeholders to the concrete instance contract.");
            for (int i = 0; i < 8; i++)
            {
                string index = i.ToString(CultureInfo.InvariantCulture);
                string value = bank.SharedContractHashes == null ? U(bank.DataWidthTypeName, bank.ContractWord(i)) :
                    "global::CSharpHDL.Hw.U<" + bank.DataWidthTypeName + ">(0x" +
                        (NativeBankPlan.ContractWordPlaceholder + (ulong)i).ToString("X16", CultureInfo.InvariantCulture) + "UL)";
                Drive(text, "__chdl_id_" + index, value);
            }
            foreach (var word in bank.Words)
                text.Part(word.DeclarationKey, () => {
                    if (word.Access == NativeRegisterAccess.ReadWrite || word.Access == NativeRegisterAccess.WriteOneToClear)
                    {
                        Drive(text, Candidate(word), Q(word.BackingName)); Drive(text, word.ValueName, Q(word.BackingName));
                    }
                    if (word.Access == NativeRegisterAccess.FifoData)
                    {
                        Drive(text, word.ReadPopName, Zero); Drive(text, word.WritePushName, Zero);
                        Drive(text, word.WriteDataName, "global::CSharpHDL.Hw.To<" + word.FifoWidthTypeName + ">.Slice(" + Read(bank.WriteDataName) + ",7,0)");
                    }
                });
            Drive(text, Fault, Op("And", Op("And", Read(bank.RequestValidName), Read(bank.RequestReadyName)), Read(NextError)));
            // Nested exact predicates avoid a four-state Boolean coercion.
            // This block is last, so process normalization need not duplicate
            // a continuation into the inactive branch.
            text.Line("if (" + Is0(Read(bank.ResetName)) + ") { if (" + Is1(Read(bank.RequestValidName)) + ") { if (" + Is1(Read(bank.RequestReadyName)) + ") {");
            for (int i = 0; i < 4; i++) Drive(text, "__chdl_m17_lane_mask_" + i.ToString(CultureInfo.InvariantCulture),
                Op("Mux", Lane(bank, i), U(bank.DataWidthTypeName, 255U << (i * 8)), U(bank.DataWidthTypeName, 0)));
            Drive(text, ByteMask, Op("Or", Op("Or", Read("__chdl_m17_lane_mask_0"), Read("__chdl_m17_lane_mask_1")),
                Op("Or", Read("__chdl_m17_lane_mask_2"), Read("__chdl_m17_lane_mask_3"))));
            foreach (var word in bank.Words.Where(w => w.Access == NativeRegisterAccess.ReadWrite || w.Access == NativeRegisterAccess.WriteOneToClear))
                text.Part(word.DeclarationKey, () => {
                    string selected = SelectedMask(bank, word);
                    string candidate = word.Access == NativeRegisterAccess.ReadWrite
                        ? Op("Mux", Op("Equal", Read(bank.WriteStrobesName), U(bank.StrobesWidthTypeName, 0)),
                            Q(word.BackingName), Op("And", Op("Or",
                                Op("And", Q(word.BackingName), Op("Not", Read(ByteMask))),
                                Op("And", Read(bank.WriteDataName), Read(ByteMask))), U(bank.DataWidthTypeName, word.WriteMask)))
                        : Op("Or", Op("And", Q(word.BackingName), Op("Not", Op("And", Read(bank.WriteDataName), selected))), Read(word.HardwareSetName));
                    Drive(text, Candidate(word), candidate);
                });
            var requests = new List<(int Offset, Action<string> Write)>();
            for (int i = 0; i < 8; i++)
            {
                int index = i;
                requests.Add((4 * index, prefix => {
                    text.Line(prefix + Is1(Address(bank, 4 * index)) + ") { if (" + Is0(Read(bank.RequestWriteName)) + ") {");
                    Drive(text, NextData, Read("__chdl_id_" + index.ToString(CultureInfo.InvariantCulture))); Drive(text, NextError, Zero); text.Line("} }");
                }));
            }
            foreach (var word in bank.Words)
                requests.Add((word.ByteOffset, prefix => text.Part(word.DeclarationKey, () => {
                    text.Line(prefix + Is1(Address(bank, word.ByteOffset)) + ") {");
                    text.Line("if (" + Is0(Read(bank.RequestWriteName)) + ") {");
                    if (word.Access == NativeRegisterAccess.FifoData)
                    {
                        text.Line("if (" + Is1(Read(word.ReadValidName)) + ") {");
                        Drive(text, NextData, "global::CSharpHDL.Hw.To<" + bank.DataWidthTypeName + ">.ZeroExtend(" + Read(word.ReadDataName) + ")");
                        Drive(text, NextError, Zero); Pulse(text, bank, word.ReadPopName); text.Line("}");
                    }
                    else { Drive(text, NextData, Read(word.ValueName)); Drive(text, NextError, Zero); }
                    text.Line("} else {");
                    if (word.Access == NativeRegisterAccess.ReadWrite)
                    { if (word.Maximum != uint.MaxValue) text.Line("if (" + Is1(WithinMaximum(bank, word)) + ") {"); Drive(text, NextError, Zero); if (word.Maximum != uint.MaxValue) text.Line("}"); }
                    else if (word.Access == NativeRegisterAccess.WriteOneToClear) Drive(text, NextError, Zero);
                    else if (word.Access == NativeRegisterAccess.FifoData)
                    { text.Line("if (" + Is0(Lane(bank, 0)) + ") {"); Drive(text, NextError, Zero); text.Line("} else { if (" + Is1(Read(word.WriteReadyName)) + ") {"); Drive(text, NextError, Zero); Pulse(text, bank, word.WritePushName); text.Line("} }"); }
                    text.Line("} }");
                })));
            DecodeAddresses(text, bank, requests);
            text.Line("} } }"); text.Line("}");
            text.Line("[global::CSharpHDL.Clocked(nameof(" + bank.ClockName + "))] private void __chdl_m17_seq() {");
            text.Line("if (" + Is1(Read(bank.ResetName)) + ") {");
            Next(text, Pending, Zero); Next(text, ReplyError, Zero); Next(text, Reply, U(bank.DataWidthTypeName, 0));
            foreach (var word in bank.Words.Where(w => w.Access == NativeRegisterAccess.ReadWrite || w.Access == NativeRegisterAccess.WriteOneToClear))
                text.Part(word.DeclarationKey, () => Next(text, word.BackingName, U(bank.DataWidthTypeName, word.Reset)));
            text.Line("} else {");
            foreach (var word in bank.Words.Where(w => w.Access == NativeRegisterAccess.WriteOneToClear))
                text.Part(word.DeclarationKey, () => Next(text, word.BackingName, Op("Or", Q(word.BackingName), Read(word.HardwareSetName))));
            text.Line("if (" + Is1(Q(Pending)) + ") { if (" + Is1(Read(bank.ResponseReadyName)) + ") {");
            Next(text, Pending, Zero); text.Line("} } else { if (" + Is1(Read(bank.RequestValidName)) + ") {");
            Next(text, Pending, One); Next(text, Reply, Read(NextData)); Next(text, ReplyError, Read(NextError));
            text.Line("if (" + Is1(Read(bank.RequestWriteName)) + ") { if (" + Is0(Read(NextError)) + ") {");
            var writes = new List<(int Offset, Action<string> Write)>();
            foreach (var word in bank.Words.Where(w => w.Access == NativeRegisterAccess.ReadWrite || w.Access == NativeRegisterAccess.WriteOneToClear))
                writes.Add((word.ByteOffset, prefix => text.Part(word.DeclarationKey, () => {
                    text.Line(prefix + Is1(Address(bank, word.ByteOffset)) + ") {");
                    Next(text, word.BackingName, Read(Candidate(word)));
                    text.Line("}");
                })));
            DecodeAddresses(text, bank, writes);
            text.Line("} } } } }"); text.Line("}"); Close(text, bank);
            text.Line("#pragma warning restore CS0649");
            return text.Complete(bank, "Decoder", bank.DecoderPath);
        }
        private static void Pulse(SourceText text, NativeBankPlan bank, string target)
        {
            text.Line("if (" + Is0(Read(bank.ResetName)) + ") { if (" + Is1(Read(bank.RequestValidName)) + ") { if (" + Is1(Read(bank.RequestReadyName)) + ") {");
            Drive(text, target, One); text.Line("} } }");
        }
        private static void Drive(SourceText text, string target, string value) => text.Line("global::CSharpHDL.Hw.Drive(" + target + "," + value + ");");
        private static void Next(SourceText text, string target, string value) => text.Line("global::CSharpHDL.Hw.Next(" + target + "," + value + ");");
    }
}
