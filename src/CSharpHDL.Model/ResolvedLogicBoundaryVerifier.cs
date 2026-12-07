using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    internal static class ResolvedLogicBoundaryVerifier
    {
        internal static IReadOnlyList<IrFinding> Verify(HardwareModel model, CancellationToken token)
        {
            var findings = new List<IrFinding>();
            var expressions = model.Expressions.ToDictionary(e => e.Id, StringComparer.Ordinal);
            var rows = model.ResolutionMetadata?.Boundaries ?? new ResolvedLogicBoundary[0];
            var ids = new HashSet<string>(StringComparer.Ordinal); var names = new HashSet<string>(StringComparer.Ordinal);
            var driverOwners = new HashSet<string>((model.ResolutionMetadata?.Drivers ?? new ResolvedLogicDriver[0]).Select(d => d.OwnerProcessId), StringComparer.Ordinal);
            void Error(string code, string message, IrExpression at = null) => findings.Add(new IrFinding(code, message, at?.Id ?? model.Id, at?.Source ?? model.Instances.FirstOrDefault()?.Source));
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (!expressions.TryGetValue(row.ExpressionId, out var expression) || !ResolvedLogicBoundaries.IsConversion(expression.Op))
                { Error("InvalidBoundaryBinding", "Each boundary policy binds one actual selected conversion expression.", expression); continue; }
                if (!ids.Add(row.ExpressionId)) Error("InvalidBoundaryBinding", "A conversion expression has exactly one policy record.", expression);
                if (!ResolvedLogicBoundary.IsValidName(row.Name) || !names.Add(expression.Instance + "/" + row.Name))
                    Error("InvalidBoundaryName", "Boundary names are nonempty bounded ASCII tokens unique in the actual realized instance.", expression);
                if (!ResolvedLogicBoundaries.IsValidPolicy(expression.Op, row.Mode, row.Xmap))
                    Error("InvalidBoundaryPolicy", "Boundary mode/replacement must match the exact direction; Strict forbids xmap, Lossy binary requires explicit0/1.", expression);
                if (ResolvedLogicBoundaries.IsNarrowing(expression.Op) && driverOwners.Contains(expression.Process))
                    Error("DriverBoundaryNarrowing", "Narrowing boundaries run only in ordinary sinks, after exact resolution; a driver owner cannot collapse contributions or force a known carrier.", expression);
                if (expression.Source == null || expression.Source.Length <= 0 || string.IsNullOrEmpty(expression.Source.Declaration))
                    Error("InvalidBoundarySource", "A named boundary retains its actual nonempty source call span.", expression);
            }
            foreach (var expression in model.Expressions.Where(e => ResolvedLogicBoundaries.IsConversion(e.Op)))
            {
                token.ThrowIfCancellationRequested();
                if (!ids.Contains(expression.Id)) Error("MissingBoundaryPolicy", "Every actual conversion requires one explicit bound policy.", expression);
            }
            return findings;
        }
    }
}
