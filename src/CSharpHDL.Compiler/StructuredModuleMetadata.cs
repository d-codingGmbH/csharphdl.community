using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CSharpHDL.Compiler
{
    // Ephemeral Roslyn binding context. Only closed, source-bound neutral records escape.
    internal static class StructuredModuleMetadata
    {
        internal static StructuredDeclaredCatalog Read(CSharpCompilation compilation, ElaboratedDesign design,
            StructuredDeclaredCatalog catalog, ElaborationOptions options, ICollection<FrontendFinding> findings, CancellationToken token)
            => new Reader(compilation, design, catalog, options, findings, token).Run();

        private sealed class InvalidMetadata : Exception
        {
            internal InvalidMetadata(FrontendFinding finding) : base(finding.Message) { Finding = finding; }
            internal FrontendFinding Finding { get; }
        }
        private sealed class Endpoint
        {
            internal string ValueId;
            internal IReadOnlyList<IrStorage> Leaves;
        }
        private sealed class Reader
        {
            private readonly CSharpCompilation compilation;
            private readonly ElaboratedDesign design;
            private readonly StructuredDeclaredCatalog catalog;
            private readonly ElaborationOptions options;
            private readonly ICollection<FrontendFinding> findings;
            private readonly CancellationToken token;
            private readonly ApiSymbols api;
            private readonly Dictionary<string, IrSourceFile> files;
            private readonly Dictionary<string, IrStorage> storage;
            private readonly Dictionary<string, StructuredTypeDefinition> types;
            private readonly List<StructuredStreamMetadata> streams = new List<StructuredStreamMetadata>();
            private readonly List<StructuredLatencyMetadata> latencies = new List<StructuredLatencyMetadata>();
            private readonly List<StructuredResourceMetadata> resources = new List<StructuredResourceMetadata>();
            private IrInstance owner;
            private IrSource at;

            internal Reader(CSharpCompilation compilation, ElaboratedDesign design, StructuredDeclaredCatalog catalog,
                ElaborationOptions options, ICollection<FrontendFinding> findings, CancellationToken token)
            {
                this.compilation = compilation; this.design = design; this.catalog = catalog ?? new StructuredDeclaredCatalog();
                this.options = options; this.findings = findings; this.token = token;
                api = ApiSymbols.Create(compilation, options.Profile);
                files = design.Sources.ToDictionary(f => f.Path, StringComparer.Ordinal);
                storage = design.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
                types = new Dictionary<string, StructuredTypeDefinition>(StringComparer.Ordinal);
                foreach (var type in this.catalog.Types) if (!types.ContainsKey(type.Id)) types.Add(type.Id, type);
            }
            internal StructuredDeclaredCatalog Run()
            {
                var wanted = new HashSet<string>(design.Instances.Select(i => i.Source.Declaration), StringComparer.Ordinal);
                var modules = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
                foreach (var tree in compilation.SyntaxTrees)
                foreach (var syntax in tree.GetRoot(token).DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(null);
                    var symbol = compilation.GetSemanticModel(tree).GetDeclaredSymbol(syntax, token);
                    if (symbol == null) continue;
                    var key = ApiSymbols.TypeKey(symbol.OriginalDefinition);
                    if (wanted.Contains(key) && !modules.ContainsKey(key)) modules.Add(key, symbol);
                }
                foreach (var instance in design.Instances)
                {
                    token.ThrowIfCancellationRequested(); owner = instance;
                    INamedTypeSymbol module;
                    if (!modules.TryGetValue(instance.Source.Declaration, out module))
                    {
                        findings.Add(new FrontendFinding("InvalidConfiguration", "Metadata owner has no current source module declaration.", instance.Source));
                        continue;
                    }
                    foreach (var attribute in module.GetAttributes())
                    {
                        token.ThrowIfCancellationRequested();
                        if (attribute.AttributeClass == null) continue;
                        bool stream = api.IsType(attribute.AttributeClass, "StreamAttribute");
                        bool latency = api.IsType(attribute.AttributeClass, "HardwareLatencyAttribute");
                        bool resource = api.IsType(attribute.AttributeClass, "HardwareResourceAttribute");
                        if (!stream && !latency && !resource) continue;
                        try
                        {
                            at = Source(attribute);
                            options.ProductionBudget.Reserve(at);
                            if (stream) Stream(attribute);
                            else if (latency) Latency(attribute);
                            else Resource(attribute);
                        }
                        catch (InvalidMetadata error) { findings.Add(error.Finding); }
                    }
                }
                return new StructuredDeclaredCatalog(streams: streams, latencies: latencies, resources: resources);
            }
            private IrSource Source(AttributeData attribute)
            {
                var syntax = attribute.ApplicationSyntaxReference?.GetSyntax(token);
                if (syntax == null) { at = owner.Source; throw Error("Module metadata requires its actual source attribute."); }
                string path;
                try { path = SourcePaths.Relative(syntax.SyntaxTree.FilePath, options.SourceRoot); }
                catch (ArgumentException) { at = owner.Source; throw Error("Module metadata source is outside the selected source root."); }
                IrSourceFile file;
                if (!files.TryGetValue(path, out file)) { at = owner.Source; throw Error("Module metadata source is absent from the current source catalog."); }
                return new IrSource(path, file.Hash, syntax.SpanStart, syntax.Span.Length, owner.Source.Declaration);
            }
            private InvalidMetadata Error(string message) => new InvalidMetadata(new FrontendFinding("InvalidConfiguration", message, at, ruleId: "M15-METADATA"));
            private string Text(object value, bool optional = false)
            {
                if (value == null && optional) return null;
                var text = value as string;
                if (string.IsNullOrEmpty(text) || text.Length > 4096 || text.Any(char.IsControl)) throw Error("Metadata names and endpoints require finite nonempty constant text.");
                options.ProductionBudget.Text(at, text);
                return text;
            }
            private int Number(object value, int minimum)
            {
                if (!(value is int number) || number < minimum) throw Error("Metadata integer is outside its declared constant range.");
                return number;
            }
            private object Argument(AttributeData attribute, int ordinal)
            {
                if (ordinal >= attribute.ConstructorArguments.Length || attribute.ConstructorArguments[ordinal].Kind == TypedConstantKind.Error)
                    throw Error("Metadata constructor arguments are incomplete.");
                return attribute.ConstructorArguments[ordinal].Value;
            }
            private object Named(AttributeData attribute, string name, object fallback = null)
            {
                foreach (var pair in attribute.NamedArguments) if (pair.Key == name) return pair.Value.Value;
                return fallback;
            }
            private static bool Identifier(string text)
                => !string.IsNullOrEmpty(text) && !char.IsDigit(text[0]) && text.All(c => char.IsLetterOrDigit(c) || c == '_' ||
                    CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.ConnectorPunctuation);
            private Endpoint Resolve(string text)
            {
                token.ThrowIfCancellationRequested();
                var parts = Text(text).Split('.');
                options.ProductionBudget.Reserve(at, parts.Length);
                if (parts.Length > 129) throw Error("Metadata endpoint exceeds the finite member-depth bound.");
                string first = parts[0]; int? index = null;
                int bracket = first.IndexOf('[');
                if (bracket >= 0)
                {
                    if (!first.EndsWith("]", StringComparison.Ordinal)) throw Error("Metadata index is malformed.");
                    string number = first.Substring(bracket + 1, first.Length - bracket - 2);
                    int parsed;
                    if (!int.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out parsed) || parsed.ToString(CultureInfo.InvariantCulture) != number)
                        throw Error("Metadata index must be canonical Int32 constant text.");
                    index = parsed; first = first.Substring(0, bracket);
                }
                if (!Identifier(first) || parts.Skip(1).Any(p => !Identifier(p))) throw Error("Metadata endpoint requires a declared field and literal member/index path.");
                var aggregates = catalog.Aggregates.Where(a => a.InstanceId == owner.Id && a.DeclarationKey.EndsWith("." + first, StringComparison.Ordinal)).ToArray();
                if (aggregates.Length > 1) throw Error("Metadata endpoint is ambiguous.");
                if (aggregates.Length == 0)
                {
                    var direct = design.Storage.Where(s => s.Instance == owner.Instance && s.Key.EndsWith("." + first, StringComparison.Ordinal)).ToArray();
                    if (parts.Length != 1 || index.HasValue || direct.Length != 1) throw Error("Metadata endpoint does not name an actual port value.");
                    return new Endpoint { ValueId = direct[0].Id, Leaves = direct };
                }
                var aggregate = aggregates[0];
                if (aggregate.Kind == StructuredAggregateKind.Array ? !index.HasValue || !aggregate.Indices.Contains(index.Value) : index.HasValue)
                    throw Error("Metadata array index is absent or outside the actual declared range.");
                StructuredTypeDefinition type;
                if (!types.TryGetValue(aggregate.TypeId, out type)) throw Error("Metadata value type is absent from the declared catalog.");
                string memberPath = "";
                foreach (var name in parts.Skip(1))
                {
                    if (type.Kind != StructuredTypeKind.Bundle) throw Error("Metadata member projection requires an actual bundle member.");
                    var members = type.BundleMembers.Where(m => m.Name == name).ToArray();
                    if (members.Length != 1 || !types.TryGetValue(members[0].TypeId, out type)) throw Error("Metadata bundle member is absent.");
                    memberPath = memberPath.Length == 0 ? name : memberPath + "." + name;
                }
                var leaves = aggregate.Leaves.Where(l => l.Index == index && (memberPath.Length == 0 || l.MemberPath == memberPath || l.MemberPath.StartsWith(memberPath + ".", StringComparison.Ordinal))).ToArray();
                if (leaves.Length == 0 || leaves.Any(l => !storage.ContainsKey(l.StorageId))) throw Error("Metadata value has no complete actual storage leaves.");
                return new Endpoint
                {
                    ValueId = type.Kind == StructuredTypeKind.Bundle || memberPath.Length == 0 && !index.HasValue
                        ? StructuredIdentity.AggregateValue(aggregate.Id, index, memberPath) : leaves.Length == 1 ? leaves[0].StorageId : throw Error("A scalar metadata value must resolve one leaf."),
                    Leaves = leaves.Select(l => storage[l.StorageId]).ToArray()
                };
            }
            private string Control(AttributeData attribute, string name, bool required)
            {
                var value = Text(Named(attribute, name), optional: !required);
                if (value == null) return null;
                var endpoint = Resolve(value);
                if (endpoint.Leaves.Count != 1 || endpoint.Leaves[0].Kind != IrStorageKind.Input || !endpoint.Leaves[0].Type.Equals(IrType.Logic))
                    throw Error("Metadata control must name an actual Logic4 Input in the same instance.");
                return endpoint.Leaves[0].Id;
            }
            private void Stream(AttributeData attribute)
            {
                var name = Text(Argument(attribute, 0));
                if (!Identifier(name)) throw Error("Stream name must be one identifier segment.");
                var direction = Number(Argument(attribute, 4), 0);
                if (direction > 1) throw Error("Stream direction must be Source or Sink.");
                var data = Resolve(Text(Argument(attribute, 1)));
                var valid = Resolve(Text(Argument(attribute, 2)));
                var ready = Resolve(Text(Argument(attribute, 3)));
                var forward = direction == 0 ? IrStorageKind.Output : IrStorageKind.Input;
                if (data.Leaves.Any(s => s.Kind != forward) || valid.Leaves.Count != 1 || ready.Leaves.Count != 1 ||
                    valid.Leaves[0].Kind != forward || ready.Leaves[0].Kind != (forward == IrStorageKind.Output ? IrStorageKind.Input : IrStorageKind.Output) ||
                    !valid.Leaves[0].Type.Equals(IrType.Logic) || !ready.Leaves[0].Type.Equals(IrType.Logic))
                    throw Error("Stream Data/Valid/Ready roles differ from their exact directions and Logic4 control types.");
                var clock = Control(attribute, "Clock", true); var reset = Control(attribute, "Reset", true);
                string streamId = IrIdentity.Element("stream", owner.Instance, name);
                var fifo = options.UsesMemoryCore ? design.MemoryMetadata?.FifoContracts.FirstOrDefault(f => f.InputStreamId == streamId || f.OutputStreamId == streamId) : null;
                int capacity = Number(Named(attribute, "Capacity", fifo == null ? 0 : fifo.Capacity), 0);
                int cycles = Number(Named(attribute, "LatencyCycles", fifo == null ? 0 : 1), 0);
                int interval = Number(Named(attribute, "InitiationInterval", 1), 1);
                if (fifo != null && (capacity != fifo.Capacity || cycles != 1 || interval != 1)) throw Error("Explicit FIFO stream capacity/latency/II contradicts its actual memory contract.");
                streams.Add(new StructuredStreamMetadata(streamId, name, owner.Id,
                    data.ValueId, valid.Leaves[0].Id, ready.Leaves[0].Id, (StructuredStreamDirection)direction, clock, reset, at,
                    Control(attribute, "Enable", false), Control(attribute, "Stall", false), Control(attribute, "Abort", false),
                    capacity, cycles, interval));
            }
            private void Latency(AttributeData attribute)
            {
                int cycles = Number(Argument(attribute, 0), 0); int interval = Number(Argument(attribute, 1), 1);
                var fifo = options.UsesMemoryCore ? design.MemoryMetadata?.FifoContracts.FirstOrDefault(f => f.InstanceId == owner.Id) : null;
                int capacity = Number(Named(attribute, "Capacity", fifo == null ? 0 : fifo.Capacity), 0);
                if (fifo != null && (capacity != fifo.Capacity || cycles != 1 || interval != 1)) throw Error("Explicit FIFO latency metadata contradicts its actual memory contract.");
                latencies.Add(new StructuredLatencyMetadata(owner.Id, cycles, interval, at,
                    Control(attribute, "Clock", cycles > 0), Control(attribute, "Reset", cycles > 0), Control(attribute, "Enable", false),
                    Control(attribute, "Stall", false), Control(attribute, "Abort", false), capacity));
            }
            private void Resource(AttributeData attribute)
            {
                string kind = Text(Argument(attribute, 0));
                if (kind != "logic" && kind != "dsp" && kind != "ram") throw Error("Resource kind must be logic, dsp or ram.");
                resources.Add(new StructuredResourceMetadata(owner.Id, kind, Number(Argument(attribute, 1), 0), at));
            }
        }
    }
}
