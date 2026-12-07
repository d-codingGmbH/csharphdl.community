using System;
using System.Linq;

namespace CSharpHDL.Model
{
    public enum ResolvedLogicConversionMode { Strict, Lossy }
    /// <summary>Policy bound to one actual IR expression; no independent source/owner assertion.</summary>
    public sealed class ResolvedLogicBoundary
    {
        public ResolvedLogicBoundary(string name, string expressionId, ResolvedLogicConversionMode mode, string xmap = null)
        {
            if (name == null || name.Length > 64 || xmap != null && xmap.Length > 1) throw new ArgumentException("Bounded boundary name and replacement required.");
            ResolvedLogicTypes.RequireId(expressionId); Name = name; ExpressionId = expressionId; Mode = mode; Xmap = xmap;
        }
        public string Name { get; }
        public string ExpressionId { get; }
        public ResolvedLogicConversionMode Mode { get; }
        public string Xmap { get; }
        public static bool IsValidName(string name) => name != null && name.Length > 0 && name.Length <= 64 &&
            name.All(c => c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '_' || c == '.' || c == '-');
    }
    public static class ResolvedLogicBoundaries
    {
        public static bool IsConversion(IrOp op) => op == IrOp.BinaryToLogic4 || op == IrOp.BinaryToStdLogic9 || op == IrOp.Logic4ToBinary || op == IrOp.Logic4ToStdLogic9 || op == IrOp.StdLogic9ToBinary || op == IrOp.StdLogic9ToLogic4;
        public static bool IsNarrowing(IrOp op) => op == IrOp.Logic4ToBinary || op == IrOp.StdLogic9ToBinary || op == IrOp.StdLogic9ToLogic4;
        public static bool IsValidPolicy(IrOp op, ResolvedLogicConversionMode mode, string xmap)
        {
            if (!IsConversion(op) || mode != ResolvedLogicConversionMode.Strict && mode != ResolvedLogicConversionMode.Lossy) return false;
            if (mode == ResolvedLogicConversionMode.Strict) return xmap == null;
            return op == IrOp.Logic4ToBinary || op == IrOp.StdLogic9ToBinary ? xmap == "0" || xmap == "1" : xmap == null;
        }
        public static bool IsTypedConversion(IrOp op, IrType source, IrType target)
        {
            if (!IsConversion(op) || source == null || target == null || source.Width < 1 || source.Width > 8 || source.Width != target.Width || source.Signed || target.Signed) return false;
            bool Four(IrType type) => type.Domain == IrDomain.Bits4 || type.Domain == IrDomain.Logic4 && type.Width == 1;
            switch (op)
            {
                case IrOp.BinaryToLogic4: return source.Domain == IrDomain.Binary2 && Four(target);
                case IrOp.BinaryToStdLogic9: return source.Domain == IrDomain.Binary2 && target.Domain == IrDomain.StdLogic9;
                case IrOp.Logic4ToBinary: return Four(source) && target.Domain == IrDomain.Binary2;
                case IrOp.Logic4ToStdLogic9: return Four(source) && target.Domain == IrDomain.StdLogic9;
                case IrOp.StdLogic9ToBinary: return source.Domain == IrDomain.StdLogic9 && target.Domain == IrDomain.Binary2;
                case IrOp.StdLogic9ToLogic4: return source.Domain == IrDomain.StdLogic9 && Four(target);
                default: return false;
            }
        }
    }
}
