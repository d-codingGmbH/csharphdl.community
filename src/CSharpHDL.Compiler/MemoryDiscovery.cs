using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpHDL.Compiler
{
    public static partial class SymbolElaborator
    {
        private sealed class MemoryPending
        {
            internal Scope Scope; internal IFieldSymbol Field; internal SyntaxNode Site; internal string Key;
        }
        private sealed partial class Session
        {
            private Scope activeScope;
            private readonly List<MemoryDepthBinding> depths = new List<MemoryDepthBinding>();
            private readonly List<MemoryPending> memoryPending = new List<MemoryPending>();
            private readonly List<MemoryDefinition> memories = new List<MemoryDefinition>();
            private readonly List<MemoryReadPort> readPorts = new List<MemoryReadPort>();
            private readonly List<MemoryWritePort> writePorts = new List<MemoryWritePort>();
            private readonly List<MemoryImage> images = new List<MemoryImage>();
            private readonly List<MemoryFifoContract> fifos = new List<MemoryFifoContract>();
            private long memoryBits, memoryWords, imageBits, imageWords, unpackedImageBits, unpackedImageWords;
            private int maximumWordWidth;

            private ITypeSymbol CloseM16(ITypeSymbol type, IReadOnlyDictionary<ITypeParameterSymbol, ITypeSymbol> parameters, int depth = 0)
            {
                token.ThrowIfCancellationRequested(); Reserve(null);
                if (depth >= 128) throw new StructuredProductionLimitException(new FrontendFinding("ResourceLimit", "Closed memory type nesting exceeds its finite cap.", null));
                if (type is ITypeParameterSymbol parameter && parameters.TryGetValue(parameter, out var value)) return value;
                if (type is INamedTypeSymbol named && named.IsGenericType)
                    return named.OriginalDefinition.Construct(named.TypeArguments.Select(a => CloseM16(a, parameters, depth + 1)).ToArray());
                return type;
            }
            private int? DepthValue(ITypeSymbol type, SyntaxNode site, bool report)
            {
                var marker = type as INamedTypeSymbol;
                var attribute = marker == null ? null : api.Attribute(marker, "MemoryDepthAttribute");
                if (marker == null || marker.TypeKind != TypeKind.Struct || marker.IsGenericType || !marker.IsReadOnly ||
                    marker.Interfaces.Length != 1 || !api.IsDepthInterface(marker.Interfaces[0]) || marker.GetMembers().Any(m => !m.IsImplicitlyDeclared) ||
                    marker.DeclaringSyntaxReferences.Length == 0 || marker.DeclaringSyntaxReferences.Any(r => !compilation.ContainsSyntaxTree(r.SyntaxTree)) ||
                    attribute == null || attribute.ConstructorArguments.Length != 1 || !(attribute.ConstructorArguments[0].Value is int count) || count < 1)
                { if (report) Error("InvalidMemoryDeclaration", "Depth requires an empty nongeneric readonly source struct with genuine MemoryDepth metadata and IMemoryDepth.", site, ApiSymbols.TypeKey(type)); return null; }
                if (count > MemoryLimits.MaximumDepth)
                {
                    if (report) Error("ResourceLimit", FormattableString.Invariant($"Memory depth {count} exceeds {MemoryLimits.MaximumDepth}."), site, ApiSymbols.TypeKey(type));
                    return null;
                }
                foreach (var declaration in marker.DeclaringSyntaxReferences) Source(declaration.GetSyntax(token), ApiSymbols.DeclarationKey(marker));
                TrackAttribute(attribute, ApiSymbols.DeclarationKey(marker));
                return count;
            }
            private MemoryDepthBinding Depth(ITypeSymbol type, string instance, string key, SyntaxNode site, bool report)
            {
                var count = DepthValue(type, site, report); if (!count.HasValue) return null;
                var previous = depths.FirstOrDefault(d => d.Instance == instance && d.Key == key);
                if (previous != null) return previous;
                var at = Source(site, key); var attribute = api.Attribute(type, "MemoryDepthAttribute");
                var declarations = AttributeDependencies(attribute);
                ReserveCopy(at, declarations.Count + 1L);
                var dependencies = declarations.Select(k => StructuredIdentity.Binding("top", k)).ToList();
                // A closed generic child forwards the actual same D from its nearest real ancestor.
                MemoryDepthBinding ancestor = null; string argumentKey = ApiSymbols.TypeKey(type);
                ReserveCopy(at, depths.Count);
                foreach (var candidate in depths)
                {
                    token.ThrowIfCancellationRequested();
                    if (candidate.Instance != instance && instance.StartsWith(candidate.Instance + "/", StringComparison.Ordinal) &&
                        candidate.ArgumentDeclaration == argumentKey && (ancestor == null || candidate.Instance.Length > ancestor.Instance.Length)) ancestor = candidate;
                }
                if (ancestor != null) dependencies.Add(ancestor.Id);
                ReserveCopy(at, 1L + dependencies.Count); options.ProductionBudget.Text(at, key, ApiSymbols.TypeKey(type));
                string id = IrIdentity.Element(MemoryDepthBinding.ElementKind, instance, key);
                dependencies.Sort(StringComparer.Ordinal);
                var result = new MemoryDepthBinding(instance, key, at, count.Value, ApiSymbols.TypeKey(type), StructuredIdentity.Origin(id, key), dependencies);
                depths.Add(result); return result;
            }
            private MemoryDepthBinding FindDepth(ITypeSymbol marker, Scope scope, SyntaxNode site, string key)
                => depths.FirstOrDefault(d => d.Instance == scope.Path && d.ArgumentDeclaration == ApiSymbols.TypeKey(marker)) ?? Depth(marker, scope.Path, key, site, true);
            private int? ComputedWidth(ITypeSymbol type, SyntaxNode site, bool report)
            {
                if (!options.UsesMemoryCore || !(type is INamedTypeSymbol named) || !(api.IsType(type, "DepthAddress`1") || api.IsType(type, "DepthCount`1"))) return null;
                if (activeScope == null) return null;
                var marker = CloseM16(named.TypeArguments[0], activeScope.Parameters);
                var value = DepthValue(marker, site, report); if (!value.HasValue) return null;
                if (activeScope.Path != null)
                    FindDepth(marker, activeScope, site, ApiSymbols.DeclarationKey(activeScope.Type) + "/depth/" + ApiSymbols.TypeKey(marker));
                int limit = api.IsType(type, "DepthCount`1") ? value.Value + 1 : value.Value;
                int width = 1; while ((1 << width) < limit) width++;
                return width;
            }
            private bool MemoryField(Scope scope, IFieldSymbol field, SyntaxNode site, string key)
            {
                bool memory = api.IsType(field.Type, "Ram`2") || api.IsType(field.Type, "Rom`2");
                var ports = api.Attribute(field, "MemoryPortsAttribute"); var image = api.Attribute(field, "MemoryImageAttribute");
                if (!memory)
                {
                    if (ports != null || image != null) { Error("InvalidMemoryDeclaration", "Memory metadata belongs only to a genuine Ram/Rom field.", site, key); return true; }
                    return false;
                }
                if (api.Attribute(field, "InstanceAttribute") != null || api.Attribute(field, "HardwareArrayAttribute") != null ||
                    api.Attribute(field, "InitialAttribute") != null || api.Attribute(field, "InitialZeroAttribute") != null ||
                    api.Attribute(field, "RepeatAttribute") != null || api.Attribute(field, "SelectAttribute") != null || api.Attribute(field, "ConnectAttribute") != null)
                { Error("UnsupportedMemoryPattern", "Memory handles admit only MemoryPorts and optional MemoryImage metadata.", site, key); return true; }
                int maximum = options.IsM17 ? MemoryLimits.MaximumNativeMemories : MemoryLimits.MaximumLegacyMemories;
                if (memoryPending.Count >= maximum)
                { Error("ResourceLimit", FormattableString.Invariant($"Memory declaration count exceeds {maximum}."), site, key); return true; }
                TrackAttribute(ports, key); TrackAttribute(image, key);
                Reserve(Source(site, key)); memoryPending.Add(new MemoryPending { Scope = scope, Field = field, Site = site, Key = key });
                return true;
            }
            private IrStorage MemoryEndpoint(MemoryPending item, string name, SyntaxNode site)
            {
                if (name == null || !Segment(name)) { Error("InvalidMemoryDeclaration", "Memory endpoints are direct same-instance field identifiers.", site, item.Key); return null; }
                var match = item.Scope.Fields.Where(p => p.Key.Name == name).Select(p => p.Value).ToArray();
                if (match.Length != 1) { Error("InvalidMemoryDeclaration", "Memory endpoint must name one actual scalar field in this instance.", site, item.Key); return null; }
                return match[0];
            }
            private void CompleteMemories()
            {
                var ceiling = options.IsM17 ? MemoryLimits.LargeNativeAggregate : MemoryLimits.Expanded;
                foreach (var item in memoryPending)
                {
                    token.ThrowIfCancellationRequested(); activeScope = item.Scope;
                    var tokenType = (INamedTypeSymbol)CloseM16(item.Field.Type, item.Scope.Parameters);
                    var shape = values.Resolve(api.TypeSymbol("Bits`1").Construct(tokenType.TypeArguments[0]), item.Scope.Parameters, item.Site, true);
                    var depth = FindDepth(tokenType.TypeArguments[1], item.Scope, item.Site, item.Key + "/depth");
                    if (shape == null || depth == null) continue;
                    if (shape.PackedType.Width > MemoryLimits.MaximumWordWidth)
                    {
                        Error("ResourceLimit", FormattableString.Invariant($"Memory word width {shape.PackedType.Width} exceeds {MemoryLimits.MaximumWordWidth}."), item.Site, item.Key);
                        continue;
                    }
                    var words = memoryWords + depth.Depth;
                    var bits = memoryBits + (long)depth.Depth * shape.PackedType.Width;
                    if (words > ceiling.MaxWordSlots || bits > ceiling.MaxMemoryBits)
                    {
                        Error("ResourceLimit", FormattableString.Invariant($"Memory capacity would reach {words} words and {bits} bits. Limits are {ceiling.MaxWordSlots} words and {ceiling.MaxMemoryBits} bits."), item.Site, item.Key);
                        continue;
                    }
                    maximumWordWidth = Math.Max(maximumWordWidth, shape.PackedType.Width);
                    memoryWords += depth.Depth; memoryBits += (long)depth.Depth * shape.PackedType.Width;
                    var attribute = api.Attribute(item.Field, "MemoryPortsAttribute");
                    var at = attribute?.ApplicationSyntaxReference?.GetSyntax(token) ?? item.Site;
                    if (attribute == null || attribute.ConstructorArguments.Length != 5 || attribute.ConstructorArguments.Any(a => !(a.Value is string)))
                    { Error("InvalidMemoryDeclaration", "MemoryPorts requires all five genuine source-constant endpoint arguments.", at, item.Key); continue; }
                    var names = attribute.NamedArguments.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                    bool ram = api.IsType(tokenType, "Ram`2");
                    string[] writeNames = { "WriteEnable", "WriteAddress", "WriteData", "Collision" };
                    if (ram ? writeNames.Any(n => !names.ContainsKey(n)) : writeNames.Any(names.ContainsKey))
                    { Error("UnsupportedMemoryPattern", "RAM requires explicit write endpoints and Collision; ROM forbids them.", at, item.Key); continue; }
                    var endpoints = attribute.ConstructorArguments.Select(a => MemoryEndpoint(item, a.Value as string, at)).ToArray();
                    var write = ram ? writeNames.Take(3).Select(n => MemoryEndpoint(item, names[n].Value as string, at)).ToArray() : new IrStorage[0];
                    if (endpoints.Any(e => e == null) || write.Any(e => e == null)) continue;
                    MemoryCollisionPolicy? mode = null;
                    if (ram)
                    {
                        if (!(names["Collision"].Value is int number) || number < 0 || number > 2)
                        { Error("UnsupportedMemoryPattern", "Collision requires a genuine supported MemoryCollisionMode constant.", at, item.Key); continue; }
                        mode = (MemoryCollisionPolicy)number;
                    }
                    var q = endpoints[4];
                    var qField = item.Scope.Fields.Single(p => p.Value.Id == q.Id).Key;
                    if (api.Attribute(qField, "InitialZeroAttribute") != null || api.Attribute(qField, "InitialAttribute") != null)
                    { Error("InvalidInitialization", "Memory-owned readQ cannot carry scalar initialization.", at, item.Key); continue; }
                    var source = Source(item.Site, item.Key); var portSource = Source(at, item.Key);
                    string memoryId = IrIdentity.Element(MemoryDefinition.ElementKind, item.Scope.Path, item.Key);
                    string readKey = item.Key + "/read", writeKey = item.Key + "/write", imageKey = item.Key + "/image";
                    string readId = IrIdentity.Element(MemoryReadPort.ElementKind, item.Scope.Path, readKey), writeId = ram ? IrIdentity.Element(MemoryWritePort.ElementKind, item.Scope.Path, writeKey) : null;
                    string imageId = IrIdentity.Element(MemoryImage.ElementKind, item.Scope.Path, imageKey);
                    ReserveCopy(source, ram ? 4 : 3);
                    memories.Add(new MemoryDefinition(item.Scope.Path, item.Key, source, ram ? MemoryKind.Ram : MemoryKind.Rom, shape.TypeId,
                        depth.Depth, depth.Id, imageId, readId, writeId, StructuredIdentity.Origin(memoryId, item.Key)));
                    readPorts.Add(new MemoryReadPort(item.Scope.Path, readKey, portSource, memoryId, endpoints[0].Id, endpoints[1].Id, endpoints[2].Id, endpoints[3].Id, q.Id,
                        collisionMode: mode, originId: StructuredIdentity.Origin(readId, readKey)));
                    if (ram) writePorts.Add(new MemoryWritePort(item.Scope.Path, writeKey, portSource, memoryId, endpoints[0].Id, endpoints[1].Id, write[0].Id, write[1].Id, write[2].Id, StructuredIdentity.Origin(writeId, writeKey)));
                    ReadImage(item, depth, shape.PackedType.Width, memoryId, imageKey, imageId, ram);
                }
                foreach (var scope in scopes.Values)
                {
                    var attribute = api.Attribute(scope.Type, "FifoContractAttribute"); if (attribute == null) continue;
                    var at = attribute.ApplicationSyntaxReference?.GetSyntax(token);
                    if (attribute.ConstructorArguments.Length != 3 || attribute.ConstructorArguments.Any(a => !(a.Value is string)))
                    { Error("InvalidConfiguration", "FifoContract requires genuine constant memory and stream names.", at, ApiSymbols.DeclarationKey(scope.Type)); continue; }
                    string name = (string)attribute.ConstructorArguments[0].Value;
                    var memory = memories.SingleOrDefault(m => m.Instance == scope.Path && m.Key == ApiSymbols.DeclarationKey(scope.Type) + "." + name);
                    if (memory == null) { Error("InvalidMemoryDeclaration", "FifoContract requires its actual same-instance RAM field.", at, ApiSymbols.DeclarationKey(scope.Type)); continue; }
                    var pendingItem = new MemoryPending { Scope = scope, Key = memory.Key };
                    var named = attribute.NamedArguments.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                    var flush = MemoryEndpoint(pendingItem, named.TryGetValue("Flush", out var f) ? f.Value as string : null, at);
                    var abort = MemoryEndpoint(pendingItem, named.TryGetValue("Abort", out var abortArgument) ? abortArgument.Value as string : null, at);
                    if (flush == null || abort == null) continue;
                    string input = attribute.ConstructorArguments[1].Value as string, output = attribute.ConstructorArguments[2].Value as string;
                    if (!Segment(input) || !Segment(output)) { Error("InvalidConfiguration", "FIFO stream names are direct identifiers.", at, memory.Key); continue; }
                    var owner = scope.Instance; var read = readPorts.Single(r => r.MemoryId == memory.Id);
                    string key = ApiSymbols.DeclarationKey(scope.Type) + "/fifo-contract/" + input + "/" + output;
                    string id = IrIdentity.Element(MemoryFifoContract.ElementKind, scope.Path, key);
                    Reserve(Source(at, ApiSymbols.DeclarationKey(scope.Type)));
                    fifos.Add(new MemoryFifoContract(scope.Path, key, Source(at, ApiSymbols.DeclarationKey(scope.Type)), owner.Id, memory.Id,
                        IrIdentity.Element("stream", scope.Path, input), IrIdentity.Element("stream", scope.Path, output), read.ResetId, flush.Id, abort.Id, memory.Depth,
                        originId: StructuredIdentity.Origin(id, key)));
                }
            }
            private void ReadImage(MemoryPending item, MemoryDepthBinding depth, int width, string memoryId, string key, string id, bool ram)
            {
                var attribute = api.Attribute(item.Field, "MemoryImageAttribute");
                if (attribute == null)
                {
                    if (!ram) { Error("InvalidMemoryImage", "ROM requires a complete constant MemoryImage.", item.Site, item.Key); return; }
                    images.Add(new MemoryImage(item.Scope.Path, key, Source(item.Site, item.Key), memoryId, MemoryImagePolicy.ProfileDefaultX, originId: StructuredIdentity.Origin(id, key))); return;
                }
                var syntax = attribute.ApplicationSyntaxReference?.GetSyntax(token) as AttributeSyntax;
                if (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Kind != TypedConstantKind.Array || attribute.ConstructorArguments[0].IsNull)
                { Error("InvalidMemoryImage", "MemoryImage requires a complete source-constant word list.", syntax, item.Key); return; }
                var words = attribute.ConstructorArguments[0].Values;
                if (syntax?.ArgumentList == null)
                { Error("InvalidMemoryImage", "MemoryImage has exactly depth source-constant words, without fill or truncation.", syntax, item.Key); return; }
                var sourceArguments = syntax.ArgumentList.Arguments;
                int argumentCount = sourceArguments.Count;
                IEnumerable<ExpressionSyntax> argumentSequence = sourceArguments.Select(a => a.Expression);
                if (argumentCount == 1 && sourceArguments[0].Expression is ArrayCreationExpressionSyntax array)
                { argumentCount = array.Initializer?.Expressions.Count ?? 0; argumentSequence = array.Initializer == null ? Enumerable.Empty<ExpressionSyntax>() : array.Initializer.Expressions; }
                else if (argumentCount == 1 && sourceArguments[0].Expression is ImplicitArrayCreationExpressionSyntax inferred)
                { argumentCount = inferred.Initializer.Expressions.Count; argumentSequence = inferred.Initializer.Expressions; }
                if (argumentCount != words.Length)
                { Error("InvalidMemoryImage", "MemoryImage has exactly depth source-constant words, without fill or truncation.", syntax, item.Key); return; }
                if (options.IsM17 && words.Length > 0 && words[0].Value is string first && first.StartsWith(MemoryImagePage.Prefix, StringComparison.Ordinal))
                {
                    ReadImagePages(item, depth.Depth, width, memoryId, key, id, syntax, words.Select(w => w.Value as string), argumentSequence);
                    return;
                }
                if (words.Length != depth.Depth)
                { Error("InvalidMemoryImage", "MemoryImage has exactly depth source-constant words, without fill or truncation.", syntax, item.Key); return; }
                long bits = (long)words.Length * width;
                var ceiling = options.IsM17 ? MemoryLimits.LargeNativeAggregate : MemoryLimits.Expanded;
                if (unpackedImageWords + words.Length > MemoryLimits.MaximumImageWords || unpackedImageBits + bits > MemoryLimits.MaximumBits ||
                    imageWords + words.Length > ceiling.MaxImageWords || imageBits + bits > ceiling.MaxImageBits)
                { Error("ResourceLimit", "Image word/bit totals exceed their finite caps.", syntax, item.Key); return; }
                unpackedImageWords += words.Length; unpackedImageBits += bits;
                imageWords += words.Length; imageBits += bits;
                ReserveCopy(Source(syntax, item.Key), 4L * words.Length);
                var arguments = argumentSequence.ToArray();
                var text = new List<string>(); var uses = new List<IrSource>(); var bindings = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < words.Length; i++)
                {
                    token.ThrowIfCancellationRequested(); string value = words[i].Value as string;
                    if (value == null || value.Length != width || value.Any(c => "01XZ".IndexOf(c) < 0))
                    { Error("InvalidMemoryImage", "Each image word has exactly the unsigned word width and uppercase01XZ.", arguments[i], item.Key); return; }
                    options.ProductionBudget.Text(Source(arguments[i], item.Key), value); text.Add(value);
                    var operation = compilation.GetSemanticModel(arguments[i].SyntaxTree).GetOperation(arguments[i], token);
                    while (operation is IConversionOperation conversion && conversion.OperatorMethod == null) operation = conversion.Operand;
                    var field = operation as IFieldReferenceOperation;
                    bool direct = field != null && field.Field.IsConst && field.Field.DeclaringSyntaxReferences.Any(r => compilation.ContainsSyntaxTree(r.SyntaxTree));
                    string declaration = direct ? ApiSymbols.DeclarationKey(field.Field) : item.Key;
                    var dependencyDeclarations = ConstantDependencies(operation);
                    ReserveCopy(Source(arguments[i], item.Key), dependencyDeclarations.Count());
                    var dependencies = dependencyDeclarations.OrderBy(d => d, StringComparer.Ordinal).ToArray();
                    if (!direct && dependencies.Length != 0)
                    {
                        // This is a source-bound argument evaluation, not a claimed C# const declaration.
                        // Field/address identity remains stable when its value, text or source file changes.
                        declaration = item.Key + "/image-word/" + i.ToString(CultureInfo.InvariantCulture);
                        if (!constants.ContainsKey(declaration))
                        {
                            var use = Source(arguments[i], declaration);
                            ReserveCopy(use, 1L + dependencies.Length); options.ProductionBudget.Text(use, declaration, value);
                            constants.Add(declaration, new ElaboratedConstant(declaration, "ImageWord" + i.ToString(CultureInfo.InvariantCulture),
                                StructuredBindingKind.String, value, use, dependencies));
                        }
                        AddConstantClosure(declaration, bindings);
                    }
                    else foreach (var dependency in dependencies) AddConstantClosure(dependency, bindings);
                    uses.Add(Source(arguments[i], declaration));
                }
                ReserveCopy(Source(syntax, item.Key), 3L * bindings.Count + text.Count + uses.Count);
                images.Add(new MemoryImage(item.Scope.Path, key, Source(syntax, item.Key), memoryId, MemoryImagePolicy.ExplicitWords, text, uses,
                    bindings.OrderBy(x => x, StringComparer.Ordinal), StructuredIdentity.Origin(id, key)));
            }
            private void ReadImagePages(MemoryPending item, int depth, int width, string memoryId, string key, string id,
                AttributeSyntax syntax, IEnumerable<string> values, IEnumerable<ExpressionSyntax> arguments)
            {
                var ceiling = MemoryLimits.LargeNativeAggregate;
                if (imageWords + depth > ceiling.MaxImageWords || imageBits + (long)depth * width > ceiling.MaxImageBits)
                { Error("ResourceLimit", "Image word/bit totals exceed their finite caps.", syntax, item.Key); return; }
                var pages = new List<MemoryImagePage>();
                int words = 0;
                foreach (var entry in arguments.Zip(values, (argument, value) => (Argument: argument, Value: value)))
                {
                    token.ThrowIfCancellationRequested();
                    var source = Source(entry.Argument, item.Key);
                    if (!(entry.Argument is LiteralExpressionSyntax literal) || !literal.IsKind(SyntaxKind.StringLiteralExpression))
                    { Error("InvalidMemoryImage", "Each packed image page must be an original source string literal.", entry.Argument, item.Key); return; }
                    var page = MemoryImagePage.Parse(entry.Value, source);
                    if (page.Width != width || page.Count != Math.Min(MemoryImagePage.WordsPerPage, depth - words))
                    { Error("InvalidMemoryImage", "Packed pages must exactly cover the declared image in address order.", entry.Argument, item.Key); return; }
                    ReserveCopy(source, 1);
                    options.ProductionBudget.Text(source, page.Text);
                    pages.Add(page); words += page.Count;
                }
                if (words != depth)
                { Error("InvalidMemoryImage", "Packed pages must exactly cover the declared depth.", syntax, item.Key); return; }
                imageWords += words; imageBits += (long)words * width;
                images.Add(MemoryImage.FromPages(item.Scope.Path, key, Source(syntax, item.Key), memoryId, pages,
                    StructuredIdentity.Origin(id, key), id, new NativeLimits(), token));
            }
            private void AddConstantClosure(string declaration, HashSet<string> result)
            {
                var work = new Stack<string>(); work.Push(declaration);
                while (work.Count != 0)
                {
                    token.ThrowIfCancellationRequested(); Reserve(null); string next = work.Pop();
                    if (!result.Add(StructuredIdentity.Binding("top", next))) continue;
                    if (constants.TryGetValue(next, out var constant)) foreach (var dependency in constant.DependencyDeclarations) { Reserve(null); work.Push(dependency); }
                }
            }
            private MemoryModelMetadata MemoryCatalog()
            {
                var legacy = new MemoryLimits();
                bool expanded = maximumWordWidth > legacy.MaxWordWidth || memoryWords > legacy.MaxWordSlots || memoryBits > legacy.MaxMemoryBits ||
                    imageWords > legacy.MaxImageWords || imageBits > legacy.MaxImageBits ||
                    depths.Any(d => d.Depth > legacy.MaxMemoryDepth) || fifos.Any(f => f.Capacity > legacy.MaxFifoDepth);
                bool large = memoryWords > MemoryLimits.MaximumWordSlots || memoryBits > MemoryLimits.MaximumBits ||
                    imageWords > MemoryLimits.MaximumImageWords || imageBits > MemoryLimits.MaximumBits || images.Any(i => i.Pages.Count != 0);
                var native = large ? MemoryLimits.LargeNativeAggregate : expanded ? MemoryLimits.ExpandedForNativeComposition : null;
                if (options.IsM17 && (memories.Count > legacy.MaxMemories || readPorts.Count + writePorts.Count > legacy.MaxPorts))
                    native = (native ?? MemoryLimits.ExpandedForNativeComposition).WithExpandedNativeCatalog();
                return options.IsM17 ? new MemoryModelMetadata(memories, readPorts, writePorts, images, fifos, depths, native, new NativeLimits(), token)
                    : new MemoryModelMetadata(memories, readPorts, writePorts, images, fifos, depths, expanded ? MemoryLimits.Expanded : legacy);
            }
        }
    }
}
