using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CSharpHDL.Compiler
{
    public static partial class SymbolElaborator
    {
        internal static ElaborationResult DiscoverRegisters(CSharpCompilation compilation, string root,
            ElaborationOptions options, System.Threading.CancellationToken token, out IReadOnlyList<NativeBankPlan> banks)
        {
            var session = new Session(compilation, options, token, true);
            var result = session.Run(root); banks = session.RegisterBanks.AsReadOnly(); return result;
        }
        private sealed partial class Session
        {
            private static readonly string[] BusRoles = { "Clock", "Reset", "RequestValid", "RequestReady", "RequestWrite", "Address", "WriteData", "WriteStrobes", "ResponseValid", "ResponseReady", "ReadData", "Error" };
            private bool RegisterField(IFieldSymbol field, SyntaxNode syntax, string key)
            {
                bool handle = api.IsType(field.Type, "RegisterWord`1");
                var attribute = api.Attribute(field, "RegisterWordAttribute");
                if (!handle && attribute == null) return false;
                if (!handle || attribute == null || api.Attribute(field.ContainingType, "RegisterBankAttribute") == null)
                    Error("InvalidRegisterDeclaration", "RegisterWord requires its genuine field attribute and an actual register bank.", syntax, key);
                TrackAttribute(attribute, key); return true;
            }
            private void BindRegisterBanks()
            {
                foreach (var scope in scopes.Values.OrderBy(s => s.Path, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested(); activeScope = scope;
                    var attribute = api.Attribute(scope.Type, "RegisterBankAttribute");
                    if (attribute == null) continue;
                    var at = attribute.ApplicationSyntaxReference?.GetSyntax(token);
                    var declaration = at?.AncestorsAndSelf().OfType<ClassDeclarationSyntax>().FirstOrDefault();
                    string key = ApiSymbols.DeclarationKey(scope.Type);
                    TrackAttribute(attribute, key);
                    if (declaration == null || scope.Type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(token)).OfType<ClassDeclarationSyntax>().Any(c => !c.Modifiers.Any(SyntaxKind.PartialKeyword)) ||
                        attribute.ConstructorArguments.Length != 3 || attribute.ConstructorArguments.Any(a => !(a.Value is string)))
                    { Error("InvalidRegisterDeclaration", "RegisterBank requires a partial source Module and three constant string arguments.", at, key); continue; }
                    string profile = attribute.ConstructorArguments[0].Value as string;
                    if (profile == "R1Reg32") profile = NativeRegisterBank.BusVersion;
                    int addressBits = NativeRegisterBank.AddressWidth(profile);
                    if (addressBits == 0)
                    { Error("UnsupportedRegisterProfile", "Select R1Reg32 or reg32-addr16-v1 explicitly.", at, key); continue; }
                    int maxOffset = (1 << addressBits) - 4;
                    if (scope.Type.GetMembers().Any(m => !m.IsImplicitlyDeclared && (m.Name.StartsWith("__chdl_", StringComparison.Ordinal) || m.Name == "RegisterAccessors")))
                    { Error("InvalidRegisterDeclaration", "The __chdl_ member prefix is reserved for verified register generation.", at, key); continue; }
                    var names = new Dictionary<string, string>(StringComparer.Ordinal);
                    names.Add("Clock", attribute.ConstructorArguments[1].Value as string); names.Add("Reset", attribute.ConstructorArguments[2].Value as string);
                    foreach (var pair in attribute.NamedArguments) names[pair.Key] = pair.Value.Value as string;
                    var endpoints = new Dictionary<string, IrStorage>(StringComparer.Ordinal);
                    var fields = new Dictionary<string, IFieldSymbol>(StringComparer.Ordinal);
                    bool invalid = false;
                    foreach (string role in BusRoles)
                    {
                        string name; IFieldSymbol field; IrStorage endpoint;
                        if (!names.TryGetValue(role, out name) || name == null || (field = scope.Type.GetMembers(name).OfType<IFieldSymbol>().SingleOrDefault()) == null ||
                            !scope.Fields.TryGetValue((IFieldSymbol)field.OriginalDefinition, out endpoint))
                        { Error("RegisterEndpointMismatch", "Bus role " + role + " must name an actual scalar field of this bank.", at, key); invalid = true; continue; }
                        bool output = role == "RequestReady" || role == "ResponseValid" || role == "ReadData" || role == "Error";
                        int width = role == "Address" ? addressBits : role == "WriteStrobes" ? 4 : role == "WriteData" || role == "ReadData" ? 32 : 1;
                        bool logic = width == 1;
                        if (endpoint.Kind != (output ? IrStorageKind.Output : IrStorageKind.Input) || endpoint.Type.Width != width || endpoint.Type.Signed || endpoint.Type.Domain != (logic ? IrDomain.Logic4 : IrDomain.Bits4))
                        { Error("RegisterEndpointMismatch", "Bus role " + role + " has the wrong genuine type or direction.", at, key); invalid = true; }
                        endpoints[role] = endpoint; fields[role] = field;
                    }
                    if (invalid) continue;
                    if (endpoints.Values.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count() != 12 || !SymbolEqualityComparer.Default.Equals(RegisterMarker(fields["WriteData"]), RegisterMarker(fields["ReadData"])))
                    { Error("RegisterEndpointMismatch", "Bus endpoints must be distinct and data roles share the exact nominal word type.", at, key); continue; }
                    var words = new List<NativeWordPlan>(); var offsets = new HashSet<int>(); var owned = new HashSet<string>(endpoints.Values.Select(e => e.Id), StringComparer.Ordinal);
                    foreach (var field in scope.Type.GetMembers().OfType<IFieldSymbol>().Where(f => api.IsType(f.Type, "RegisterWord`1") || api.Attribute(f, "RegisterWordAttribute") != null).OrderBy(f => f.Name, StringComparer.Ordinal))
                    {
                        token.ThrowIfCancellationRequested(); var wa = api.Attribute(field, "RegisterWordAttribute"); string wk = ApiSymbols.DeclarationKey(field);
                        var syntax = field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token); TrackAttribute(wa, wk);
                        if (wa == null || !api.IsType(field.Type, "RegisterWord`1") || wa.ConstructorArguments.Length != 2 || !(wa.ConstructorArguments[0].Value is int offset) || !(wa.ConstructorArguments[1].Value is int access) || access < 0 || access > 3)
                        { Error("InvalidRegisterDeclaration", "RegisterWord requires the genuine handle and constant offset/access.", syntax, wk); continue; }
                        var marker = ((INamedTypeSymbol)field.Type).TypeArguments[0];
                        if (Width(marker, scope, syntax, true) != 32 || !SymbolEqualityComparer.Default.Equals(marker, RegisterMarker(fields["WriteData"])))
                        { Error("RegisterEndpointMismatch", "RegisterWord must preserve the actual nominal unsigned32 bus marker.", syntax, wk); continue; }
                        if (offset < 4 * NativeRegisterBank.ContractWords || offset > maxOffset || offset % 4 != 0 || !offsets.Add(offset))
                        { Error("RegisterOverlap", "Word offset must be aligned, unique and outside the eight ID words.", syntax, wk); continue; }
                        var args = wa.NamedArguments.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                        uint Number(string n, uint fallback) => args.TryGetValue(n, out var v) && v.Value is uint u ? u : fallback;
                        uint reset = Number("Reset", 0), mask = Number("WriteMask", uint.MaxValue), maximum = Number("Maximum", uint.MaxValue);
                        if (reset > maximum) { Error("InvalidRegisterDeclaration", "Register reset exceeds Maximum.", syntax, wk); continue; }
                        string Endpoint(string role, IrStorageKind kind, int width)
                        {
                            if (!args.TryGetValue(role, out var argument) || !(argument.Value is string name))
                            { Error("RegisterEndpointMismatch", "Missing register role " + role + ".", syntax, wk); return null; }
                            var target = scope.Type.GetMembers(name).OfType<IFieldSymbol>().SingleOrDefault();
                            if (target == null || !scope.Fields.TryGetValue((IFieldSymbol)target.OriginalDefinition, out var port) || port.Kind != kind || port.Type.Width != width || port.Type.Signed || port.Type.Domain != (width == 1 ? IrDomain.Logic4 : IrDomain.Bits4) ||
                                width == 32 && !SymbolEqualityComparer.Default.Equals(RegisterMarker(target), marker))
                            { Error("RegisterEndpointMismatch", "Register role " + role + " has the wrong actual type/direction.", syntax, wk); return null; }
                            if (!owned.Add(port.Id)) Error("MultipleOwners", "Register endpoints have one distinct logical role/owner.", syntax, wk);
                            return RegisterName(name);
                        }
                        var kindAccess = (NativeRegisterAccess)access;
                        string value = null, hw = null, rd = null, rv = null, rp = null, wr = null, wp = null, wd = null, fifoWidth = null;
                        if (kindAccess == NativeRegisterAccess.FifoData)
                        {
                            rd = Endpoint("ReadData", IrStorageKind.Input, 8); rv = Endpoint("ReadValid", IrStorageKind.Input, 1); rp = Endpoint("ReadPop", IrStorageKind.Output, 1);
                            wr = Endpoint("WriteReady", IrStorageKind.Input, 1); wp = Endpoint("WritePush", IrStorageKind.Output, 1); wd = Endpoint("WriteData", IrStorageKind.Output, 8);
                            if (rd != null && wd != null)
                            {
                                var readField = scope.Type.GetMembers((string)args["ReadData"].Value).OfType<IFieldSymbol>().Single();
                                var writeField = scope.Type.GetMembers((string)args["WriteData"].Value).OfType<IFieldSymbol>().Single();
                                if (!SymbolEqualityComparer.Default.Equals(RegisterMarker(readField), RegisterMarker(writeField))) Error("RegisterEndpointMismatch", "FIFO data preserves one nominal8 type.", syntax, wk);
                                fifoWidth = RegisterMarkerSyntax(readField);
                            }
                        }
                        else
                        { value = Endpoint("Value", kindAccess == NativeRegisterAccess.ReadOnly ? IrStorageKind.Input : IrStorageKind.Output, 32); if (kindAccess == NativeRegisterAccess.WriteOneToClear) hw = Endpoint("HardwareSet", IrStorageKind.Input, 32); }
                        string[] allowed = kindAccess == NativeRegisterAccess.FifoData ? new[] { "ReadData", "ReadValid", "ReadPop", "WriteReady", "WritePush", "WriteData" } : kindAccess == NativeRegisterAccess.WriteOneToClear ? new[] { "Value", "HardwareSet" } : new[] { "Value" };
                        if (args.Keys.Any(n => n != "Reset" && n != "WriteMask" && n != "Maximum" && !allowed.Contains(n, StringComparer.Ordinal))) Error("InvalidRegisterDeclaration", "Register access carries an unrelated endpoint role.", syntax, wk);
                        Reserve(Source(syntax, wk)); words.Add(new NativeWordPlan(wk, RegisterName(field.Name), Source(syntax, wk), offset, kindAccess, reset, mask, maximum, value, hw, rd, rv, rp, wr, wp, wd, fifoWidth));
                    }
                    int capacity = NativeRegisterBank.WordCapacity(profile);
                    if (words.Count > capacity - NativeRegisterBank.ContractWords)
                    { Error("ResourceLimit", "Register bank exceeds" + capacity.ToString(CultureInfo.InvariantCulture) + " words including its eight ID words.", at, key); continue; }
                    var original = (ClassDeclarationSyntax)scope.Type.OriginalDefinition.DeclaringSyntaxReferences.First().GetSyntax(token);
                    string header = (scope.Type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal") + " partial class " + RegisterName(scope.Type.Name) +
                        (original.TypeParameterList == null ? "" : original.TypeParameterList.ToString()) + " " + string.Join(" ", scope.Type.OriginalDefinition.TypeParameters.Select(p => "where " + RegisterName(p.Name) + " : struct, " + string.Join(", ", p.ConstraintTypes.Select(ApiSymbols.TypeKey))));
                    Reserve(Source(declaration, key));
                    RegisterBanks.Add(new NativeBankPlan(key, ApiSymbols.TypeKey(scope.Type), scope.Path, scope.Type.ContainingNamespace.IsGlobalNamespace ? "" : scope.Type.ContainingNamespace.ToDisplayString(), header,
                        Source(declaration, key), names.ToDictionary(p => p.Key, p => RegisterName(p.Value), StringComparer.Ordinal), RegisterMarkerSyntax(fields["WriteData"]), RegisterMarkerSyntax(fields["Address"]), RegisterMarkerSyntax(fields["WriteStrobes"]), words, profile));
                }
            }
            private static ITypeSymbol RegisterMarker(IFieldSymbol field) => ((INamedTypeSymbol)((INamedTypeSymbol)field.Type).TypeArguments[0]).TypeArguments[0];
            private static string RegisterMarkerSyntax(IFieldSymbol field) => ApiSymbols.TypeKey(RegisterMarker((IFieldSymbol)field.OriginalDefinition));
            private static string RegisterName(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
        }
    }
}
