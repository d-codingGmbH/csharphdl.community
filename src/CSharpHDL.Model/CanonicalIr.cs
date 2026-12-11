using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace CSharpHDL.Model
{
    public sealed class InvalidIrException : Exception
    {
        public InvalidIrException(IEnumerable<IrFinding> findings) : base("Invalid bounded process IR.") { Findings = IrCollections.Copy(findings); }
        public IReadOnlyList<IrFinding> Findings { get; }
    }

    /// <summary>Deterministic bounded XML data format. No executable type names, callbacks or external entities.</summary>
    public static class CanonicalIr
    {
        private const int MaxCharacters = 16777216;
        public static string Serialize(HardwareModel model, CancellationToken cancellationToken = default(CancellationToken))
        {
            var findings = IrVerifier.Verify(model, cancellationToken: cancellationToken);
            if (findings.Count != 0) throw new InvalidIrException(findings);
            var p = model.Profile;
            var root = new XElement("model", A("id", model.Id), A("root", model.Root), A("schema", p.Schema), A("profile", p.Id),
                A("semantics", p.Semantics), A("contract", p.ContractHash), A("native", p.NativeRules),
                new XElement("files", model.Sources.OrderBy(s => s.Path, StringComparer.Ordinal).Select(s => new XElement("file", A("path", s.Path), A("hash", s.Hash), A("length", s.Utf16Length)))),
                new XElement("instances", Sort(model.Instances).Select(i => E("instance", i))),
                new XElement("storage", Sort(model.Storage).Select(s => E("storage", s, A("kind", s.Kind), Optional("initial", s.Initial), Type(s.Type)))),
                new XElement("expressions", Sort(model.Expressions).Select(e => E("expression", e, A("process", e.Process), A("op", e.Op), Optional("target", e.Target),
                    Optional("bits", e.Bits), A("high", e.High), A("low", e.Low), Type(e.Type), new XElement("args", e.Arguments.Select(id => new XElement("arg", A("ref", id)))), WriteFixedPoint(e.FixedPoint)))),
                new XElement("processes", Sort(model.Processes).Select(proc => E("process", proc, A("kind", proc.Kind), A("trigger", proc.Trigger), Optional("clock", proc.Clock),
                    new XElement("locals", Sort(proc.Locals).Select(l => E("local", l, Type(l.Type)))), new XElement("body", proc.Body.Select(Statement))))),
                new XElement("connections", Sort(model.Connections).Select(c => E("connection", c, A("from", c.From), A("to", c.To)))));
            if (IrProfile.IsM17(p))
            {
                root.Add(StructuredCanonical.Write(model.Metadata, NativeModelMetadata.ConfigurationVersion, NativeModelMetadata.OriginsVersion));
                root.Add(MemoryCanonical.Write(model.MemoryMetadata, cancellationToken));
                root.Add(NativeCanonical.Write(model.RegisterMetadata, cancellationToken));
            }
            else if (IrProfile.IsM16(p))
            {
                root.Add(StructuredCanonical.Write(model.Metadata, MemoryModelMetadata.ConfigurationVersion, MemoryModelMetadata.OriginsVersion));
                root.Add(MemoryCanonical.Write(model.MemoryMetadata, cancellationToken));
            }
            else if (IrProfile.IsM15(p) || IrProfile.IsM30(p) || IrProfile.IsM31(p)) root.Add(StructuredCanonical.Write(model.Metadata));
            if (IrProfile.IsM30(p) || IrProfile.IsM31(p)) root.Add(ClockedCanonical.Write(model.ClockMetadata));
            if (IrProfile.IsM31(p)) root.Add(ResolvedLogicCanonical.Write(model.ResolutionMetadata));
            if (IrProfile.IsAsyncRegisterReset(p)) root.Add(WriteAsyncResets(model.AsyncResets));
            cancellationToken.ThrowIfCancellationRequested();
            int maximum = IrProfile.IsM17(p) ? 67108864 : IrProfile.IsM31(p) &&
                model.Metadata.Configuration.Limits.MaxCanonicalCharacters > MaxCharacters ? 33554432 : MaxCharacters;
            var encoded = IrProfile.IsM17(p) || maximum > MaxCharacters
                ? NativeBoundedEncoding.Write(root, Math.Min(maximum, model.Metadata.Configuration.Limits.MaxCanonicalCharacters), cancellationToken)
                : root.ToString(SaveOptions.DisableFormatting);
            cancellationToken.ThrowIfCancellationRequested();
            if (encoded.Length > maximum) throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", "Canonical encoding exceeds the tool character budget.", model.Id, model.Instances[0].Source) });
            if ((IrProfile.IsM15(p) || IrProfile.IsM16(p) || IrProfile.IsM17(p) || IrProfile.IsM30(p) || IrProfile.IsM31(p)) && encoded.Length > model.Metadata.Configuration.Limits.MaxCanonicalCharacters)
                throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", IrProfile.IsM16(p) ? "Canonical encoding exceeds the effective M16 character budget." : "Canonical encoding exceeds the effective M15 character budget.", model.Id, model.Instances[0].Source) });
            return encoded;
        }

        public static string ContentHash(HardwareModel model) => IrIdentity.Hash(Serialize(model));

        public static HardwareModel Deserialize(string text, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (text == null) throw new ArgumentNullException(nameof(text));
                bool expandedResolution = text.Length > MaxCharacters && text.Length <= 33554432 &&
                    ResolvedLogicProfileEnvelope.IsSelected(text, cancellationToken);
                if (text.Length > MaxCharacters && !expandedResolution && !NativeProfileEnvelope.IsSelected(text, cancellationToken))
                    throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", "Canonical encoding exceeds the tool character budget.", "", null) });
                bool selectedM17 = NativeCanonical.Preflight(text, cancellationToken);
                int maximum = selectedM17 ? 67108864 : expandedResolution ? 33554432 : MaxCharacters;
                if (text.Length > maximum) throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", "Canonical encoding exceeds the tool character budget.", "", null) });
                if (!selectedM17 && !expandedResolution) MemoryCanonical.Preflight(text, cancellationToken);
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, MaxCharactersInDocument = maximum };
                XElement root;
                using (var input = new StringReader(text))
                using (var reader = XmlReader.Create(input, settings))
                {
                    var document = XDocument.Load(reader);
                    if (document.Nodes().Any(n => n is XProcessingInstruction || n is XDocumentType)) throw new FormatException("Unsupported document instruction.");
                    root = document.Root;
                }
                if (root == null || root.Name != "model") throw new FormatException("Unknown model element.");
                var modelId = S(root, "id"); S(root, "root");
                var profile = new IrProfile(Number(root, "schema"), S(root, "profile"), S(root, "semantics"), S(root, "contract"), S(root, "native"));
                // Dispatch only an exact supported tuple. In particular, changing
                // a legacy schema header alone remains UnsupportedProfile rather
                // than a missing schema-2 catalog/encoding failure.
                if (!IrProfile.IsSupported(profile)) throw new InvalidIrException(new[] { new IrFinding("UnsupportedProfile", "Schema, semantics, digest and native rules must match a supported profile.", modelId, null) });
                bool m15 = IrProfile.IsM15(profile), m16 = IrProfile.IsM16(profile), m17 = IrProfile.IsM17(profile), m30 = IrProfile.IsM30(profile), m31 = IrProfile.IsM31(profile), catalog = m15 || m16 || m17 || m30 || m31;
                bool asyncResets = IrProfile.IsAsyncRegisterReset(profile);
                Shape(root, "model", "id root schema profile semantics contract native", "files instances storage expressions processes connections" + (catalog ? " types aggregates configuration origins" : "") + (m16 || m17 ? " memories fifoContracts" : "") + (m17 ? " registers" : "") + (m30 || m31 ? " clockDomains" : "") + (m31 ? " resolution" : "") + (asyncResets ? " asyncResets" : ""));
                // Schema4's selected limits must precede every scalar inventory
                // materialization, including nested argument/local/body copies.
                var registerLimits = m17 ? NativeCanonical.ReadLimits(root) : null;
                if (m17) NativeCanonical.PreflightCore(root, registerLimits, text.Length, cancellationToken);
                var files = Group(root, "files", "file").Select(f => { Shape(f, "file", "path hash length", ""); return new IrSourceFile(S(f, "path"), S(f, "hash"), Number(f, "length")); }).ToArray();
                var instances = Group(root, "instances", "instance").Select(i => { Common(i, "instance", "", ""); return new IrInstance(S(i, "instance"), S(i, "key"), Source(i), S(i, "id")); }).ToArray();
                var storage = Group(root, "storage", "storage").Select(s => { Common(s, "storage", "kind initial?" + (catalog ? " typeId" : ""), "type"); return new IrStorage(S(s, "instance"), S(s, "key"), Source(s), EnumValue<IrStorageKind>(s, "kind"), ReadType(s), O(s, "initial"), S(s, "id"), catalog ? S(s, "typeId") : null); }).ToArray();
                var expressions = Group(root, "expressions", "expression").Select(e =>
                {
                    var operation = EnumValue<IrOp>(e, "op");
                    bool fixedPoint = IrProfile.IsFixedPoint(profile) && IrFixedPoint.IsOperation(operation);
                    Common(e, "expression", "process op target? bits? high low" + (catalog ? " typeId" : ""),
                        fixedPoint ? "type args fixedPoint" : "type args");
                    var args = Group(e, "args", "arg").Select(a => { Shape(a, "arg", "ref", ""); return S(a, "ref"); }).ToArray();
                    return new IrExpression(S(e, "instance"), S(e, "key"), Source(e), S(e, "process"), operation, ReadType(e), args, O(e, "target"), O(e, "bits"), Number(e, "high"), Number(e, "low"),
                        S(e, "id"), catalog ? S(e, "typeId") : null, fixedPoint ? ReadFixedPoint(e.Element("fixedPoint")) : null);
                }).ToArray();
                var processes = Group(root, "processes", "process").Select(p =>
                {
                    Common(p, "process", "kind trigger clock?", "locals body");
                    var locals = Group(p, "locals", "local").Select(l => { Common(l, "local", catalog ? "typeId" : "", "type"); return new IrLocal(S(l, "instance"), S(l, "key"), Source(l), ReadType(l), S(l, "id"), catalog ? S(l, "typeId") : null); }).ToArray();
                    return new IrProcess(S(p, "instance"), S(p, "key"), Source(p), EnumValue<IrProcessKind>(p, "kind"), EnumValue<IrTrigger>(p, "trigger"), O(p, "clock"), locals, Group(p, "body", "statement").Select(s => ReadStatement(s, 0)), S(p, "id"));
                }).ToArray();
                var connections = Group(root, "connections", "connection").Select(c => { Common(c, "connection", "from to", ""); return new IrConnection(S(c, "instance"), S(c, "key"), Source(c), S(c, "from"), S(c, "to"), S(c, "id")); }).ToArray();
                var metadata = m17 ? StructuredCanonical.Read(root, cancellationToken, NativeModelMetadata.ConfigurationVersion, NativeModelMetadata.OriginsVersion, registerLimits) : m16 ? StructuredCanonical.Read(root, cancellationToken, MemoryModelMetadata.ConfigurationVersion, MemoryModelMetadata.OriginsVersion) : m15 || m30 || m31 ? StructuredCanonical.Read(root, cancellationToken) : null;
                var memoryMetadata = m17 ? MemoryCanonical.Read(root, metadata, cancellationToken, registerLimits) : m16 ? MemoryCanonical.Read(root, metadata, cancellationToken) : null;
                var registerMetadata = m17 ? NativeCanonical.Read(root, cancellationToken) : null;
                if (catalog && text.Length > metadata.Configuration.Limits.MaxCanonicalCharacters)
                    throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", m16 ? "Canonical input exceeds the effective M16 character budget." : "Canonical input exceeds the effective M15 character budget.", S(root, "id"), null) });
                var model = new HardwareModel(S(root, "root"), files, instances, storage, expressions, processes, connections, profile, S(root, "id"), metadata, memoryMetadata, registerMetadata, m30 || m31 ? ClockedCanonical.Read(root, m31) : null, m31 ? ResolvedLogicCanonical.Read(root, cancellationToken) : null, asyncResets ? ReadAsyncResets(root) : null);
                var findings = IrVerifier.Verify(model, cancellationToken: cancellationToken);
                if (findings.Count != 0) throw new InvalidIrException(findings);
                return model;
            }
            catch (InvalidIrException) { throw; }
            catch (Exception error) when (error is XmlException || error is FormatException || error is ArgumentException || error is OverflowException || error is InvalidOperationException)
            { throw new InvalidIrException(new[] { new IrFinding("MalformedEncoding", "The bounded XML shape or value encoding is invalid.", "", null) }); }
        }

        private static IOrderedEnumerable<T> Sort<T>(IEnumerable<T> elements) where T : IrElement => elements.OrderBy(e => e.Id, StringComparer.Ordinal);
        private static XAttribute A(string name, object value) => new XAttribute(name, value is int n ? n.ToString(CultureInfo.InvariantCulture) : value);
        private static XAttribute Optional(string name, string value) => value == null ? null : A(name, value);
        private static XElement Type(IrType type) => new XElement("type", A("width", type.Width), A("signed", type.Signed ? "true" : "false"), A("domain", type.Domain));
        private static XElement WriteSource(IrSource source) => new XElement("source", A("path", source.Path), A("hash", source.Hash),
            A("start", source.Start), A("length", source.Length), A("declaration", source.Declaration));
        private static XElement WriteFixedPoint(IrFixedPoint options) => options == null ? null :
            new XElement("fixedPoint", A("sourceFraction", options.SourceFraction), A("resultFraction", options.ResultFraction),
                A("rounding", options.Rounding), A("overflow", options.Overflow));

        private static IrFixedPoint ReadFixedPoint(XElement node)
        {
            Shape(node, "fixedPoint", "sourceFraction resultFraction rounding overflow", "");
            return new IrFixedPoint(Number(node, "sourceFraction"), Number(node, "resultFraction"),
                EnumValue<IrFixedRounding>(node, "rounding"), EnumValue<IrFixedOverflow>(node, "overflow"));
        }

        private static XElement WriteAsyncResets(AsyncResetMetadata metadata) =>
            new XElement("asyncResets", A("version", AsyncResetMetadata.Version),
                new XElement("bindings", metadata.Processes.OrderBy(p => p.ProcessId, StringComparer.Ordinal).Select(p =>
                    new XElement("binding", A("id", p.Id), A("process", p.ProcessId), A("domain", p.Domain), A("clock", p.ClockId),
                        Optional("reset", p.ResetId), A("active", p.ActiveLow ? "low" : "high"), WriteSource(p.Source),
                        new XElement("values", p.Values.OrderBy(v => v.RegisterId, StringComparer.Ordinal).Select(v =>
                            new XElement("value", A("register", v.RegisterId), A("bits", v.Bits), WriteSource(v.Source))))))));
        private static AsyncResetMetadata ReadAsyncResets(XElement root)
        {
            var group = root.Element("asyncResets");
            Shape(group, "asyncResets", "version", "bindings");
            if (S(group, "version") != AsyncResetMetadata.Version) throw new FormatException("Invalid asynchronous reset metadata version.");
            return new AsyncResetMetadata(Group(group, "bindings", "binding").Select(binding =>
            {
                Shape(binding, "binding", "id process domain clock reset? active", "source values");
                string polarity = S(binding, "active");
                if (polarity != "low" && polarity != "high") throw new FormatException("Invalid reset polarity.");
                var values = Group(binding, "values", "value").Select(value =>
                {
                    Shape(value, "value", "register bits", "source");
                    return new AsyncRegisterValue(S(value, "register"), S(value, "bits"), Source(value));
                });
                var row = new AsyncResetProcess(S(binding, "process"), S(binding, "domain"), S(binding, "clock"),
                    Source(binding), O(binding, "reset"), polarity == "low", values);
                if (row.Id != S(binding, "id"))
                    throw new InvalidIrException(new[] { new IrFinding("InvalidAsyncResetIdentity", "Reset identity differs from its bound policy.", row.ProcessId, row.Source) });
                return row;
            }));
        }
        private static XElement E(string name, IrElement element, params object[] content)
        {
            var source = element.Source;
            var node = new XElement(name, A("id", element.Id), A("instance", element.Instance), A("key", element.Key));
            // Attributes must be added before child content; preserve one exact writer order.
            node.Add(content.OfType<XAttribute>());
            var typeId = StructuredProfiles.TypeId(element);
            if (typeId != null) node.Add(A("typeId", typeId));
            node.Add(WriteSource(source));
            node.Add(content.Where(item => item != null && !(item is XAttribute)));
            return node;
        }
        private static XElement Statement(IrStatement s) => E("statement", s, A("kind", s.Kind), A("value", s.Value), Optional("target", s.Target),
            new XElement("then", s.WhenTrue.Select(Statement)), new XElement("else", s.WhenFalse.Select(Statement)));
        private static IrStatement ReadStatement(XElement s, int depth)
        {
            if (depth > 128) throw new FormatException("Statement nesting limit.");
            Common(s, "statement", "kind value target?", "then else");
            return new IrStatement(S(s, "instance"), S(s, "key"), Source(s), EnumValue<IrStatementKind>(s, "kind"), S(s, "value"), O(s, "target"),
                Group(s, "then", "statement").Select(child => ReadStatement(child, depth + 1)), Group(s, "else", "statement").Select(child => ReadStatement(child, depth + 1)), S(s, "id"));
        }
        private static IrType ReadType(XElement element)
        { var t = element.Element("type"); Shape(t, "type", "width signed domain", ""); return new IrType(Number(t, "width"), bool.Parse(S(t, "signed")), EnumValue<IrDomain>(t, "domain")); }
        private static IrSource Source(XElement element)
        { var s = element.Element("source"); Shape(s, "source", "path hash start length declaration", ""); return new IrSource(S(s, "path"), S(s, "hash"), Number(s, "start"), Number(s, "length"), S(s, "declaration")); }
        private static void Common(XElement e, string name, string attributes, string children) => Shape(e, name, "id instance key " + attributes, "source " + children);
        private static string S(XElement e, string name) => (string)e.Attribute(name) ?? throw new FormatException("Missing attribute.");
        private static string O(XElement e, string name) => (string)e.Attribute(name);
        private static int Number(XElement e, string name) => int.Parse(S(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture);
        private static T EnumValue<T>(XElement e, string name) => (T)Enum.Parse(typeof(T), S(e, name), false);
        private static IEnumerable<XElement> Group(XElement parent, string name, string child)
        { var group = parent.Element(name); if (group == null) throw new FormatException("Missing group."); ShapeGroup(group, child); return group.Elements(); }
        private static void ShapeGroup(XElement group, string child)
        { if (group.HasAttributes || group.Elements().Any(e => e.Name != child) || group.Nodes().Any(n => !(n is XElement) && !(n is XText t && string.IsNullOrWhiteSpace(t.Value)))) throw new FormatException("Unknown group content."); }
        private static void Shape(XElement e, string name, string attributes, string children)
        {
            if (e == null || e.Name != name) throw new FormatException("Unknown element.");
            var allowed = attributes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (e.Attributes().Any(a => !allowed.Any(n => n.TrimEnd('?') == a.Name.ToString())) || allowed.Where(n => !n.EndsWith("?", StringComparison.Ordinal)).Any(n => e.Attribute(n) == null)) throw new FormatException("Unknown or missing attribute.");
            var required = children.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (e.Elements().Any(c => !required.Contains(c.Name.ToString(), StringComparer.Ordinal)) || required.Any(n => e.Elements(n).Count() != 1) || e.Nodes().Any(n => !(n is XElement) && !(n is XText t && string.IsNullOrWhiteSpace(t.Value)))) throw new FormatException("Unknown, missing or repeated child.");
        }
    }
}
