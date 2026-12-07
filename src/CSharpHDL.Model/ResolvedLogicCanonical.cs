using System;
using System.Linq;
using System.Xml.Linq;

namespace CSharpHDL.Model
{
    internal static class ResolvedLogicCanonical
    {
        private static XAttribute A(string name, object value) => new XAttribute(name, value);
        internal static XElement Write(ResolvedLogicModelMetadata metadata) => new XElement("resolution", A("version", ResolvedLogicModelMetadata.Version),
            new XElement("nets", metadata.Nets.OrderBy(n => n.StorageId, StringComparer.Ordinal).Select(n => new XElement("net", A("storage", n.StorageId),
                new XElement("drivers", n.DriverIds.OrderBy(id => id, StringComparer.Ordinal).Select(id => new XElement("driver", A("ref", id))))))),
            new XElement("drivers", metadata.Drivers.OrderBy(d => d.StorageId, StringComparer.Ordinal).Select(d => new XElement("driver", A("storage", d.StorageId), A("net", d.NetStorageId), A("ownerProcess", d.OwnerProcessId)))),
            metadata.Boundaries.Count == 0 ? null : new XElement("boundaries", A("version", ResolvedLogicModelMetadata.BoundariesVersion), metadata.Boundaries.OrderBy(b => b.ExpressionId, StringComparer.Ordinal).Select(b =>
                new XElement("boundary", A("name", b.Name), A("expression", b.ExpressionId), A("mode", b.Mode), b.Xmap == null ? null : A("xmap", b.Xmap)))));
        internal static XElement Configuration(HardwareModel model) => new XElement("m31Configuration",
            StructuredCanonical.Configuration(model.Metadata.Configuration), ClockedCanonical.Write(model.ClockMetadata), Write(model.ResolutionMetadata),
            new XElement("boundStorage", model.Storage.Where(s => s.Kind == IrStorageKind.Resolved || s.Kind == IrStorageKind.Driver).OrderBy(s => s.Id, StringComparer.Ordinal).Select(s =>
                new XElement("storage", A("id", s.Id), A("instance", s.Instance), A("key", s.Key), A("kind", s.Kind), A("width", s.Type.Width), A("signed", s.Type.Signed ? "true" : "false"), A("domain", s.Type.Domain),
                    s.TypeId == null ? null : A("typeId", s.TypeId), s.Initial == null ? null : A("initial", s.Initial),
                    new XElement("source", A("path", s.Source.Path), A("hash", s.Source.Hash), A("start", s.Source.Start), A("length", s.Source.Length), A("declaration", s.Source.Declaration))))),
            model.ResolutionMetadata.Boundaries.Count == 0 ? null : BoundaryContext(model));
        private static XElement BoundaryContext(HardwareModel model) => new XElement("boundExpressions",
            model.Expressions.Where(e => model.ResolutionMetadata.Boundaries.Any(b => b.ExpressionId == e.Id)).OrderBy(e => e.Id, StringComparer.Ordinal).Select(e =>
                new XElement("expression", A("id", e.Id), A("instance", e.Instance), A("key", e.Key), A("process", e.Process), A("op", e.Op), Type(e.Type),
                    e.TypeId == null ? null : new XElement("nominal", A("ref", e.TypeId)),
                    new XElement("source", A("path", e.Source.Path), A("hash", e.Source.Hash), A("start", e.Source.Start), A("length", e.Source.Length), A("declaration", e.Source.Declaration)),
                    new XElement("args", e.Arguments.Select(id => new XElement("arg", A("ref", id), model.Expressions.Where(a => a.Id == id).Select(a =>
                        new XElement("type", A("width", a.Type.Width), A("signed", a.Type.Signed ? "true" : "false"), A("domain", a.Type.Domain), a.TypeId == null ? null : A("typeId", a.TypeId)))))))));
        private static XElement Type(IrType type) => new XElement("type", A("width", type.Width), A("signed", type.Signed ? "true" : "false"), A("domain", type.Domain));
        internal static ResolvedLogicModelMetadata Read(XElement model)
        {
            var root = model.Element("resolution"); Shape(root, "resolution", "version", "nets drivers" + (root?.Element("boundaries") == null ? "" : " boundaries"));
            if (S(root, "version") != ResolvedLogicModelMetadata.Version) throw new FormatException("Unknown resolution catalog version.");
            var nets = root.Element("nets"); Group(nets, "net"); var drivers = root.Element("drivers"); Group(drivers, "driver");
            if (nets.Elements().Count() > 32 || drivers.Elements().Count() > 128) throw new FormatException("Resolution catalog exceeds its finite bounds.");
            var boundaries = root.Element("boundaries");
            var boundaryRows = ReadBoundaries(boundaries);
            return new ResolvedLogicModelMetadata(nets.Elements().Select(n => {
                Shape(n, "net", "storage", "drivers"); var members = n.Element("drivers"); Group(members, "driver");
                if (members.Elements().Count() > 4) throw new FormatException("Resolved net exceeds four fixed slots.");
                return new ResolvedLogicResolvedNet(S(n, "storage"), members.Elements().Select(d => { Shape(d, "driver", "ref", ""); return S(d, "ref"); }));
            }), drivers.Elements().Select(d => { Shape(d, "driver", "storage net ownerProcess", ""); return new ResolvedLogicDriver(S(d, "storage"), S(d, "net"), S(d, "ownerProcess")); }), boundaryRows);
        }
        private static ResolvedLogicBoundary[] ReadBoundaries(XElement node)
        {
            if (node == null) return new ResolvedLogicBoundary[0];
            if (node.Attributes().Count() != 1 || S(node, "version") != ResolvedLogicModelMetadata.BoundariesVersion || node.Elements().Any(e => e.Name != "boundary") ||
                node.Nodes().Any(n => !(n is XElement) && !(n is XText t && string.IsNullOrWhiteSpace(t.Value))) || !node.Elements().Any() || node.Elements().Count() > 128)
                throw new FormatException("Nonempty bounded closed boundary collection required.");
            return node.Elements().Select(b => { Shape(b, "boundary", "name expression mode xmap?", ""); ResolvedLogicConversionMode mode;
                if (!Enum.TryParse(S(b, "mode"), false, out mode) || mode != ResolvedLogicConversionMode.Strict && mode != ResolvedLogicConversionMode.Lossy || mode.ToString() != S(b, "mode")) throw new FormatException("Canonical named conversion mode required.");
                return new ResolvedLogicBoundary(S(b, "name"), S(b, "expression"), mode, (string)b.Attribute("xmap")); }).ToArray();
        }
        private static string S(XElement node, string name) => (string)node.Attribute(name) ?? throw new FormatException("Missing resolution catalog attribute.");
        private static void Group(XElement node, string child)
        { if (node == null || node.HasAttributes || node.Elements().Any(e => e.Name != child) || node.Nodes().Any(n => !(n is XElement) && !(n is XText t && string.IsNullOrWhiteSpace(t.Value)))) throw new FormatException("Closed resolution group required."); }
        private static void Shape(XElement node, string name, string attributes, string children)
        {
            if (node == null || node.Name != name) throw new FormatException("Invalid resolution element.");
            var a = attributes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries); var c = children.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (node.Attributes().Any(v => !a.Any(allowedName => allowedName.TrimEnd('?') == v.Name.ToString())) || a.Where(v => !v.EndsWith("?", StringComparison.Ordinal)).Any(v => node.Attribute(v) == null) ||
                node.Elements().Any(v => !c.Contains(v.Name.ToString(), StringComparer.Ordinal)) || c.Any(v => node.Elements(v).Count() != 1) ||
                node.Nodes().Any(n => !(n is XElement) && !(n is XText t && string.IsNullOrWhiteSpace(t.Value)))) throw new FormatException("Closed resolution shape required.");
        }
    }
}
