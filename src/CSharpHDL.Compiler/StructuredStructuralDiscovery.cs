using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CSharpHDL.Compiler
{
    public static partial class SymbolElaborator
    {
        private sealed class RepeatFrame
        {
            public string Label;
            public int Index;
        }

        private sealed partial class Session
        {
            private void BuildStructuralField(Scope parent, IFieldSymbol field, SyntaxNode site, string key,
                AttributeData instanceAttribute, List<INamedTypeSymbol> ancestry)
            {
                var repeat = api.Attribute(field, "RepeatAttribute");
                var select = api.Attribute(field, "SelectAttribute");
                var attributes = field.GetAttributes();
                Reserve(Source(site, key), attributes.Length);
                var connect = attributes.Where(a => a.AttributeClass != null && api.IsType(a.AttributeClass, "ConnectAttribute")).ToArray();
                foreach (var attribute in new[] { instanceAttribute, repeat, select }.Concat(connect)) TrackAttribute(attribute, key);
                if (api.Attribute(field, "HardwareArrayAttribute") != null || api.Attribute(field, "InitialAttribute") != null || options.UsesMemoryCore && api.Attribute(field, "InitialZeroAttribute") != null)
                { Error("InvalidStructure", "Child declarations cannot carry storage-array or register initialization metadata.", site, key); return; }
                var name = instanceAttribute.ConstructorArguments.FirstOrDefault().Value as string ?? field.Name;
                if (!Segment(name)) { Error("InvalidStructure", "Instance name must be one identifier segment.", site, key); return; }
                var array = field.Type as IArrayTypeSymbol;
                var childType = (array == null ? field.Type : array.ElementType) as INamedTypeSymbol;
                if (childType == null || array != null && (array.Rank != 1 || array.ElementType is IArrayTypeSymbol) || (array != null) != (repeat != null))
                { Error("InvalidStructure", "Repeat requires an uninitialized one-dimensional child array; scalar children cannot repeat.", site, key); return; }
                int start = 0, count = 1, step = 1; string label = field.Name, branch = null; bool selected = true;
                if (repeat != null)
                {
                    var args = repeat.ConstructorArguments;
                    if (args.Length != 4 || !(args[0].Value is int) || !(args[1].Value is int) || !(args[2].Value is int) ||
                        args[3].Value != null && !(args[3].Value is string))
                    { Error("InvalidStructure", "Repeat arguments must be bound Int32 constants and an optional identifier label.", site, key); return; }
                    start = (int)args[0].Value; count = (int)args[1].Value; step = (int)args[2].Value;
                    label = (string)args[3].Value ?? field.Name;
                    if (count < 0 || step == 0 || !Segment(label))
                    { Error("InvalidStructure", "Repeat requires a nonnegative count, nonzero step and identifier label.", site, key); return; }
                    long last = (long)start + (long)(count == 0 ? 0 : count - 1) * step;
                    if (last < int.MinValue || last > int.MaxValue)
                    { Error("InvalidStructure", "Every actual Repeat index must fit checked Int32 arithmetic.", site, key); return; }
                }
                if (select != null)
                {
                    var args = select.ConstructorArguments;
                    if (args.Length != 2 || !(args[0].Value is bool) || !(args[1].Value is string) || !Segment((string)args[1].Value))
                    { Error("InvalidStructure", "Select requires a bound Boolean constant and identifier branch label.", site, key); return; }
                    selected = (bool)args[0].Value; branch = (string)args[1].Value;
                }
                // Even an inactive field binds genuine closed module/width and metadata syntax. Its body is never traversed.
                if (!ValidateChildDeclaration(childType, site, key)) return;
                foreach (var attribute in connect)
                {
                    var args = attribute.ConstructorArguments;
                    ReserveCopy(null, parent.Repeats.Count + (repeat == null ? 0L : 1L));
                    var labels = parent.Repeats.Select(r => r.Label).Concat(repeat == null ? Enumerable.Empty<string>() : new[] { label }).ToArray();
                    if (args.Length != 2 || !(args[0].Value is string) || !(args[1].Value is string) ||
                        !EndpointSyntax((string)args[0].Value, labels) || !EndpointSyntax((string)args[1].Value, labels))
                    { Error("InvalidStructure", "Connect requires two finite declared endpoint paths.", attribute.ApplicationSyntaxReference?.GetSyntax(token) ?? site, key); return; }
                }
                var owner = instances.Single(i => i.Instance == parent.Path);
                string selectId = null, repeatId = null;
                string[] selectBindings = MetadataBindings(select), repeatBindings = MetadataBindings(repeat);
                if (select != null)
                {
                    var source = Source(select.ApplicationSyntaxReference?.GetSyntax(token) ?? site, key);
                    selectId = StructuredIdentity.Construct(parent.Path, key, StructuredConstructKind.Select, branch);
                    ReserveCopy(source, 2L + selectBindings.Length); constructs.Add(new StructuredConstruct(selectId, owner.Id, key, StructuredConstructKind.Select, branch, source));
                    evaluations.Add(new StructuredConstructEvaluation(selectId, condition: selected, selectedBranch: selected ? branch : null, bindingIds: selectBindings));
                }
                if (repeat != null)
                {
                    if (selected && count > 256 - arrayLength)
                    { Error("ResourceLimit", "Aggregate active storage-array and Repeat length exceeds the profile cap.", site, key); return; }
                    if (selected && count > options.MaxInstances - instances.Count)
                    { Error("ResourceLimit", "Repeated children exceed the configured active instance cap.", site, key); return; }
                    if (selected) arrayLength += count;
                    var source = Source(repeat.ApplicationSyntaxReference?.GetSyntax(token) ?? site, key);
                    repeatId = StructuredIdentity.Construct(parent.Path, key, StructuredConstructKind.Repeat, label);
                    ReserveCopy(source, 2L + 2L * (selected ? count : 0) + repeatBindings.Length);
                    var indices = selected ? Enumerable.Range(0, count).Select(i => checked((int)((long)start + (long)i * step))).ToArray() : new int[0];
                    constructs.Add(new StructuredConstruct(repeatId, owner.Id, key, StructuredConstructKind.Repeat, label, source));
                    evaluations.Add(new StructuredConstructEvaluation(repeatId, start: start, count: count, step: step, indices: indices, bindingIds: repeatBindings));
                    if (selected) parent.RepeatedChildren.Add(field.Name, new Dictionary<int, Scope>());
                }
                if (!selected) return;
                for (int ordinal = 0; ordinal < count; ordinal++)
                {
                    token.ThrowIfCancellationRequested();
                    int index = checked((int)((long)start + (long)ordinal * step));
                    ReserveCopy(null, (long)parent.ContextIds.Count + parent.BindingIds.Count + parent.Repeats.Count + ancestry.Count + 1L);
                    var contextIds = parent.ContextIds.ToList(); var bindings = parent.BindingIds.ToList(); var frames = parent.Repeats.ToList();
                    string segment = name;
                    if (repeat != null)
                    {
                        segment += "~b~" + label + "~i~" + IndexText(index);
                        string id = StructuredIdentity.Context(repeatId, contextIds.LastOrDefault(), index: index);
                        ReserveCopy(Source(site, key), 4L + 2L * repeatBindings.Length); contexts.Add(new StructuredOriginContext(id, repeatId, contextIds.LastOrDefault(), index: index, bindingIds: repeatBindings));
                        contextIds.Add(id); bindings.AddRange(repeatBindings); frames.Add(new RepeatFrame { Label = label, Index = index });
                    }
                    if (select != null)
                    {
                        segment += "~s~" + branch;
                        string id = StructuredIdentity.Context(selectId, contextIds.LastOrDefault(), selectedBranch: branch);
                        ReserveCopy(Source(site, key), 2L + 2L * selectBindings.Length); contexts.Add(new StructuredOriginContext(id, selectId, contextIds.LastOrDefault(), selectedBranch: branch, bindingIds: selectBindings));
                        contextIds.Add(id); bindings.AddRange(selectBindings);
                    }
                    var child = Build(childType, parent.Path + "/" + segment, ancestry.Concat(new[] { parent.Type }).ToList(), site, contextIds, bindings, frames);
                    if (child == null) continue;
                    if (repeat == null) parent.Children.Add(field.Name, child); else parent.RepeatedChildren[field.Name].Add(index, child);
                    foreach (var attribute in connect)
                    {
                        Reserve(Source(attribute.ApplicationSyntaxReference?.GetSyntax(token) ?? site, key));
                        pending.Add(new Pending { Parent = parent, Child = child, Attribute = attribute, Site = attribute.ApplicationSyntaxReference?.GetSyntax(token) ?? site });
                    }
                }
            }

            private bool ValidateChildDeclaration(INamedTypeSymbol type, SyntaxNode site, string key)
            {
                values.GuardType(type, Source(site, key));
                if (type.TypeKind != TypeKind.Class || type.BaseType?.SpecialType != SpecialType.System_Object || type.Interfaces.Length != 0 ||
                    type.IsAbstract || type.ContainingType != null || type.TypeArguments.Any(ContainsOpen) || api.Attribute(type, "ModuleAttribute") == null ||
                    type.DeclaringSyntaxReferences.Length == 0 || type.DeclaringSyntaxReferences.Any(r => !compilation.ContainsSyntaxTree(r.SyntaxTree) || !(r.GetSyntax(token) is ClassDeclarationSyntax)) ||
                    type.TypeParameters.Any(p => !p.HasValueTypeConstraint || !p.ConstraintTypes.Any(t => api.IsWidthInterface(t) || options.UsesMemoryCore && api.IsDepthInterface(t))))
                { Error("UnsupportedStructure", "Child fields require source-declared plain closed module types and width parameters.", site, key); return false; }
                foreach (var declaration in type.DeclaringSyntaxReferences)
                {
                    token.ThrowIfCancellationRequested();
                    Source(declaration.GetSyntax(token), ApiSymbols.DeclarationKey(type));
                }
                TrackAttribute(api.Attribute(type, "ModuleAttribute"), ApiSymbols.DeclarationKey(type));
                var temporary = new Scope { Type = type };
                ReserveCopy(null, type.TypeParameters.Length);
                for (int i = 0; i < type.TypeParameters.Length; i++) temporary.Parameters.Add(type.OriginalDefinition.TypeParameters[i], type.TypeArguments[i]);
                var previousScope = activeScope;
                if (options.UsesMemoryCore) activeScope = temporary;
                try
                {
                    foreach (var parameter in temporary.Parameters)
                    {
                        if (options.UsesMemoryCore && parameter.Key.ConstraintTypes.Any(api.IsDepthInterface))
                        { if (!DepthValue(parameter.Value, site, true).HasValue) return false; }
                        else if (!Width(parameter.Value, temporary, site, true).HasValue) return false;
                    }
                    return true;
                }
                finally { activeScope = previousScope; }
            }

            private string[] MetadataBindings(AttributeData attribute)
            {
                if (attribute == null) return new string[0];
                var dependencies = AttributeDependencies(attribute);
                ReserveCopy(null, 2L * dependencies.Count);
                var bindings = dependencies.Select(k => StructuredIdentity.Binding("top", k)).ToArray();
                Array.Sort(bindings, StringComparer.Ordinal);
                return bindings;
            }
            private static string IndexText(int value) => value < 0 ? "n" + (-(long)value).ToString(CultureInfo.InvariantCulture) : "p" + value.ToString(CultureInfo.InvariantCulture);

            private bool EndpointSyntax(string path, IReadOnlyList<string> repeatLabels)
            {
                if (path == null || path.Length == 0) return false;
                options.ProductionBudget.Text(null, path);
                ReserveEndpointParts(path);
                foreach (var part in path.Split('.'))
                {
                    string name, index; if (!PathToken(part, out name, out index)) return false;
                    Reserve(null);
                    if (index == "$index" && repeatLabels.Count == 0) return false;
                    if (index != null && index.StartsWith("$index(", StringComparison.Ordinal) &&
                        repeatLabels.Count(label => label == index.Substring(7, index.Length - 8)) != 1) return false;
                }
                return true;
            }

            private void ReserveEndpointParts(string path)
            {
                int parts = 1;
                for (int i = 0; i < path.Length; i++)
                {
                    if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                    if (path[i] == '.') parts++;
                }
                // Reserve the complete split before it allocates its array and substring entries.
                Reserve(null, parts);
            }

            private static bool PathToken(string text, out string name, out string index)
            {
                int bracket = text.IndexOf('['); name = bracket < 0 ? text : text.Substring(0, bracket); index = null;
                if (!Segment(name)) return false;
                if (bracket < 0) return true;
                if (!text.EndsWith("]", StringComparison.Ordinal)) return false;
                index = text.Substring(bracket + 1, text.Length - bracket - 2);
                if (index == "$index") return true;
                if (index.StartsWith("$index(", StringComparison.Ordinal) && index.EndsWith(")", StringComparison.Ordinal))
                    return Segment(index.Substring(7, index.Length - 8));
                int number;
                return int.TryParse(index, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number) && index == number.ToString(CultureInfo.InvariantCulture);
            }

            private static bool PathPart(string text, Scope environment, out string name, out int? index)
            {
                string token; index = null; if (!PathToken(text, out name, out token)) return false;
                if (token == null) return true;
                if (!token.StartsWith("$", StringComparison.Ordinal)) { index = int.Parse(token, CultureInfo.InvariantCulture); return true; }
                if (token == "$index")
                { if (environment.Repeats.Count == 0) return false; index = environment.Repeats[environment.Repeats.Count - 1].Index; return true; }
                string label = token.Substring(7, token.Length - 8); RepeatFrame match = null;
                foreach (var frame in environment.Repeats)
                    if (frame.Label == label) { if (match != null) return false; match = frame; }
                if (match == null) return false;
                index = match.Index; return true;
            }
        }
    }
}
