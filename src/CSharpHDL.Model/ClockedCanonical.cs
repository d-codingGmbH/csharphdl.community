using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace CSharpHDL.Model
{
    internal static class ClockedCanonical
    {
        private static XAttribute A(string name, object value) => new XAttribute(name, value);
        internal static XElement Write(MultiClockMetadata metadata)
            => new XElement("clockDomains", A("version", MultiClockMetadata.Version),
                new XElement("domains", metadata.Domains.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d =>
                    new XElement("domain", A("id", d.Id), A("instance", d.Instance), A("key", d.Key),
                        A("clock", d.ClockId), A("resetRequest", d.ResetRequestId), A("effectiveReset", d.EffectiveResetId),
                        new XElement("source", A("path", d.Source.Path), A("hash", d.Source.Hash), A("start", d.Source.Start), A("length", d.Source.Length), A("declaration", d.Source.Declaration)),
                        new XElement("releaseRegisters", d.ReleaseRegisters.Select(id => new XElement("register", A("ref", id))))))),
                new XElement("processDomains", metadata.ProcessDomains.OrderBy(p => p.ProcessId, StringComparer.Ordinal).Select(p =>
                    new XElement("process", A("ref", p.ProcessId), A("domain", p.DomainId)))));

        internal static MultiClockMetadata Read(XElement model, bool resolved)
        {
            var root = model.Element("clockDomains"); Shape(root, "clockDomains", "version", "domains processDomains");
            if (S(root, "version") != MultiClockMetadata.Version) throw new FormatException("Unknown domain metadata version.");
            var domains = root.Element("domains"); Group(domains, "domain");
            var processes = root.Element("processDomains"); Group(processes, "process");
            int domainCap = resolved ? MultiClockMetadata.MaximumResolvedDomains : 64;
            int bindingCap = resolved ? MultiClockMetadata.MaximumResolvedProcessBindings : 256;
            if (domains.Elements().Count() > domainCap || processes.Elements().Count() > bindingCap)
                throw new FormatException("Domain metadata exceeds the bounded inventory.");
            return new MultiClockMetadata(domains.Elements().Select(d => {
                Shape(d, "domain", "id instance key clock resetRequest effectiveReset", "source releaseRegisters");
                var s = d.Element("source"); Shape(s, "source", "path hash start length declaration", "");
                var registers = d.Element("releaseRegisters"); Group(registers, "register");
                if (registers.Elements().Count() > 3) throw new FormatException("Release stage count exceeds its cap.");
                return new MultiClockDomain(S(d, "instance"), S(d, "key"), new IrSource(S(s, "path"), S(s, "hash"), N(s, "start"), N(s, "length"), S(s, "declaration")),
                    S(d, "clock"), S(d, "resetRequest"), S(d, "effectiveReset"), registers.Elements().Select(r => { Shape(r, "register", "ref", ""); return S(r, "ref"); }), S(d, "id"));
            }), processes.Elements().Select(p => { Shape(p, "process", "ref domain", ""); return new ClockedProcessDomain(S(p, "ref"), S(p, "domain")); }));
        }
        private static int N(XElement node, string name)
        { var s = S(node, name); int n; if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n) || n.ToString(CultureInfo.InvariantCulture) != s) throw new FormatException("Canonical bounded domain integer required."); return n; }
        private static string S(XElement node, string name) => (string)node.Attribute(name) ?? throw new FormatException("Missing domain attribute.");
        private static void Group(XElement group, string child)
        { if (group == null || group.HasAttributes || group.Elements().Any(e => e.Name != child) || group.Nodes().Any(n => !(n is XElement) && !(n is XText t && string.IsNullOrWhiteSpace(t.Value)))) throw new FormatException("Invalid domain group."); }
        private static void Shape(XElement node, string name, string attributes, string children)
        {
            if (node == null || node.Name != name) throw new FormatException("Invalid domain element.");
            var a = attributes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries); var c = children.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (node.Attributes().Any(v => !a.Contains(v.Name.ToString(), StringComparer.Ordinal)) || a.Any(v => node.Attribute(v) == null) ||
                node.Elements().Any(v => !c.Contains(v.Name.ToString(), StringComparer.Ordinal)) || c.Any(v => node.Elements(v).Count() != 1) ||
                node.Nodes().Any(n => !(n is XElement) && !(n is XText t && string.IsNullOrWhiteSpace(t.Value)))) throw new FormatException("Closed domain shape required.");
        }
    }
}
