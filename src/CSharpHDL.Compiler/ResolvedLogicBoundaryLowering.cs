using System;
using System.Linq;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpHDL.Compiler
{
    internal sealed partial class ExpressionBinding
    {
        private IrExpression Boundary(IInvocationOperation call, IOperation[] arguments, IrType resultType, int depth)
        {
            string name, xmap; int mode;
            if (!TryBoundaryPolicy(call, arguments, resultType, out name, out mode, out xmap)) return null;
            if (boundaries.Count >= ResolvedLogicModelMetadata.LargeBoundaries)
                return Fail("ResourceLimit", "M31 permits at most 4096 actual checked boundary calls.", call.Syntax, "M31-BOUNDARY");
            var operand = Lower(arguments[0], depth + 1); if (operand == null) return null;
            IrOp op;
            if (!Enum.TryParse(call.TargetMethod.Name, out op))
                return Fail("InvalidBoundaryPolicy", "The checked boundary must bind one of the six closed genuine conversion intrinsics.", call.Syntax, "M31-BOUNDARY");
            var result = Emit(call, op, resultType, new[] { operand.Id });
            if (result == null) return null;
            options.ProductionBudget.Reserve(result.Source);
            options.ProductionBudget.Text(result.Source, name, xmap);
            boundaries.Add(new ResolvedLogicBoundary(name, result.Id, mode == 0 ? ResolvedLogicConversionMode.Strict : ResolvedLogicConversionMode.Lossy, xmap));
            return result;
        }
        internal bool ValidateBoundaryPolicy(IInvocationOperation call, IOperation[] arguments, IrType resultType)
        { string name, xmap; int mode; return TryBoundaryPolicy(call, arguments, resultType, out name, out mode, out xmap); }
        private bool TryBoundaryPolicy(IInvocationOperation call, IOperation[] arguments, IrType resultType, out string name, out int mode, out string xmap)
        {
            name = null; mode = -1; xmap = null;
            bool Reject(string code, string message, IOperation at)
            { Fail(code, message, at.Syntax, "M31-BOUNDARY"); return false; }
            if (arguments.Length != 3 && arguments.Length != 4 || !api.IsType(arguments[2].Type, "BoundaryMode"))
                return Reject("InvalidBoundaryPolicy", "A checked boundary requires its exact genuine explicit policy arguments.", call);
            var constantName = Constant(arguments[1]); var constantMode = Constant(arguments[2]);
            name = constantName.HasValue ? constantName.Value as string : null;
            if (name == null || name.Length < 1 || name.Length > 64 || name.Any(c => !(c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_' || c == '-' || c == '.')))
                return Reject("InvalidBoundaryName", "Boundary names are nonempty constant ASCII letters/digits/underscore/dash/dot, at most64 characters.", arguments[1]);
            if (!constantMode.HasValue || !(constantMode.Value is int selectedMode) || selectedMode != 0 && selectedMode != 1)
                return Reject("InvalidBoundaryPolicy", "Boundary mode is an explicit genuine Strict or Lossy constant.", arguments[2]);
            mode = selectedMode;
            bool binaryTarget = resultType.Domain == IrDomain.Binary2;
            if (arguments.Length == 4)
            {
                var constantXmap = Constant(arguments[3]); xmap = constantXmap.HasValue ? constantXmap.Value as string : null;
                if (!binaryTarget || mode == 0 || xmap != "0" && xmap != "1")
                    return Reject("InvalidBoundaryPolicy", "Only a Lossy binary target accepts the explicit constant xmap0 or1.", arguments[3]);
            }
            else if (binaryTarget && mode == 1)
                return Reject("InvalidBoundaryPolicy", "A Lossy binary target requires its explicit constant xmap0 or1.", call);
            return true;
        }
    }
}
