using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace CSharpHDL.Model
{
    // Schema 3 alone owns these groups. Parsing never grants execution authority.
    internal static class MemoryCanonical
    {
        private static readonly MemoryLimits HardLimits = MemoryLimits.Expanded;
        private static XAttribute A(string name, object value) => value == null ? null : new XAttribute(name, Convert.ToString(value, CultureInfo.InvariantCulture));
        private static XElement Source(IrSource s) => s == null ? null : new XElement("source", A("path", s.Path), A("hash", s.Hash), A("start", s.Start), A("length", s.Length), A("declaration", s.Declaration));
        private static XElement Refs(string name, IEnumerable<string> refs) => new XElement(name, refs.Select(id => new XElement("binding", A("ref", id))));
        private static XElement Row(string name, IrElement element, string originId, params object[] content)
            => new XElement(name, A("id", element.Id), A("instance", element.Instance), A("key", element.Key), A("originId", originId), content.OfType<XAttribute>(), Source(element.Source), content.Where(c => c != null && !(c is XAttribute)));

        internal static XElement Configuration(StructuredConfiguration scalar, MemoryModelMetadata memory)
        {
            if (memory == null) throw new InvalidIrException(new[] { new IrFinding("MissingMetadata", "M16 memory configuration is required.", "", null) });
            // There is no serialized self hash. Every scalar configuration fact,
            // memory/depth/image/FIFO row, source and effective limit is bound.
            return new XElement("m16Configuration", StructuredCanonical.Configuration(scalar, MemoryModelMetadata.ConfigurationVersion), Write(memory));
        }

        internal static IEnumerable<XElement> Write(MemoryModelMetadata metadata, CancellationToken token = default(CancellationToken))
        {
            token.ThrowIfCancellationRequested();
            var l = metadata.Limits;
            yield return new XElement("memories", A("version", l.UsesLargeNativeAggregate ? MemoryModelMetadata.LargeMemoriesVersion : MemoryModelMetadata.MemoriesVersion),
                new XElement("limits", A("maxWordWidth", l.MaxWordWidth), A("maxMemoryDepth", l.MaxMemoryDepth), A("maxFifoDepth", l.MaxFifoDepth), A("maxMemories", l.MaxMemories), A("maxPorts", l.MaxPorts), A("maxWordSlots", l.MaxWordSlots), A("maxMemoryBits", l.MaxMemoryBits), A("maxImageWords", l.MaxImageWords), A("maxImageBits", l.MaxImageBits), A("maxCatalogItems", l.MaxCatalogItems), A("maxProducerWork", l.MaxProducerWork), A("maxDecodedWork", l.MaxDecodedWork), A("maxTextCharacters", l.MaxTextCharacters)),
                new XElement("depthBindings", Each(metadata.DepthBindings, token).OrderBy(b => b.Id, StringComparer.Ordinal).Select(b => Row("depthBinding", b, b.OriginId, A("depth", b.Depth), A("argument", b.ArgumentDeclaration), Refs("dependencies", Each(b.Dependencies, token))))),
                new XElement("declarations", Each(metadata.Memories, token).OrderBy(m => m.Id, StringComparer.Ordinal).Select(m => Row("memory", m, m.OriginId, A("kind", m.Kind), A("wordTypeId", m.WordTypeId), A("depth", m.Depth), A("depthBinding", m.DepthBindingId), A("image", m.ImageId), A("readPort", m.ReadPortId), A("writePort", m.WritePortId)))),
                new XElement("readPorts", Each(metadata.ReadPorts, token).OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => Row("readPort", p, p.OriginId, A("memory", p.MemoryId), A("clock", p.ClockId), A("reset", p.ResetId), A("enable", p.EnableId), A("address", p.AddressId), A("resultRegister", p.ResultRegisterId), A("latency", p.LatencyCycles), A("collision", p.CollisionMode)))),
                new XElement("writePorts", Each(metadata.WritePorts, token).OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => Row("writePort", p, p.OriginId, A("memory", p.MemoryId), A("clock", p.ClockId), A("reset", p.ResetId), A("enable", p.EnableId), A("address", p.AddressId), A("data", p.DataId)))),
                new XElement("images", Each(metadata.Images, token).OrderBy(i => i.Id, StringComparer.Ordinal).Select(i => Row("image", i, i.OriginId,
                    A("memory", i.MemoryId), A("policy", i.Policy), A("encoding", i.Encoding), WriteImage(i, token)))));
            yield return new XElement("fifoContracts", A("version", MemoryModelMetadata.FifoContractsVersion), Each(metadata.FifoContracts, token).OrderBy(f => f.Id, StringComparer.Ordinal).Select(f => Row("fifo", f, f.OriginId,
                A("owner", f.InstanceId), A("memory", f.MemoryId), A("inputStream", f.InputStreamId), A("outputStream", f.OutputStreamId), A("reset", f.ResetId), A("flush", f.FlushId), A("abort", f.AbortId), A("capacity", f.Capacity), A("latency", f.LatencyCycles), A("ii", f.InitiationInterval), A("domainGuard", f.DomainGuard))));
        }

        private static IEnumerable<T> Each<T>(IEnumerable<T> values, CancellationToken token)
        { foreach (var value in values) { token.ThrowIfCancellationRequested(); yield return value; } }

        private static IEnumerable<XElement> WriteImage(MemoryImage image, CancellationToken token)
        {
            if (image.Pages.Count != 0)
            {
                yield return new XElement("pages", Each(image.Pages, token).Select(page => new XElement("page", A("text", page.Text), Source(page.Source))));
                yield break;
            }
            yield return new XElement("words", Each(image.ImageWords, token).Select(w => new XElement("word", A("bits", w))));
            yield return new XElement("wordUses", Each(image.WordUseSources, token).Select(Source));
            yield return Refs("bindings", Each(image.ConstantBindingIds, token));
        }

        // Run before XDocument allocation. Old profile decoding is untouched;
        // only an exact M16 header selects the additional scan and limits.
        internal static void Preflight(string text, CancellationToken token)
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 16777216 };
            using (var input = new System.IO.StringReader(text))
            using (var reader = XmlReader.Create(input, settings))
            {
                reader.MoveToContent(); var profile = IrProfile.M16;
                if (reader.Name != "model" || reader.GetAttribute("profile") != profile.Id || reader.GetAttribute("semantics") != profile.Semantics || reader.GetAttribute("contract") != profile.ContractHash || reader.GetAttribute("native") != profile.NativeRules) return;
                int schema;
                if (!int.TryParse(reader.GetAttribute("schema"), NumberStyles.Integer, CultureInfo.InvariantCulture, out schema) || schema != profile.Schema) return;
                if (reader.GetAttribute("schema") != profile.Schema.ToString(CultureInfo.InvariantCulture)) throw new FormatException("Noncanonical M16 schema number.");
                var budget = new DecodeBudget(HardLimits, token); int groupDepth = -1; long words = 0, bits = 0;
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    // A valid scalar statement path uses at most two XML nodes
                    // per level plus fixed wrappers; memory rows are shallower.
                    if (reader.Depth > 272) Limit("M16 canonical nesting exceeds the finite scalar/metadata depth.");
                    if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1 && (reader.Name == "memories" || reader.Name == "fifoContracts")) groupDepth = reader.Depth;
                    if (groupDepth < 0) continue;
                    if (reader.NodeType == XmlNodeType.Element)
                    {
                        budget.Item();
                        if (reader.MoveToFirstAttribute())
                        {
                            do { budget.Text(reader.Value); } while (reader.MoveToNextAttribute());
                            reader.MoveToElement();
                        }
                        if (reader.Name == "word")
                        {
                            var value = reader.GetAttribute("bits");
                            if (value != null)
                            {
                                if (value.Length > HardLimits.MaxWordWidth || ++words > HardLimits.MaxImageWords || (bits += value.Length) > HardLimits.MaxImageBits) Limit("M16 image words exceed the absolute decode budget.");
                            }
                        }
                        if (reader.IsEmptyElement && reader.Depth == groupDepth) groupDepth = -1;
                    }
                    else if (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.CDATA || reader.NodeType == XmlNodeType.Whitespace || reader.NodeType == XmlNodeType.SignificantWhitespace) budget.Text(reader.Value);
                    else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == groupDepth) groupDepth = -1;
                }
            }
        }

        internal static MemoryModelMetadata Read(XElement root, StructuredModelMetadata scalar, CancellationToken token)
            => Read(root, scalar, token, null);
        internal static MemoryModelMetadata Read(XElement root, StructuredModelMetadata scalar, CancellationToken token, NativeLimits m17Limits)
        {
            var memories = root.Element("memories"); Shape(memories, "memories", "version", "limits depthBindings declarations readPorts writePorts images");
            bool large = m17Limits != null && S(memories, "version") == MemoryModelMetadata.LargeMemoriesVersion;
            Version(memories, large ? MemoryModelMetadata.LargeMemoriesVersion : MemoryModelMetadata.MemoriesVersion);
            var fifos = root.Element("fifoContracts"); Shape(fifos, "fifoContracts", "version", "fifo*"); Version(fifos, MemoryModelMetadata.FifoContractsVersion);
            var limits = ReadLimits(memories.Element("limits"));
            if (large != limits.UsesLargeNativeAggregate)
                throw new InvalidIrException(new[] { new IrFinding("InvalidConfiguration", "Memory catalog version does not match the aggregate limits.", "", null) });
            Scan(root, scalar, limits, token, m17Limits, large);
            IEnumerable<XElement> Rows(XElement parent, string group, string item) { foreach (var e in Group(parent, group, item)) { token.ThrowIfCancellationRequested(); yield return e; } }
            IEnumerable<string> ReadRefs(XElement parent, string group) { foreach (var e in Rows(parent, group, "binding")) { Shape(e, "binding", "ref", ""); yield return S(e, "ref"); } }
            IEnumerable<string> Words(XElement image) { foreach (var e in Rows(image, "words", "word")) { Shape(e, "word", "bits", ""); yield return S(e, "bits"); } }
            IEnumerable<IrSource> Uses(XElement image) { foreach (var e in Rows(image, "wordUses", "source")) yield return ReadSourceNode(e); }
            var depthBindings = Rows(memories, "depthBindings", "depthBinding").Select(b =>
            {
                Common(b, "depthBinding", "depth argument", "dependencies");
                return m17Limits == null ? new MemoryDepthBinding(S(b, "instance"), S(b, "key"), ReadSource(b), Number(b, "depth"), S(b, "argument"), S(b, "originId"), ReadRefs(b, "dependencies"), S(b, "id")) : new MemoryDepthBinding(S(b, "instance"), S(b, "key"), ReadSource(b), Number(b, "depth"), S(b, "argument"), S(b, "originId"), ReadRefs(b, "dependencies"), S(b, "id"), m17Limits, token);
            });
            var declarations = Rows(memories, "declarations", "memory").Select(m =>
            {
                Common(m, "memory", "kind wordTypeId depth depthBinding image readPort writePort?", "");
                return new MemoryDefinition(S(m, "instance"), S(m, "key"), ReadSource(m), EnumValue<MemoryKind>(m, "kind"), S(m, "wordTypeId"), Number(m, "depth"), S(m, "depthBinding"), S(m, "image"), S(m, "readPort"), O(m, "writePort"), S(m, "originId"), S(m, "id"));
            });
            var reads = Rows(memories, "readPorts", "readPort").Select(p =>
            {
                Common(p, "readPort", "memory clock reset enable address resultRegister latency collision?", "");
                return new MemoryReadPort(S(p, "instance"), S(p, "key"), ReadSource(p), S(p, "memory"), S(p, "clock"), S(p, "reset"), S(p, "enable"), S(p, "address"), S(p, "resultRegister"), Number(p, "latency"), O(p, "collision") == null ? (MemoryCollisionPolicy?)null : EnumValue<MemoryCollisionPolicy>(p, "collision"), S(p, "originId"), S(p, "id"));
            });
            var writes = Rows(memories, "writePorts", "writePort").Select(p =>
            {
                Common(p, "writePort", "memory clock reset enable address data", "");
                return new MemoryWritePort(S(p, "instance"), S(p, "key"), ReadSource(p), S(p, "memory"), S(p, "clock"), S(p, "reset"), S(p, "enable"), S(p, "address"), S(p, "data"), S(p, "originId"), S(p, "id"));
            });
            var images = Rows(memories, "images", "image").Select(i =>
            {
                if (large && O(i, "encoding") == MemoryImagePage.Encoding)
                {
                    Common(i, "image", "memory policy encoding", "pages");
                    if (EnumValue<MemoryImagePolicy>(i, "policy") != MemoryImagePolicy.ExplicitWords)
                        throw new FormatException("Paged memory requires an explicit image.");
                    var pages = Rows(i, "pages", "page").Select(page =>
                    {
                        Shape(page, "page", "text", "source");
                        return MemoryImagePage.Parse(S(page, "text"), ReadSource(page));
                    });
                    return MemoryImage.FromPages(S(i, "instance"), S(i, "key"), ReadSource(i),
                        S(i, "memory"), pages, S(i, "originId"), S(i, "id"), m17Limits, token);
                }
                Common(i, "image", "memory policy encoding", "words wordUses bindings");
                if (S(i, "encoding") != MemoryImage.ImageEncoding) throw new FormatException("Unsupported memory word encoding.");
                return m17Limits == null ? new MemoryImage(S(i, "instance"), S(i, "key"), ReadSource(i), S(i, "memory"), EnumValue<MemoryImagePolicy>(i, "policy"), Words(i), Uses(i), ReadRefs(i, "bindings"), S(i, "originId"), S(i, "id")) : new MemoryImage(S(i, "instance"), S(i, "key"), ReadSource(i), S(i, "memory"), EnumValue<MemoryImagePolicy>(i, "policy"), Words(i), Uses(i), ReadRefs(i, "bindings"), S(i, "originId"), S(i, "id"), m17Limits, token);
            });
            var contracts = fifos.Elements("fifo").Select(f =>
            {
                token.ThrowIfCancellationRequested(); Common(f, "fifo", "owner memory inputStream outputStream reset flush abort capacity latency ii domainGuard", "");
                return new MemoryFifoContract(S(f, "instance"), S(f, "key"), ReadSource(f), S(f, "owner"), S(f, "memory"), S(f, "inputStream"), S(f, "outputStream"), S(f, "reset"), S(f, "flush"), S(f, "abort"), Number(f, "capacity"), Number(f, "latency"), Number(f, "ii"), S(f, "domainGuard"), S(f, "originId"), S(f, "id"));
            });
            token.ThrowIfCancellationRequested();
            return m17Limits == null ? new MemoryModelMetadata(declarations, reads, writes, images, contracts, depthBindings, limits) : new MemoryModelMetadata(declarations, reads, writes, images, contracts, depthBindings, limits, m17Limits, token);
        }

        private static MemoryLimits ReadLimits(XElement e)
        {
            Shape(e, "limits", "maxWordWidth maxMemoryDepth maxFifoDepth maxMemories maxPorts maxWordSlots maxMemoryBits maxImageWords maxImageBits maxCatalogItems maxProducerWork maxDecodedWork maxTextCharacters", "");
            return new MemoryLimits(Number(e, "maxWordWidth"), Number(e, "maxMemoryDepth"), Number(e, "maxFifoDepth"), Number(e, "maxMemories"), Number(e, "maxPorts"), Number(e, "maxWordSlots"), Long(e, "maxMemoryBits"), Number(e, "maxImageWords"), Long(e, "maxImageBits"), Number(e, "maxCatalogItems"), Number(e, "maxProducerWork"), Long(e, "maxDecodedWork"), Long(e, "maxTextCharacters"));
        }

        private static void Scan(XElement root, StructuredModelMetadata scalar, MemoryLimits limits, CancellationToken token, NativeLimits m17Limits, bool large)
        {
            var budget = new DecodeBudget(limits, token, m17Limits); var group = root.Element("memories");
            var aggregateCap = large ? MemoryLimits.LargeNativeAggregate : HardLimits;
            foreach (var catalog in new[] { group, root.Element("fifoContracts") }) foreach (var node in catalog.DescendantsAndSelf())
            {
                budget.Item(); foreach (var a in node.Attributes()) budget.Text(a.Value);
                foreach (var text in node.Nodes().OfType<XText>()) budget.Text(text.Value);
            }
            int Cap(int selected, int hard) => Math.Min(Math.Max(0, selected), hard);
            long LongCap(long selected, long hard) => Math.Min(Math.Max(0, selected), hard);
            int memoryCap = Cap(limits.MaxMemories, m17Limits != null ? MemoryLimits.MaximumNativeMemories : MemoryLimits.MaximumLegacyMemories);
            int portCap = Cap(limits.MaxPorts, m17Limits != null ? MemoryLimits.MaximumNativePorts : MemoryLimits.MaximumLegacyPorts);
            var declarations = Group(group, "declarations", "memory");
            if (declarations.Take(memoryCap + 1).Count() > memoryCap) Limit("Memory declaration count exceeds the effective decode budget.");
            if (Group(group, "readPorts", "readPort").Concat(Group(group, "writePorts", "writePort")).Take(portCap + 1).Count() > portCap) Limit("Memory port count exceeds the effective decode budget.");
            long slots = 0, stored = 0;
            foreach (var m in declarations)
            {
                token.ThrowIfCancellationRequested(); int depth = Number(m, "depth");
                if (depth > Cap(limits.MaxMemoryDepth, HardLimits.MaxMemoryDepth)) Limit("Memory depth exceeds the effective decode budget.");
                if (depth < 1) continue; slots += depth;
                var type = scalar.Types.FirstOrDefault(t => t.Id == O(m, "wordTypeId"));
                if (type != null && type.Type != null && type.Type.Width > 0)
                {
                    if (type.Type.Width > Cap(limits.MaxWordWidth, HardLimits.MaxWordWidth)) Limit("Memory word width exceeds the effective decode budget.");
                    stored += checked((long)depth * type.Type.Width);
                }
                if (slots > LongCap(limits.MaxWordSlots, aggregateCap.MaxWordSlots) || stored > LongCap(limits.MaxMemoryBits, aggregateCap.MaxMemoryBits)) Limit("Memory depth/width products exceed the effective decode budget.");
            }
            long words = 0, bits = 0;
            foreach (var image in Group(group, "images", "image"))
            {
                if (large && O(image, "encoding") == MemoryImagePage.Encoding) continue;
                foreach (var word in Group(image, "words", "word"))
                {
                    token.ThrowIfCancellationRequested(); var value = S(word, "bits");
                    if (value.Length > Cap(limits.MaxWordWidth, HardLimits.MaxWordWidth) || ++words > LongCap(limits.MaxImageWords, HardLimits.MaxImageWords) || (bits += value.Length) > LongCap(limits.MaxImageBits, HardLimits.MaxImageBits)) Limit("Image words exceed the effective decode budget.");
                }
            }
        }

        private sealed class DecodeBudget
        {
            private readonly CancellationToken token; private readonly long maxItems, maxWork, maxText; private long items, work, text;
            internal DecodeBudget(MemoryLimits limits, CancellationToken token, NativeLimits m17Limits = null)
            {
                this.token = token; maxItems = Math.Min(Math.Max(0, limits.MaxCatalogItems), m17Limits == null ? HardLimits.MaxCatalogItems : Math.Min(1000000, m17Limits.MaxCatalogItems)); maxWork = Math.Min(Math.Max(0, limits.MaxDecodedWork), m17Limits == null ? HardLimits.MaxDecodedWork : Math.Min(67108864, m17Limits.MaxDecodedWork)); maxText = Math.Min(Math.Max(0, limits.MaxTextCharacters), m17Limits == null ? HardLimits.MaxTextCharacters : Math.Min(67108864, m17Limits.MaxTextCharacters));
            }
            internal void Item() { token.ThrowIfCancellationRequested(); if (++items > maxItems || ++work > maxWork) Limit("Memory catalog items/work exceed the finite decode budget."); }
            internal void Text(string value) { token.ThrowIfCancellationRequested(); text += value.Length; work += 1L + value.Length; if (text > maxText || work > maxWork) Limit("Memory catalog text/work exceed the finite decode budget."); }
        }
        private static void Limit(string message) { throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", message, "", null) }); }
        private static string S(XElement e, string name) => (string)e.Attribute(name) ?? throw new FormatException("Missing M16 attribute.");
        private static string O(XElement e, string name) => (string)e.Attribute(name);
        private static long Long(XElement e, string name) { var text = S(e, name); var value = long.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture); if (value.ToString(CultureInfo.InvariantCulture) != text) throw new FormatException("Noncanonical M16 number."); return value; }
        private static int Number(XElement e, string name) => checked((int)Long(e, name));
        private static T EnumValue<T>(XElement e, string name) { var text = S(e, name); var value = (T)Enum.Parse(typeof(T), text, false); if (!Enum.IsDefined(typeof(T), value) || value.ToString() != text) throw new FormatException("Unknown M16 enum."); return value; }
        private static void Version(XElement e, string version) { if (S(e, "version") != version) throw new FormatException("Unknown M16 catalog version."); }
        private static IrSource ReadSource(XElement e) => ReadSourceNode(e.Element("source"));
        private static IrSource ReadSourceNode(XElement e) { Shape(e, "source", "path hash start length declaration", ""); return new IrSource(S(e, "path"), S(e, "hash"), Number(e, "start"), Number(e, "length"), S(e, "declaration")); }
        private static void Common(XElement e, string name, string attributes, string children) => Shape(e, name, "id instance key originId " + attributes, "source " + children);
        private static IEnumerable<XElement> Group(XElement parent, string name, string child)
        {
            var e = parent.Element(name); Shape(e, name, "", child + "*"); return e.Elements();
        }
        private static void Shape(XElement e, string name, string attributes, string children)
        {
            if (children.EndsWith("*", StringComparison.Ordinal))
            {
                if (e == null || e.Name != name) throw new FormatException("Missing M16 group.");
                var child = children.Substring(0, children.Length - 1); var attrs = attributes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (e.Attributes().Any(a => !attrs.Contains(a.Name.ToString(), StringComparer.Ordinal)) || attrs.Any(a => e.Attribute(a) == null) || e.Elements().Any(n => n.Name != child) || e.Nodes().Any(n => !(n is XElement) && !(n is XText && string.IsNullOrWhiteSpace(((XText)n).Value)))) throw new FormatException("Unknown M16 group content.");
            }
            else StructuredCanonical.Shape(e, name, attributes, children);
        }
    }
}
