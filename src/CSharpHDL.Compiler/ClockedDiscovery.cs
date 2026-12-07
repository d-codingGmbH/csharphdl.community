using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;

namespace CSharpHDL.Compiler
{
    public static partial class SymbolElaborator
    {
        private sealed partial class Session
        {
            private MultiClockMetadata M30Domains()
            {
                var domains = new List<MultiClockDomain>(); var bindings = new List<ClockedProcessDomain>();
                foreach (var scope in scopes.Values.OrderBy(s => s.Path, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested(); var local = new Dictionary<string, MultiClockDomain>(StringComparer.Ordinal);
                    foreach (var attribute in scope.Type.GetAttributes())
                    {
                        if (attribute.AttributeClass == null || attribute.AttributeClass.Name != "ClockDomainAttribute") continue;
                        var syntax = attribute.ApplicationSyntaxReference?.GetSyntax(token); var key = ApiSymbols.DeclarationKey(scope.Type);
                        if (!api.IsM30Attribute(attribute)) { Error("InvalidClockDomain", "Domain annotation must bind the genuine selected API.", syntax, key); continue; }
                        TrackAttribute(attribute, key);
                        var args = attribute.ConstructorArguments;
                        if (args.Length != 6 || !(args[4].Value is int count) || (count != 2 && count != 3) || args[5].Kind != TypedConstantKind.Array || args[5].IsNull || args[5].Values.Length != count)
                        { Error("InvalidResetRelease", "Domain declares exactly two or three actual release-register handles.", syntax, key); continue; }
                        var domainKey = args[0].Value as string;
                        if (string.IsNullOrEmpty(domainKey) || domainKey.Length > 64 || local.ContainsKey(domainKey))
                        { Error("InvalidClockDomain", "Domain key is a finite unique local constant.", syntax, key); continue; }
                        IrStorage Cell(object value)
                        {
                            var name = value as string; if (string.IsNullOrEmpty(name) || name.Length > 256) return null;
                            int? index = null; var bracket = name.IndexOf('[');
                            if (bracket >= 0)
                            {
                                int number; if (!name.EndsWith("]", StringComparison.Ordinal) || !int.TryParse(name.Substring(bracket + 1, name.Length - bracket - 2), NumberStyles.None, CultureInfo.InvariantCulture, out number)) return null;
                                index = number; name = name.Substring(0, bracket);
                            }
                            var field = scope.Type.GetMembers(name).OfType<IFieldSymbol>().SingleOrDefault(); if (field == null) return null;
                            IrStorage scalar; if (!index.HasValue && scope.Fields.TryGetValue((IFieldSymbol)field.OriginalDefinition, out scalar)) return scalar;
                            List<ElaboratedStorageValue> values;
                            if (!scope.Values.TryGetValue((IFieldSymbol)field.OriginalDefinition, out values)) return null;
                            var row = values.SingleOrDefault(v => v.Index == index);
                            return row != null && row.Leaves.Count == 1 && row.Leaves[0].MemberPath.Length == 0 ? row.Leaves[0].Storage : null;
                        }
                        var clock = Cell(args[1].Value); var request = Cell(args[2].Value); var reset = Cell(args[3].Value);
                        var stages = args[5].Values.Select(v => Cell(v.Value)).ToArray();
                        if (clock == null || request == null || reset == null || stages.Any(s => s == null))
                        { Error("InvalidClockDomainEndpoint", "Every domain endpoint must bind an actual same-instance scalar source symbol.", syntax, key); continue; }
                        var domain = new MultiClockDomain(scope.Path, domainKey, Source(syntax, key), clock.Id, request.Id, reset.Id, stages.Select(s => s.Id));
                        Reserve(domain.Source, 1 + count); local.Add(domainKey, domain); domains.Add(domain);
                    }
                    foreach (var method in scope.Type.GetMembers().OfType<IMethodSymbol>())
                    {
                        var clocked = api.Attribute(method, "ClockedAttribute"); if (clocked == null) continue;
                        var syntax = clocked.ApplicationSyntaxReference?.GetSyntax(token); var key = ApiSymbols.DeclarationKey(method);
                        var domainKey = clocked.NamedArguments.FirstOrDefault(p => p.Key == "Domain").Value.Value as string;
                        MultiClockDomain domain;
                        if (domainKey == null || !local.TryGetValue(domainKey, out domain))
                        { Error("InvalidProcessDomain", "Each M30 clocked method names an existing domain in its own realized instance.", syntax, key); continue; }
                        var process = processes.SingleOrDefault(p => p.Instance == scope.Path && p.Key == key);
                        if (process == null) { Error("InvalidProcessDomain", "Domain method has no actual clocked process.", syntax, key); continue; }
                        bindings.Add(new ClockedProcessDomain(process.Id, domain.Id));
                    }
                }
                return new MultiClockMetadata(domains, bindings);
            }
        }
    }
}
