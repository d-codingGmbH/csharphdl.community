using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace CSharpHDL.Model
{
    internal static class NativeCanonical
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static XAttribute A(string name, object value) => value == null ? null : new XAttribute(name, Convert.ToString(value, CultureInfo.InvariantCulture));
        private static XElement Source(string name, IrSource s) => s == null ? null : new XElement(name, A("path", s.Path), A("hash", s.Hash), A("start", s.Start), A("length", s.Length), A("declaration", s.Declaration));
        private static XElement Refs(string group, string item, IEnumerable<string> ids) => new XElement(group, ids.Select(id => new XElement(item, A("ref", id))));
        private static XElement Row(string name, IrElement row, string origin, params object[] content)
            => new XElement(name, A("id", row.Id), A("instance", row.Instance), A("key", row.Key), A("originId", origin), content.OfType<XAttribute>(), Source("source", row.Source), content.Where(c => c != null && !(c is XAttribute)));

        internal static XElement Configuration(StructuredConfiguration scalar, MemoryModelMetadata memory, NativeModelMetadata registers)
        {
            if (scalar == null || memory == null || registers == null) throw new InvalidIrException(new[] { new IrFinding("MissingMetadata", "M17 requires scalar, memory and register configuration together.", "", null) });
            return new XElement("m17Configuration", StructuredCanonical.Configuration(scalar, NativeModelMetadata.ConfigurationVersion), MemoryCanonical.Write(memory), Write(registers));
        }

        internal static XElement Write(NativeModelMetadata metadata, CancellationToken token = default(CancellationToken))
        {
            token.ThrowIfCancellationRequested(); var l = metadata.Limits; long copy = metadata.WorkCount;
            string Payload(string text, long maximum)
            {
                token.ThrowIfCancellationRequested(); int bytes = Utf8.GetByteCount(text);
                long encoded = checked(((long)bytes + 2) / 3 * 4);
                if (bytes > maximum || bytes + encoded > l.MaxDecodedWork - copy) Limit("Generated payload encoding exceeds the composed M17 work cap.");
                copy += bytes + encoded;
                return Convert.ToBase64String(Utf8.GetBytes(text));
            }
            IEnumerable<T> Each<T>(IEnumerable<T> items) { foreach (var item in items) { token.ThrowIfCancellationRequested(); yield return item; } }
            var wideBanks = new HashSet<string>(metadata.Banks.Where(b => b.BusProfile == NativeRegisterBank.WideBusVersion).Select(b => b.Id), StringComparer.Ordinal);
            return new XElement("registers", A("version", NativeModelMetadata.RegistersVersion),
                new XElement("limits", A("maxCatalogItems", l.MaxCatalogItems), A("maxProducerWork", l.MaxProducerWork), A("maxDecodedWork", l.MaxDecodedWork), A("maxTextCharacters", l.MaxTextCharacters), A("maxBanks", l.MaxBanks), A("maxWordsPerBank", l.MaxWordsPerBank), A("maxArtifacts", l.MaxArtifacts), A("maxGeneratedFileBytes", l.MaxGeneratedFileBytes), A("maxGeneratedTotalBytes", l.MaxGeneratedTotalBytes), A("maxSourceFiles", l.MaxSourceFiles), A("maxSourceFileBytes", l.MaxSourceFileBytes), A("maxSourceCatalogCharacters", l.MaxSourceCatalogCharacters)),
                new XElement("banks", Each(metadata.Banks).OrderBy(b => b.Id, StringComparer.Ordinal).Select(b => Row("bank", b, b.OriginId,
                    A("busProfile", b.BusProfile), A("clock", b.ClockId), A("reset", b.ResetId), A("contract", b.ContractId),
                    new XElement("bus", A("requestValid", b.RequestValidId), A("requestReady", b.RequestReadyId), A("requestWrite", b.RequestWriteId), A("address", b.AddressId), A("writeData", b.WriteDataId), A("writeStrobes", b.WriteStrobesId), A("responseValid", b.ResponseValidId), A("responseReady", b.ResponseReadyId), A("readData", b.ReadDataId), A("error", b.ErrorId)), Refs("wordRefs", "word", b.WordIds), Refs("artifactRefs", "artifact", b.ArtifactIds)))),
                new XElement("words", Each(metadata.Words).OrderBy(w => w.Id, StringComparer.Ordinal).Select(w => Row("word", w, w.OriginId,
                    A("bank", w.BankId), A("byteOffset", w.ByteOffset), A("width", w.Width), A("access", w.Access), A("resetBits", w.ResetBits), A("writeMask", w.WriteMask), A("maximum", w.Maximum), A("value", w.ValueId), A("backing", w.BackingStorageId), A("hardwareSet", w.HardwareSetId), A("contractIndex", w.ContractWordIndex),
                    w.Fifo == null ? null : new XElement("fifo", A("readData", w.ReadDataId), A("readValid", w.ReadValidId), A("readPop", w.ReadPopId), A("writeReady", w.WriteReadyId), A("writePush", w.WritePushId), A("writeData", w.WriteDataId))))),
                new XElement("artifacts", Each(metadata.Artifacts).OrderBy(a => a.Id, StringComparer.Ordinal).Select(a => Row("artifact", a, a.OriginId,
                    A("role", a.Role), A("path", a.RelativePath), A("sha256", a.Sha256), A("bytes", a.Utf8ByteLength),
                    new XElement("content", A("encoding", "utf8-base64"), Payload(a.Utf8Content, l.MaxGeneratedFileBytes)),
                    Refs("declarations", "declaration", a.DeclarationKeys), new XElement("spans", a.Spans.Select(s => new XElement("span", A("element", s.ElementId), A("declaration", s.DeclarationKey), A("role", s.Role), Source("declarationSource", s.DeclarationSource), Source("generatedSource", s.GeneratedSource))))))),
                new XElement("contracts", Each(metadata.Contracts).OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => Row("contract", c, c.OriginId,
                    A("bank", c.BankId), A("sha256", c.Sha256), A("firstOffset", c.FirstOffset), A("wordBits", c.WordBits), A("encoding", NativeRegisterContract.WordEncoding),
                    new XElement("projection", A("version", wideBanks.Contains(c.BankId) ? NativeRegisterContract.WideProjectionVersion : NativeRegisterContract.ProjectionVersion),
                        A("encoding", "utf8-base64"), Payload(c.CanonicalProjectionJson, l.MaxTextCharacters)), Refs("wordRefs", "word", c.WordIds)))));
        }

        // Select schema4 before allocating XDocument. An altered/unsupported
        // tuple does not receive M17's larger cap or its new group dispatch.
        internal static bool Preflight(string text, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using (var input = new System.IO.StringReader(text))
            using (var r = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 67108864 }))
            {
                r.MoveToContent(); var p = IrProfile.M17;
                if (r.Name != "model" || r.GetAttribute("profile") != p.Id || r.GetAttribute("semantics") != p.Semantics || r.GetAttribute("contract") != p.ContractHash || r.GetAttribute("native") != p.NativeRules) return false;
                int schema; if (!int.TryParse(r.GetAttribute("schema"), NumberStyles.Integer, CultureInfo.InvariantCulture, out schema) || schema != 4) return false;
                if (r.GetAttribute("schema") != "4") throw new FormatException("Noncanonical M17 schema number.");
                if (text.Length > 67108864) Limit("M17 canonical text exceeds its frozen cap.");
                long items = 1, chars = 0, files = 0, executable = 0; string group = null;
                while (r.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (r.Depth > 272) Limit("M17 canonical nesting exceeds its finite cap.");
                    if (r.NodeType == XmlNodeType.Element)
                    {
                        if (++items > 1000000) Limit("M17 XML record count exceeds the preallocation cap.");
                        if (r.Depth == 1) group = r.Name;
                        if (group == "files" && r.Depth == 2 && r.Name == "file")
                        { if (++files > NativeLimits.MaximumSourceFiles) Limit("M17 source count exceeds its absolute cap before DOM allocation."); executable++; }
                        else if (r.Depth == 2 && (group == "instances" && r.Name == "instance" || group == "storage" && r.Name == "storage" || group == "expressions" && r.Name == "expression" || group == "processes" && r.Name == "process" || group == "connections" && r.Name == "connection") || group == "processes" && (r.Name == "local" || r.Name == "statement")) executable++;
                        if (executable > 100000) Limit("M17 executable count exceeds its frozen cap before DOM allocation.");
                        if (r.MoveToFirstAttribute()) { do { chars += r.Value.Length; if (chars > 67108864) Limit("M17 XML text exceeds the preallocation cap."); } while (r.MoveToNextAttribute()); r.MoveToElement(); }
                    }
                    else if (r.NodeType == XmlNodeType.Text || r.NodeType == XmlNodeType.CDATA)
                    { chars += r.Value.Length; if (chars > 67108864) Limit("M17 XML text exceeds the preallocation cap."); }
                }
                return true;
            }
        }

        // The XML scan above limits DOM allocation. This second, allocation-free
        // pass applies declared schema4 limits before any core ToArray/IR copies.
        internal static void PreflightCore(XElement root, NativeLimits registers, int canonicalCharacters, CancellationToken token)
        {
            var c = root.Element("configuration");
            Shape(c, "configuration", "version root schema profile semantics contract native", "limits closedArguments bindings evaluations metadata");
            if (S(c, "version") != NativeModelMetadata.ConfigurationVersion) throw new FormatException("Unknown M17 configuration version.");
            var p = new IrProfile(N(c, "schema"), S(c, "profile"), S(c, "semantics"), S(c, "contract"), S(c, "native"));
            if (!IrProfile.IsM17(p)) throw new InvalidIrException(new[] { new IrFinding("InvalidConfiguration", "M17 configuration must retain the exact selected profile tuple.", S(root, "id"), null) });
            var e = c.Element("limits");
            Shape(e, "limits", "maxWidth maxInstances maxHierarchyDepth maxArrayLength maxExpansionWork maxElements maxDepth maxCanonicalCharacters maxRuntimeWork maxStoredBits", "");
            var l = new StructuredLimits(N(e, "maxWidth"), N(e, "maxInstances"), N(e, "maxHierarchyDepth"), N(e, "maxArrayLength"), N(e, "maxExpansionWork"), N(e, "maxElements"), N(e, "maxDepth"), N(e, "maxCanonicalCharacters"), L(e, "maxRuntimeWork"), L(e, "maxStoredBits"));
            bool largeMemory = (string)root.Element("memories")?.Attribute("version") == MemoryModelMetadata.LargeMemoriesVersion;
            long storedBitsCap = largeMemory ? MemoryLimits.MaximumNativeStoredBits : MemoryLimits.MaximumBits;
            if (!(l.MaxWidth > 0 && l.MaxWidth <= 1048576 && l.HasM17HierarchyBounds && l.MaxExpansionWork > 0 && l.MaxExpansionWork <= 1000000 && l.MaxElements > 0 && l.MaxElements <= 100000 && l.MaxDepth > 0 && l.MaxDepth <= 128 && l.MaxCanonicalCharacters > 0 && l.MaxCanonicalCharacters <= 67108864 && l.MaxRuntimeWork > 0 && l.MaxRuntimeWork <= 1000000000 && l.MaxStoredBits > 0 && l.MaxStoredBits <= storedBitsCap))
                throw new InvalidIrException(new[] { new IrFinding("InvalidConfiguration", "M17 scalar limits exceed the supported model bounds.", S(root, "id"), null) });
            if (canonicalCharacters > l.MaxCanonicalCharacters) Limit("M17 canonical input exceeds its selected cap before core copies.");
            long files = 0, sourceCharacters = 0, executable = 0, instances = 0, nodes = 0;
            foreach (var group in root.Elements())
            {
                token.ThrowIfCancellationRequested();
                bool core = group.Name == "files" || group.Name == "instances" || group.Name == "storage" || group.Name == "expressions" || group.Name == "processes" || group.Name == "connections";
                foreach (var node in group.DescendantsAndSelf())
                {
                    token.ThrowIfCancellationRequested();
                    // Includes every argument/reference/wrapper, without making
                    // buffers merely to discover an oversized nested inventory.
                    if (++nodes >= 1000000) Limit("M17 XML record count exceeds the pre-copy cap.");
                    if (!core || node == group) continue;
                    if (group.Name == "files" && node.Parent == group && node.Name == "file")
                    {
                        files++; executable++; int length = N(node, "length"); sourceCharacters += length;
                        if (files > registers.MaxSourceFiles || length > registers.MaxSourceFileBytes || sourceCharacters > registers.MaxSourceCatalogCharacters) Limit("M17 source inventory exceeds selected limits before copying.");
                    }
                    else if (node.Parent == group && (group.Name == "instances" && node.Name == "instance" || group.Name == "storage" && node.Name == "storage" || group.Name == "expressions" && node.Name == "expression" || group.Name == "processes" && node.Name == "process" || group.Name == "connections" && node.Name == "connection"))
                    {
                        executable++;
                        if (node.Name == "instance" && ++instances > l.MaxInstances) Limit("M17 instance inventory exceeds its selected cap before copying.");
                    }
                    else if (group.Name == "processes" && (node.Name == "local" || node.Name == "statement"))
                    {
                        executable++;
                        if (node.Name == "statement")
                        {
                            int depth = 0;
                            for (var parent = node.Parent; parent != group; parent = parent.Parent)
                            { token.ThrowIfCancellationRequested(); if (parent.Name == "statement" && ++depth > l.MaxDepth) Limit("M17 statement nesting exceeds its selected cap before copying."); }
                        }
                    }
                    if (executable > l.MaxElements) Limit("M17 executable inventory exceeds its selected cap before copying.");
                }
            }
        }

        internal static NativeModelMetadata Read(XElement root, CancellationToken token)
        {
            var g = root.Element("registers"); Shape(g, "registers", "version", "limits banks words artifacts contracts");
            if (S(g, "version") != NativeModelMetadata.RegistersVersion) throw new FormatException("Unknown register catalog version.");
            var l = ReadLimits(root);
            long work = 0, generated = 0, items = 0;
            foreach (var n in g.DescendantsAndSelf())
            { token.ThrowIfCancellationRequested(); items++; foreach (var a in n.Attributes()) work += a.Value.Length; foreach (var t in n.Nodes().OfType<XText>()) work += t.Value.Length; if (items > Math.Min(1000000, l.MaxCatalogItems) || work > Math.Min(67108864, l.MaxDecodedWork)) Limit("Register XML exceeds effective record/text bounds before copying."); }
            string Payload(XElement node, bool artifact, string projectionVersion = null)
            {
                if (node == null || node.Elements().Any() || node.Nodes().Count() != 1 || node.FirstNode.GetType() != typeof(XText)) throw new FormatException("Invalid payload content.");
                Shape(new XElement(node.Name, node.Attributes()), node.Name.ToString(), artifact ? "encoding" : "version encoding", "");
                if (S(node, "encoding") != "utf8-base64" || !artifact && S(node, "version") != projectionVersion) throw new FormatException("Unsupported generated payload encoding/version.");
                string encoded = node.Value; long maximum = artifact ? Math.Min(1048576, l.MaxGeneratedFileBytes) : Math.Min(67108864, l.MaxTextCharacters);
                if (encoded.Length % 4 != 0 || encoded.Length > ((maximum + 2) / 3) * 4 || encoded.Any(char.IsWhiteSpace)) throw new FormatException("Noncanonical or oversized payload.");
                long reserve = (long)encoded.Length / 4 * 3;
                if (reserve > Math.Min(67108864, l.MaxDecodedWork) - work) Limit("Generated payload decoding exceeds composed work.");
                work += reserve;
                var bytes = Convert.FromBase64String(encoded); if (bytes.Length > maximum || Convert.ToBase64String(bytes) != encoded) throw new FormatException("Noncanonical payload.");
                if (artifact) { generated += bytes.Length; if (generated > Math.Min(NativeLimits.MaximumGeneratedRegisterBytes, l.MaxGeneratedTotalBytes)) Limit("Generated source aggregate exceeds its cap."); }
                if (bytes.Length > Math.Min(67108864, l.MaxDecodedWork) - work) Limit("Decoded source text exceeds composed work."); work += bytes.Length;
                return Utf8.GetString(bytes);
            }
            IEnumerable<XElement> Rows(string group, string row) => Group(g, group, row, token);
            var banks = Rows("banks", "bank").Select(b =>
            {
                Common(b, "bank", "busProfile clock reset contract", "bus wordRefs artifactRefs"); var bus = b.Element("bus");
                Shape(bus, "bus", "requestValid requestReady requestWrite address writeData writeStrobes responseValid responseReady readData error", "");
                return new NativeRegisterBank(S(b, "instance"), S(b, "key"), ReadSource(b.Element("source")), S(b, "busProfile"), S(b, "clock"), S(b, "reset"), new NativeBusEndpoints(S(bus, "requestValid"), S(bus, "requestReady"), S(bus, "requestWrite"), S(bus, "address"), S(bus, "writeData"), S(bus, "writeStrobes"), S(bus, "responseValid"), S(bus, "responseReady"), S(bus, "readData"), S(bus, "error")), ReadRefs(b, "wordRefs", "word", token), ReadRefs(b, "artifactRefs", "artifact", token), S(b, "contract"), S(b, "originId"), S(b, "id"));
            });
            var words = Rows("words", "word").Select(w =>
            {
                Common(w, "word", "bank byteOffset width access resetBits writeMask maximum value? backing? hardwareSet? contractIndex?", "fifo?");
                var f = w.Element("fifo"); NativeFifoEndpoints fifo = null;
                if (f != null) { Shape(f, "fifo", "readData readValid readPop writeReady writePush writeData", ""); fifo = new NativeFifoEndpoints(S(f, "readData"), S(f, "readValid"), S(f, "readPop"), S(f, "writeReady"), S(f, "writePush"), S(f, "writeData")); }
                var access = (NativeRegisterAccess)Enum.Parse(typeof(NativeRegisterAccess), S(w, "access"), false); if (!Enum.IsDefined(typeof(NativeRegisterAccess), access) || access.ToString() != S(w, "access")) throw new FormatException("Invalid register access.");
                return new NativeRegisterWord(S(w, "instance"), S(w, "key"), ReadSource(w.Element("source")), S(w, "bank"), N(w, "byteOffset"), N(w, "width"), access, S(w, "resetBits"), U(w, "writeMask"), U(w, "maximum"), O(w, "value"), O(w, "backing"), O(w, "hardwareSet"), fifo, O(w, "contractIndex") == null ? (int?)null : N(w, "contractIndex"), S(w, "originId"), S(w, "id"));
            });
            var artifacts = Rows("artifacts", "artifact").Select(a =>
            {
                Common(a, "artifact", "role path sha256 bytes", "content declarations spans"); var content = Payload(a.Element("content"), true);
                if (Utf8.GetByteCount(content) != N(a, "bytes")) throw new FormatException("Artifact byte count differs.");
                var spans = Group(a, "spans", "span", token).Select(s => { Shape(s, "span", "element declaration role", "declarationSource generatedSource"); return new NativeGeneratedSpanAssociation(S(s, "element"), S(s, "declaration"), ReadSource(s.Element("declarationSource")), ReadSource(s.Element("generatedSource")), S(s, "role")); });
                return new NativeGeneratedArtifact(S(a, "instance"), S(a, "key"), ReadSource(a.Element("source")), S(a, "role"), S(a, "path"), content, S(a, "sha256"), ReadRefs(a, "declarations", "declaration", token), spans, S(a, "originId"), S(a, "id"));
            });
            var wideBanks = new HashSet<string>(Rows("banks", "bank").Where(b =>
                S(b, "busProfile") == NativeRegisterBank.WideBusVersion).Select(b => S(b, "id")), StringComparer.Ordinal);
            var contracts = Rows("contracts", "contract").Select(c =>
            {
                Common(c, "contract", "bank sha256 firstOffset wordBits encoding", "projection wordRefs"); if (S(c, "encoding") != NativeRegisterContract.WordEncoding) throw new FormatException("Unknown contract word encoding.");
                string bank = S(c, "bank");
                string version = wideBanks.Contains(bank) ? NativeRegisterContract.WideProjectionVersion : NativeRegisterContract.ProjectionVersion;
                return new NativeRegisterContract(S(c, "instance"), S(c, "key"), ReadSource(c.Element("source")), bank, Payload(c.Element("projection"), false, version), S(c, "sha256"), ReadRefs(c, "wordRefs", "word", token), N(c, "firstOffset"), N(c, "wordBits"), S(c, "originId"), S(c, "id"));
            });
            return new NativeModelMetadata(banks, words, artifacts, contracts, l, token);
        }
        internal static NativeLimits ReadLimits(XElement root)
        {
            var g = root.Element("registers"); if (g == null) throw new FormatException("Missing register catalog.");
            var e = g.Element("limits"); Shape(e, "limits", "maxCatalogItems maxProducerWork maxDecodedWork maxTextCharacters maxBanks maxWordsPerBank maxArtifacts maxGeneratedFileBytes maxGeneratedTotalBytes maxSourceFiles maxSourceFileBytes maxSourceCatalogCharacters", "");
            var l = new NativeLimits(N(e, "maxCatalogItems"), N(e, "maxProducerWork"), L(e, "maxDecodedWork"), L(e, "maxTextCharacters"), N(e, "maxBanks"), N(e, "maxWordsPerBank"), N(e, "maxArtifacts"), N(e, "maxGeneratedFileBytes"), L(e, "maxGeneratedTotalBytes"), N(e, "maxSourceFiles"), N(e, "maxSourceFileBytes"), L(e, "maxSourceCatalogCharacters"));
            bool wideRegisterMap = root.Element("registers")?.Element("banks")?.Elements("bank").Any(b =>
                (string)b.Attribute("busProfile") == NativeRegisterBank.WideBusVersion) == true;
            if (!NativeVerifier.ValidLimits(l, wideRegisterMap)) throw new InvalidIrException(new[] { new IrFinding("InvalidConfiguration", "Register limits may only reduce the frozen M17 caps.", "", null) });
            return l;
        }
        private static IEnumerable<XElement> Group(XElement parent, string name, string row, CancellationToken token)
        { var g = parent.Element(name); if (g == null || g.HasAttributes || g.Elements().Any(e => e.Name != row) || g.Nodes().Any(n => !(n is XElement) && !(n is XText t && string.IsNullOrWhiteSpace(t.Value)))) throw new FormatException("Invalid register group."); foreach (var e in g.Elements()) { token.ThrowIfCancellationRequested(); yield return e; } }
        private static IEnumerable<string> ReadRefs(XElement p, string group, string row, CancellationToken token)
        { foreach (var e in Group(p, group, row, token)) { Shape(e, row, "ref", ""); yield return S(e, "ref"); } }
        private static void Shape(XElement e, string n, string a, string c) => StructuredCanonical.Shape(e, n, a, c);
        private static void Common(XElement e, string n, string a, string c) => Shape(e, n, "id instance key originId " + a, "source " + c);
        private static IrSource ReadSource(XElement e) { if (e == null) throw new FormatException("Missing source."); Shape(e, e.Name.ToString(), "path hash start length declaration", ""); return new IrSource(S(e, "path"), S(e, "hash"), N(e, "start"), N(e, "length"), S(e, "declaration")); }
        private static string S(XElement e, string n) => (string)e.Attribute(n) ?? throw new FormatException("Missing register field.");
        private static string O(XElement e, string n) => (string)e.Attribute(n);
        private static long L(XElement e, string n) { string s = S(e, n); long v = long.Parse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture); if (v.ToString(CultureInfo.InvariantCulture) != s) throw new FormatException("Noncanonical integer."); return v; }
        private static int N(XElement e, string n) => checked((int)L(e, n));
        private static uint U(XElement e, string n) => checked((uint)L(e, n));
        private static void Limit(string m) { throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", m, "", null) }); }
    }
}
