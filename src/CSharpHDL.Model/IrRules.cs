namespace CSharpHDL.Model
{
    public static class IrRules
    {
        public static string For(IrExpression expression) => For(expression.Op, expression.Type);
        public static string For(IrOp operation, IrType type)
        {
            switch (operation)
            {
                case IrOp.Literal: return "M01-VAL-LITERAL";
                case IrOp.Read: return "M01-BND-PORT";
                case IrOp.Q: return "M01-STATE-WRITE";
                case IrOp.Local: return "M01-STATE-LOCAL";
                case IrOp.Add: return "M01-VEC-ADD";
                case IrOp.Subtract: return "M17-VEC-SUBTRACT";
                case IrOp.LessThan:
                case IrOp.GreaterThanOrEqual: return "M17-VEC-ORDERING";
                case IrOp.MultiplyFull: return "M15-VEC-MUL-FULL";
                case IrOp.MultiplyNarrow: return "M15-VEC-MUL-NARROW";
                case IrOp.ShiftLeft: return "M15-VEC-SHL";
                case IrOp.LogicalShiftRight: return "M15-VEC-LSR";
                case IrOp.ArithmeticShiftRight: return "M15-VEC-ASR";
                case IrOp.Not: return type.Domain == IrDomain.Predicate ? "M01-LOGIC-CONTROL" : type.Domain == IrDomain.Logic4 ? "M01-LOGIC-NOT" : "M01-VEC-BITS";
                case IrOp.And: return type.Domain == IrDomain.Predicate ? "M01-LOGIC-CONTROL" : type.Domain == IrDomain.Logic4 ? "M01-LOGIC-AND" : "M01-VEC-BITS";
                case IrOp.Or: return type.Domain == IrDomain.Predicate ? "M01-LOGIC-CONTROL" : type.Domain == IrDomain.Logic4 ? "M01-LOGIC-OR" : "M01-VEC-BITS";
                case IrOp.Xor: return type.Domain == IrDomain.Predicate ? "M01-LOGIC-CONTROL" : type.Domain == IrDomain.Logic4 ? "M01-LOGIC-XOR" : "M01-VEC-BITS";
                case IrOp.Equal: return "M01-LOGIC-EQ";
                case IrOp.ExactEqual: return "M01-LOGIC-EXACT";
                case IrOp.Mux: return "M01-LOGIC-MUX";
                case IrOp.Is0: case IrOp.Is1: case IrOp.IsX: case IrOp.IsZ: return "M01-LOGIC-CONTROL";
                case IrOp.Slice: return "M01-VEC-SLICE";
                case IrOp.Concat: return "M01-VEC-CONCAT";
                case IrOp.ZeroExtend: return "M01-VEC-ZEXT";
                case IrOp.SignExtend: return "M01-VEC-SEXT";
                case IrOp.Truncate: return "M01-VEC-TRUNC";
                case IrOp.AsSigned: case IrOp.AsUnsigned: return "M01-VEC-REINTERPRET";
                default: return "M01-VEC-TYPE";
            }
        }
    }
}
