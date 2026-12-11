using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;

namespace CSharpHDL.Compiler
{
    public static partial class SymbolElaborator
    {
        private sealed partial class Session
        {
            private IReadOnlyList<ResolvedLogicSourceDriverBinding> ResolvedLogicDriverTargets()
            {
                var result = new List<ResolvedLogicSourceDriverBinding>();
                var nets = storage.Where(s => s.Kind == IrStorageKind.Resolved).ToArray();
                var drivers = storage.Where(s => s.Kind == IrStorageKind.Driver).ToArray();
                if (nets.Length > ResolvedLogicModelMetadata.LargeNets || drivers.Length > ResolvedLogicModelMetadata.LargeDrivers)
                { findings.Add(new FrontendFinding("ResourceLimit", "Resolution profile exceeds its 1024-net or 4096-slot limit.", (nets.FirstOrDefault() ?? drivers.FirstOrDefault())?.Source)); return result; }
                foreach (var scope in scopes.Values.OrderBy(s => s.Path, StringComparer.Ordinal))
                foreach (var pair in scope.Fields.Where(p => p.Value.Kind == IrStorageKind.Driver).OrderBy(p => p.Value.Id, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    var field = pair.Key; var slot = pair.Value; var attribute = api.Attribute(field, "DriverForAttribute");
                    var name = attribute?.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
                    var target = name == null ? null : scope.Type.GetMembers(name).OfType<IFieldSymbol>().SingleOrDefault();
                    IrStorage net;
                    if (target == null || !scope.Fields.TryGetValue((IFieldSymbol)target.OriginalDefinition, out net) || net.Kind != IrStorageKind.Resolved)
                    { findings.Add(new FrontendFinding("DriverBinding", "DriverFor must bind an actual same-instance scalar Resolved field.", slot.Source)); continue; }
                    // Fields are indexed by OriginalDefinition for stable handle
                    // lookup, but type equality uses both realized substitutions.
                    var realizedSlot = scope.Type.GetMembers(field.Name).OfType<IFieldSymbol>().Single();
                    var slotType = ((INamedTypeSymbol)realizedSlot.Type).TypeArguments[0];
                    var targetType = ((INamedTypeSymbol)target.Type).TypeArguments[0];
                    if (!SymbolEqualityComparer.Default.Equals(slotType, targetType) || !slot.Type.Equals(net.Type))
                    { findings.Add(new FrontendFinding("DriverType", "Driver and target retain the exact nominal value type.", slot.Source, additionalSources: new[] { net.Source })); continue; }
                    result.Add(new ResolvedLogicSourceDriverBinding(slot.Id, net.Id));
                }
                foreach (var group in result.GroupBy(b => b.NetStorageId))
                    if (group.Count() > ResolvedLogicModelMetadata.LargeSlotsPerNet) findings.Add(new FrontendFinding("ResourceLimit", "A resolved net permits at most 32 fixed declared slots.", storage.Single(s => s.Id == group.Key).Source));
                return result;
            }
        }
    }
    internal static class ResolvedLogicSourceCatalog
    {
        internal static ResolvedLogicModelMetadata Build(ElaboratedDesign design, IReadOnlyList<IrProcess> processes, IReadOnlyList<IrExpression> expressions, IReadOnlyList<ResolvedLogicBoundary> boundaries, List<FrontendFinding> findings, CancellationToken token)
        {
            var drivers = new List<ResolvedLogicDriver>();
            var expressionMap = expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
            if (boundaries.Count > ResolvedLogicModelMetadata.LargeBoundaries)
            { findings.Add(new FrontendFinding("ResourceLimit", "M31 permits at most 4096 actual checked boundary calls.", expressionMap[boundaries[ResolvedLogicModelMetadata.LargeBoundaries].ExpressionId].Source)); return null; }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var boundary in boundaries)
            {
                token.ThrowIfCancellationRequested(); var expression = expressionMap[boundary.ExpressionId];
                if (!names.Add(expression.Instance + "/" + boundary.Name)) findings.Add(new FrontendFinding("DuplicateBoundaryName", "Each boundary name belongs to exactly one actual call in its realized instance.", expression.Source));
            }
            var actualOwners = new Dictionary<string, HashSet<IrProcess>>(StringComparer.Ordinal);
            foreach (var process in processes)
            foreach (var statement in Statements(process.Body, token))
            {
                if (statement.Kind != IrStatementKind.Drive && statement.Kind != IrStatementKind.Release) continue;
                if (!actualOwners.TryGetValue(statement.Target, out var ownerSet))
                    actualOwners.Add(statement.Target, ownerSet = new HashSet<IrProcess>());
                ownerSet.Add(process);
            }
            var storageById = design.Storage.ToDictionary(s => s.Id, StringComparer.Ordinal);
            foreach (var binding in design.ResolutionBindings)
            {
                token.ThrowIfCancellationRequested();
                var source = storageById[binding.StorageId].Source;
                if (!actualOwners.TryGetValue(binding.StorageId, out var owners) || owners.Count != 1 || owners.First().Kind != IrProcessKind.Combinational)
                { findings.Add(new FrontendFinding("DriverOwner", "Every fixed slot has exactly one actual combinational owner.", source)); continue; }
                drivers.Add(new ResolvedLogicDriver(binding.StorageId, binding.NetStorageId, owners.First().Id));
            }
            var driverOwners = new HashSet<string>(drivers.Select(d => d.OwnerProcessId), StringComparer.Ordinal);
            foreach (var boundary in boundaries)
            {
                token.ThrowIfCancellationRequested(); var expression = expressionMap[boundary.ExpressionId];
                if (driverOwners.Contains(expression.Process) && (expression.Op == IrOp.StdLogic9ToLogic4 || expression.Op == IrOp.StdLogic9ToBinary || expression.Op == IrOp.Logic4ToBinary))
                    findings.Add(new FrontendFinding("DriverBoundaryNarrowing", "Narrowing boundaries belong after the declared resolver, outside every driver-owning process.", expression.Source));
            }
            if (findings.Count != 0) return null;
            var nets = design.Storage.Where(s => s.Kind == IrStorageKind.Resolved).OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
            var membership = drivers.ToLookup(d => d.NetStorageId, StringComparer.Ordinal);
            bool large = nets.Length > ResolvedLogicModelMetadata.ReferenceNets || drivers.Count > ResolvedLogicModelMetadata.ReferenceDrivers ||
                boundaries.Count > ResolvedLogicModelMetadata.ReferenceBoundaries || membership.Any(g => g.Count() > ResolvedLogicModelMetadata.ReferenceSlotsPerNet);
            return new ResolvedLogicModelMetadata(nets.Select(s => new ResolvedLogicResolvedNet(s.Id,
                membership[s.Id].Select(d => d.StorageId).OrderBy(id => id, StringComparer.Ordinal), large)),
                drivers.OrderBy(d => d.StorageId, StringComparer.Ordinal), boundaries.OrderBy(b => b.ExpressionId, StringComparer.Ordinal), large);
        }
        private static IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> statements, CancellationToken token)
        { foreach (var statement in statements) { token.ThrowIfCancellationRequested(); yield return statement; foreach (var child in Statements(statement.WhenTrue, token)) yield return child; foreach (var child in Statements(statement.WhenFalse, token)) yield return child; } }
    }
}
