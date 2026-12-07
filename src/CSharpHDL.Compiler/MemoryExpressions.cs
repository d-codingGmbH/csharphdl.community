using System;
using System.Linq;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpHDL.Compiler
{
    internal sealed partial class ExpressionBinding
    {
        private bool TryM16Literal(IOperation operation, out IrExpression result)
        {
            result = null;
            var call = operation as IInvocationOperation;
            if (call == null || !api.IsIntrinsic(call.TargetMethod) ||
                (call.TargetMethod.Name != "MemoryCapacity" && call.TargetMethod.Name != "MemoryLastAddress")) return false;
            string key = StructuredTypeFacts.ClosedTypeKey(call.TargetMethod.TypeArguments[0], process.Instance, design.Widths, design.MemoryMetadata?.DepthBindings);
            var depth = design.MemoryMetadata?.DepthBindings.FirstOrDefault(d => d.Instance == process.Instance && d.ArgumentDeclaration == key);
            if (depth == null) { result = Fail("InvalidMemoryDeclaration", "Memory helper requires its actual closed depth argument binding.", call.Syntax, "M16-DEPTH"); return true; }
            var type = Type(call.Type, call.Syntax); if (type == null) return true;
            int value = call.TargetMethod.Name == "MemoryCapacity" ? depth.Depth : depth.Depth - 1;
            var bits = new char[type.Width];
            for (int i = 0; i < bits.Length; i++) bits[bits.Length - 1 - i] = (value & (1 << i)) == 0 ? '0' : '1';
            result = Emit(operation, IrOp.Literal, type, bits: new string(bits));
            return true;
        }
    }
}
