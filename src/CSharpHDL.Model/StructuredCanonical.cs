using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Xml.Linq;

namespace CSharpHDL.Model
{
    internal static class StructuredCanonical
    {
        private static XAttribute A(string name, object value) => value == null ? null : new XAttribute(name, value is bool ? ((bool)value ? "true" : "false") : Convert.ToString(value, CultureInfo.InvariantCulture));
        private static XElement Source(IrSource s) => s == null ? null : new XElement("source", A("path", s.Path), A("hash", s.Hash), A("start", s.Start), A("length", s.Length), A("declaration", s.Declaration));
        private static XElement Refs(string group, string item, IEnumerable<string> ids) => new XElement(group, ids.Select(id => new XElement(item, A("ref", id))));
        private static XElement Indices(IEnumerable<int> values) => new XElement("indices", values.Select(i => new XElement("index", A("value", i))));
        internal static IEnumerable<XElement> Write(StructuredModelMetadata metadata)
            => Write(metadata, StructuredModelMetadata.ConfigurationVersion, StructuredModelMetadata.OriginsVersion);
        // Version overrides are used only by the explicitly selected M16 codec.
        // Existing callers retain the exact schema-2 field and attribute order.
        internal static IEnumerable<XElement> Write(StructuredModelMetadata metadata, string configurationVersion, string originsVersion)
        {
            yield return new XElement("types", A("version", StructuredModelMetadata.TypesVersion), metadata.Types.OrderBy(t => t.Id, StringComparer.Ordinal).Select(t =>
                new XElement("type", A("id", t.Id), A("kind", t.Kind), A("declaration", t.DeclarationKey), A("width", t.Type.Width), A("signed", t.Type.Signed), A("domain", t.Type.Domain), A("api", t.TrustedApiIdentity), A("underlying", t.EnumUnderlyingType),
                    Source(t.Source), new XElement("arguments", t.ClosedTypeArguments.Select(a => new XElement("argument", A("declaration", a)))),
                    t.Kind == StructuredTypeKind.Enum ? new XElement("enumMembers", t.EnumMembers.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => new XElement("member", A("key", m.Key), A("name", m.Name), A("encoding", m.Encoding), Source(m.Source)))) : null,
                    t.Kind == StructuredTypeKind.Bundle ? new XElement("bundleMembers", t.BundleMembers.Select(m => new XElement("member", A("key", m.Key), A("name", m.Name), A("typeId", m.TypeId), A("high", m.High), A("low", m.Low), Source(m.Source)))) : null)));
            yield return new XElement("aggregates", A("version", StructuredModelMetadata.AggregatesVersion), metadata.Aggregates.OrderBy(a => a.Id, StringComparer.Ordinal).Select(a =>
                new XElement("aggregate", A("id", a.Id), A("instance", a.InstanceId), A("declaration", a.DeclarationKey), A("typeId", a.TypeId), A("originId", a.OriginId), A("kind", a.Kind), A("length", a.ArrayLength), Source(a.Source), Indices(a.Indices),
                    new XElement("leaves", a.Leaves.Select(l => new XElement("leaf", A("aggregate", l.AggregateId), A("storage", l.StorageId), A("typeId", l.TypeId), A("member", l.MemberPath), A("high", l.High), A("low", l.Low), A("index", l.Index)))))));
            yield return Configuration(metadata.Configuration, configurationVersion);
            yield return new XElement("origins", A("version", originsVersion),
                new XElement("constructs", metadata.Origins.Constructs.OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => new XElement("construct", A("id", c.Id), A("owner", c.OwnerId), A("declaration", c.DeclarationKey), A("kind", c.Kind), A("label", c.Label), Source(c.Source)))),
                new XElement("contexts", metadata.Origins.Contexts.OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => new XElement("context", A("id", c.Id), A("construct", c.ConstructId), A("parent", c.ParentContextId), A("index", c.Index), A("branch", c.SelectedBranch), Refs("bindings", "binding", c.BindingIds)))),
                new XElement("elements", metadata.Origins.Elements.OrderBy(o => o.Id, StringComparer.Ordinal).Select(o => new XElement("origin", A("id", o.Id), A("element", o.ElementId), A("declaration", o.DeclarationKey), A("aggregate", o.AggregateId), A("member", o.MemberPath), Source(o.Source), Refs("contexts", "context", o.ContextIds), Refs("bindings", "binding", o.BindingIds)))));
        }
        internal static XElement Configuration(StructuredConfiguration c)
            => Configuration(c, StructuredModelMetadata.ConfigurationVersion);
        internal static XElement Configuration(StructuredConfiguration c, string configurationVersion)
        {
            if (c == null || c.Profile == null || c.Limits == null) throw new InvalidIrException(new[] { new IrFinding("InvalidConfiguration", "Configuration is incomplete.", "", null) });
            var p = c.Profile; var l = c.Limits;
            return new XElement("configuration", A("version", configurationVersion), A("root", c.RootMetadataName), A("schema", p.Schema), A("profile", p.Id), A("semantics", p.Semantics), A("contract", p.ContractHash), A("native", p.NativeRules),
                new XElement("limits", A("maxWidth", l.MaxWidth), A("maxInstances", l.MaxInstances), A("maxHierarchyDepth", l.MaxHierarchyDepth), A("maxArrayLength", l.MaxArrayLength), A("maxExpansionWork", l.MaxExpansionWork), A("maxElements", l.MaxElements), A("maxDepth", l.MaxDepth), A("maxCanonicalCharacters", l.MaxCanonicalCharacters), A("maxRuntimeWork", l.MaxRuntimeWork), A("maxStoredBits", l.MaxStoredBits)),
                Refs("closedArguments", "binding", c.ClosedTypeArguments),
                new XElement("bindings", c.Bindings.OrderBy(b => b.Id, StringComparer.Ordinal).Select(b => new XElement("binding", A("id", b.Id), A("owner", b.OwnerId), A("declaration", b.DeclarationKey), A("name", b.Name), A("kind", b.Kind), A("value", b.Value), A("typeId", b.TypeId), A("argument", b.ArgumentDeclaration), Source(b.Source), Refs("dependencies", "binding", b.Dependencies)))),
                new XElement("evaluations", c.Evaluations.OrderBy(e => e.ConstructId, StringComparer.Ordinal).Select(e => new XElement("evaluation", A("construct", e.ConstructId), A("start", e.Start), A("count", e.Count), A("step", e.Step), A("end", e.End), A("condition", e.Condition), A("branch", e.SelectedBranch), A("direction", e.Direction), e.Compact ? A("compact", "true") : null, Indices(e.Indices), Refs("bindings", "binding", e.BindingIds)))),
                new XElement("metadata", A("version", StructuredModelMetadata.MetadataVersion),
                    new XElement("streams", c.Streams.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => new XElement("stream", A("id", s.Id), A("name", s.Name), A("instance", s.InstanceId), A("data", s.DataId), A("valid", s.ValidId), A("ready", s.ReadyId), A("direction", s.Direction), A("clock", s.ClockId), A("reset", s.ResetId), A("enable", s.EnableId), A("stall", s.StallId), A("abort", s.AbortId), A("capacity", s.Capacity), A("cycles", s.Cycles), A("ii", s.InitiationInterval), A("resetEdge", s.ResetEdgeProfile), Source(s.Source)))),
                    new XElement("latencies", c.Latencies.OrderBy(lm => lm.InstanceId, StringComparer.Ordinal).Select(lm => new XElement("latency", A("instance", lm.InstanceId), A("cycles", lm.Cycles), A("ii", lm.InitiationInterval), A("capacity", lm.Capacity), A("clock", lm.ClockId), A("reset", lm.ResetId), A("enable", lm.EnableId), A("stall", lm.StallId), A("abort", lm.AbortId), Source(lm.Source)))),
                    new XElement("resources", c.Resources.OrderBy(r => r.InstanceId, StringComparer.Ordinal).ThenBy(r => r.Kind, StringComparer.Ordinal).Select(r => new XElement("resource", A("instance", r.InstanceId), A("kind", r.Kind), A("maximum", r.Maximum), Source(r.Source))))));
        }
        internal static StructuredModelMetadata Read(XElement root, CancellationToken token)
            => Read(root, token, StructuredModelMetadata.ConfigurationVersion, StructuredModelMetadata.OriginsVersion);
        internal static StructuredModelMetadata Read(XElement root, CancellationToken token, string configurationVersion, string originsVersion)
            => Read(root, token, configurationVersion, originsVersion, null);
        internal static StructuredModelMetadata Read(XElement root, CancellationToken token, string configurationVersion, string originsVersion, NativeLimits m17Limits)
        {
            // Schema 1 retains its original parser. Schema 2's inherited records
            // also use canonical decimal/Boolean/enum spelling.
            var scalarGroups = configurationVersion == StructuredModelMetadata.ConfigurationVersion ? root.Elements().Take(6)
                : root.Elements().Where(g => new[] { "files", "instances", "storage", "expressions", "processes", "connections" }.Contains(g.Name.ToString(), StringComparer.Ordinal));
            foreach (var group in scalarGroups) foreach (var node in group.Descendants())
            {
                token.ThrowIfCancellationRequested();
                foreach (var attribute in node.Attributes())
                {
                    var name = attribute.Name.ToString();
                    if (new[] { "width", "length", "start", "high", "low" }.Contains(name, StringComparer.Ordinal)) Number(node, name);
                    if (name == "signed") Boolean(node, name);
                }
                if (node.Name == "storage") EnumValue<IrStorageKind>(node, "kind");
                if (node.Name == "expression") EnumValue<IrOp>(node, "op");
                if (node.Name == "process") { EnumValue<IrProcessKind>(node, "kind"); EnumValue<IrTrigger>(node, "trigger"); }
                if (node.Name == "statement") EnumValue<IrStatementKind>(node, "kind");
                if (node.Name == "type") EnumValue<IrDomain>(node, "domain");
            }
            foreach (var node in root.Descendants()) token.ThrowIfCancellationRequested();
            IEnumerable<XElement> CheckedGroup(XElement parent, string name, string child, string version = null)
            { foreach (var item in Group(parent, name, child, version, m17Limits == null ? 100000 : Math.Min(1000000, m17Limits.MaxCatalogItems))) { token.ThrowIfCancellationRequested(); yield return item; } }
            IEnumerable<string> CheckedRefs(XElement parent, string group, string item)
            { foreach (var value in CheckedGroup(parent, group, item)) { Shape(value, item, "ref", ""); yield return S(value, "ref"); } }
            IEnumerable<int> CheckedIndices(XElement parent)
            { foreach (var value in CheckedGroup(parent, "indices", "index")) { Shape(value, "index", "value", ""); yield return Number(value, "value"); } }
            var types = CheckedGroup(root, "types", "type", StructuredModelMetadata.TypesVersion).Select(t =>
            {
                var kind = EnumValue<StructuredTypeKind>(t, "kind");
                Shape(t, "type", "id kind declaration width signed domain api? underlying?", "source? arguments " + (kind == StructuredTypeKind.Enum ? "enumMembers" : kind == StructuredTypeKind.Bundle ? "bundleMembers" : ""));
                var args = CheckedGroup(t, "arguments", "argument").Select(a => { Shape(a, "argument", "declaration", ""); return S(a, "declaration"); });
                var enums = kind != StructuredTypeKind.Enum ? Enumerable.Empty<StructuredEnumMember>() : CheckedGroup(t, "enumMembers", "member").Select(m => { Shape(m, "member", "key name encoding", "source"); return new StructuredEnumMember(S(m, "key"), S(m, "name"), S(m, "encoding"), Source(m)); });
                var members = kind != StructuredTypeKind.Bundle ? Enumerable.Empty<StructuredBundleMember>() : CheckedGroup(t, "bundleMembers", "member").Select(m => { Shape(m, "member", "key name typeId high low", "source"); return new StructuredBundleMember(S(m, "key"), S(m, "name"), S(m, "typeId"), Number(m, "high"), Number(m, "low"), Source(m)); });
                return new StructuredTypeDefinition(S(t, "id"), kind, S(t, "declaration"), new IrType(Number(t, "width"), Boolean(t, "signed"), EnumValue<IrDomain>(t, "domain")), t.Element("source") == null ? null : Source(t), O(t, "api"), args, O(t, "underlying"), enums, members);
            });
            var aggregates = CheckedGroup(root, "aggregates", "aggregate", StructuredModelMetadata.AggregatesVersion).Select(a =>
            {
                Shape(a, "aggregate", "id instance declaration typeId originId kind length?", "source indices leaves");
                var leaves = CheckedGroup(a, "leaves", "leaf").Select(l => { Shape(l, "leaf", "aggregate storage typeId member high low index?", ""); return new StructuredAggregateLeaf(S(l, "aggregate"), S(l, "storage"), S(l, "typeId"), S(l, "member"), Number(l, "high"), Number(l, "low"), OptionalNumber(l, "index")); });
                return new StructuredAggregate(S(a, "id"), S(a, "instance"), S(a, "declaration"), S(a, "typeId"), Source(a), S(a, "originId"), EnumValue<StructuredAggregateKind>(a, "kind"), OptionalNumber(a, "length"), CheckedIndices(a), leaves);
            });
            var configuration = root.Element("configuration");
            Shape(configuration, "configuration", "version root schema profile semantics contract native", "limits closedArguments bindings evaluations metadata"); Version(configuration, configurationVersion);
            var p = new IrProfile(Number(configuration, "schema"), S(configuration, "profile"), S(configuration, "semantics"), S(configuration, "contract"), S(configuration, "native"));
            var lmt = configuration.Element("limits");
            Shape(lmt, "limits", "maxWidth maxInstances maxHierarchyDepth maxArrayLength maxExpansionWork maxElements maxDepth maxCanonicalCharacters maxRuntimeWork maxStoredBits", "");
            var limits = new StructuredLimits(Number(lmt, "maxWidth"), Number(lmt, "maxInstances"), Number(lmt, "maxHierarchyDepth"), Number(lmt, "maxArrayLength"), Number(lmt, "maxExpansionWork"), Number(lmt, "maxElements"), Number(lmt, "maxDepth"), Number(lmt, "maxCanonicalCharacters"), Long(lmt, "maxRuntimeWork"), Long(lmt, "maxStoredBits"));
            var bindings = CheckedGroup(configuration, "bindings", "binding").Select(b => { Shape(b, "binding", "id owner declaration name kind value? typeId? argument?", "source dependencies"); return new StructuredBinding(S(b, "id"), S(b, "owner"), S(b, "declaration"), S(b, "name"), EnumValue<StructuredBindingKind>(b, "kind"), O(b, "value"), Source(b), O(b, "typeId"), O(b, "argument"), CheckedRefs(b, "dependencies", "binding")); });
            var evaluations = CheckedGroup(configuration, "evaluations", "evaluation").Select(e =>
            {
                Shape(e, "evaluation", "construct start? count? step? end? condition? branch? direction compact?", "indices bindings");
                var compact = O(e, "compact");
                if (compact != null && compact != "true") throw new FormatException("Compact range marker must be true when present.");
                var result = new StructuredConstructEvaluation(S(e, "construct"), OptionalNumber(e, "start"), OptionalNumber(e, "count"), OptionalNumber(e, "step"), OptionalNumber(e, "end"), O(e, "condition") == null ? (bool?)null : Boolean(e, "condition"), O(e, "branch"), CheckedIndices(e), CheckedRefs(e, "bindings", "binding"), compact != null);
                if (S(e, "direction") != result.Direction) throw new FormatException("Range direction disagrees with its bound step.");
                return result;
            });
            var metadata = configuration.Element("metadata"); Shape(metadata, "metadata", "version", "streams latencies resources"); Version(metadata, StructuredModelMetadata.MetadataVersion);
            var streams = CheckedGroup(metadata, "streams", "stream").Select(s => { Shape(s, "stream", "id name instance data valid ready direction clock reset enable? stall? abort? capacity cycles ii resetEdge", "source"); return new StructuredStreamMetadata(S(s, "id"), S(s, "name"), S(s, "instance"), S(s, "data"), S(s, "valid"), S(s, "ready"), EnumValue<StructuredStreamDirection>(s, "direction"), S(s, "clock"), S(s, "reset"), Source(s), O(s, "enable"), O(s, "stall"), O(s, "abort"), Number(s, "capacity"), Number(s, "cycles"), Number(s, "ii"), S(s, "resetEdge")); });
            var latencies = CheckedGroup(metadata, "latencies", "latency").Select(l => { Shape(l, "latency", "instance cycles ii capacity clock? reset? enable? stall? abort?", "source"); return new StructuredLatencyMetadata(S(l, "instance"), Number(l, "cycles"), Number(l, "ii"), Source(l), O(l, "clock"), O(l, "reset"), O(l, "enable"), O(l, "stall"), O(l, "abort"), Number(l, "capacity")); });
            var resources = CheckedGroup(metadata, "resources", "resource").Select(r => { Shape(r, "resource", "instance kind maximum", "source"); return new StructuredResourceMetadata(S(r, "instance"), S(r, "kind"), Number(r, "maximum"), Source(r)); });
            var config = new StructuredConfiguration(S(configuration, "root"), p, limits, bindings, evaluations, streams, latencies, resources, CheckedRefs(configuration, "closedArguments", "binding"));
            var origins = root.Element("origins"); Shape(origins, "origins", "version", "constructs contexts elements"); Version(origins, originsVersion);
            var constructs = CheckedGroup(origins, "constructs", "construct").Select(c => { Shape(c, "construct", "id owner declaration kind label", "source"); return new StructuredConstruct(S(c, "id"), S(c, "owner"), S(c, "declaration"), EnumValue<StructuredConstructKind>(c, "kind"), S(c, "label"), Source(c)); });
            var contexts = CheckedGroup(origins, "contexts", "context").Select(c => { Shape(c, "context", "id construct parent? index? branch?", "bindings"); return new StructuredOriginContext(S(c, "id"), S(c, "construct"), O(c, "parent"), OptionalNumber(c, "index"), O(c, "branch"), CheckedRefs(c, "bindings", "binding")); });
            var elements = CheckedGroup(origins, "elements", "origin").Select(o => { Shape(o, "origin", "id element declaration aggregate? member?", "source contexts bindings"); return new StructuredElementOrigin(S(o, "id"), S(o, "element"), S(o, "declaration"), Source(o), O(o, "aggregate"), O(o, "member"), CheckedRefs(o, "contexts", "context"), CheckedRefs(o, "bindings", "binding")); });
            token.ThrowIfCancellationRequested();
            return m17Limits == null ? new StructuredModelMetadata(types, aggregates, config, new StructuredOrigins(constructs, contexts, elements))
                : new StructuredModelMetadata(types, aggregates, config, new StructuredOrigins(constructs, contexts, elements, m17Limits, token), m17Limits, token);
        }
        private static IEnumerable<string> ReadRefs(XElement e, string group, string item) => Group(e, group, item).Select(r => { Shape(r, item, "ref", ""); return S(r, "ref"); });
        private static IEnumerable<int> ReadIndices(XElement e) => Group(e, "indices", "index").Select(i => { Shape(i, "index", "value", ""); return Number(i, "value"); });
        private static IrSource Source(XElement e) { var s = e.Element("source"); Shape(s, "source", "path hash start length declaration", ""); return new IrSource(S(s, "path"), S(s, "hash"), Number(s, "start"), Number(s, "length"), S(s, "declaration")); }
        private static void Version(XElement e, string version) { if (S(e, "version") != version) throw new FormatException("Unsupported catalog version."); }
        private static IEnumerable<XElement> Group(XElement parent, string name, string child, string version = null, int cap = 100000)
        {
            var group = parent.Element(name); if (group == null) throw new FormatException("Missing catalog group.");
            if (version != null) Version(group, version);
            if (group.Attributes().Any(a => version == null || a.Name != "version") || group.Elements().Any(e => e.Name != child) || group.Nodes().Any(n => !(n is XElement) && !(n is XText && string.IsNullOrWhiteSpace(((XText)n).Value)))) throw new FormatException("Unknown catalog group content.");
            if (cap < 1 || group.Elements().Take(cap + 1).Count() > cap) StructuredCounter.Limit();
            return group.Elements();
        }
        internal static void Shape(XElement e, string name, string attributes, string children)
        {
            if (e == null || e.Name != name) throw new FormatException("Unknown catalog element.");
            var attrs = attributes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries); var kids = children.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (e.Attributes().Any(a => !attrs.Any(n => n.TrimEnd('?') == a.Name.ToString())) || attrs.Where(n => !n.EndsWith("?", StringComparison.Ordinal)).Any(n => e.Attribute(n) == null)) throw new FormatException("Unknown or missing catalog attribute.");
            if (e.Elements().Any(c => !kids.Any(n => n.TrimEnd('?') == c.Name.ToString())) || kids.Any(n => n.EndsWith("?", StringComparison.Ordinal) ? e.Elements(n.TrimEnd('?')).Count() > 1 : e.Elements(n).Count() != 1) || e.Nodes().Any(n => !(n is XElement) && !(n is XText && string.IsNullOrWhiteSpace(((XText)n).Value)))) throw new FormatException("Unknown, missing or repeated catalog child.");
        }
        private static string S(XElement e, string name) => (string)e.Attribute(name) ?? throw new FormatException("Missing catalog attribute.");
        private static string O(XElement e, string name) => (string)e.Attribute(name);
        private static long Long(XElement e, string name) { var text = S(e, name); var n = long.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture); if (n.ToString(CultureInfo.InvariantCulture) != text) throw new FormatException("Noncanonical integer."); return n; }
        private static int Number(XElement e, string name) => checked((int)Long(e, name));
        private static int? OptionalNumber(XElement e, string name) => O(e, name) == null ? (int?)null : Number(e, name);
        private static bool Boolean(XElement e, string name) { var value = S(e, name); if (value != "true" && value != "false") throw new FormatException("Noncanonical Boolean."); return value == "true"; }
        private static T EnumValue<T>(XElement e, string name) { var value = S(e, name); var result = (T)Enum.Parse(typeof(T), value, false); if (!Enum.IsDefined(typeof(T), result) || result.ToString() != value) throw new FormatException("Unknown catalog enum."); return result; }
    }
}
