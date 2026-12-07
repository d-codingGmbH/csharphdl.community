using System;
using System.Collections.Generic;
using System.Linq;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    /// <summary>Verified typed expression fragment. It contains no process-flow completion or generated descriptor.</summary>
    public sealed class TypedExpressionGraph
    {
        public TypedExpressionGraph(ElaboratedDesign design, string process, string root, IEnumerable<IrExpression> expressions)
            : this(design, process, root, expressions, null) { }
        public TypedExpressionGraph(ElaboratedDesign design, string process, string root, IEnumerable<IrExpression> expressions, IEnumerable<ResolvedLogicBoundary> boundaries)
        {
            Design = design; Process = process; Root = root; Expressions = Array.AsReadOnly(expressions.ToArray());
            var policies = (boundaries ?? Enumerable.Empty<ResolvedLogicBoundary>()).Take(129).ToArray();
            if (policies.Length > 128 || policies.Any(p => p == null)) throw new ArgumentException("A bounded nonnull boundary-policy fragment is required.");
            Boundaries = Array.AsReadOnly(policies);
        }
        public ElaboratedDesign Design { get; }
        public string Process { get; }
        public string Root { get; }
        public IReadOnlyList<IrExpression> Expressions { get; }
        public IReadOnlyList<ResolvedLogicBoundary> Boundaries { get; }
    }

    public sealed class ExpressionLoweringResult
    {
        public ExpressionLoweringResult(TypedExpressionGraph graph, IEnumerable<FrontendFinding> findings)
        { Findings = Array.AsReadOnly(findings.ToArray()); Graph = Findings.Count == 0 ? graph : null; }
        public TypedExpressionGraph Graph { get; }
        public IReadOnlyList<FrontendFinding> Findings { get; }
        public bool Success => Graph != null && Findings.Count == 0;
    }
}
