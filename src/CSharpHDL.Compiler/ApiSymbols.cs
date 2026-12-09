using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpHDL.Compiler
{
    // Per-compilation binding context only. Never stored in neutral results or static caches.
    internal sealed class ApiSymbols
    {
        private readonly Dictionary<string, INamedTypeSymbol> types = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        private readonly HashSet<IMethodSymbol> methods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        private readonly Dictionary<IMethodSymbol, IrOp> valueOperators = new Dictionary<IMethodSymbol, IrOp>(SymbolEqualityComparer.Default);
        private readonly HashSet<IPropertySymbol> literals = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
        // Closed signature inventory. A newly added public helper is not an intrinsic by discovery.
        private static readonly HashSet<string> ValueSignatures = new HashSet<string>(new[] {
            "Hw.Read`1(CSharpHDL.Input`1<!0>)->!0",
            "Hw.Read`1(CSharpHDL.Output`1<!0>)->!0",
            "Hw.Read`1(CSharpHDL.Signal`1<!0>)->!0",
            "Hw.Q`1(CSharpHDL.Register`1<!0>)->!0",
            "Hw.Next`1(CSharpHDL.Register`1<!0>,!0)->System.Void",
            "Hw.Drive`1(CSharpHDL.Signal`1<!0>,!0)->System.Void",
            "Hw.Drive`1(CSharpHDL.Output`1<!0>,!0)->System.Void",
            "Hw.U`1(System.UInt64)->CSharpHDL.Bits`1<!0>",
            "Hw.S`1(System.Int64)->CSharpHDL.SignedBits`1<!0>",
            "Hw.Bits`1(System.String)->CSharpHDL.Bits`1<!0>",
            "Hw.SignedBits`1(System.String)->CSharpHDL.SignedBits`1<!0>",
            "Hw.Not`1(!0)->!0",
            "Hw.And`1(!0,!0)->!0",
            "Hw.Or`1(!0,!0)->!0",
            "Hw.Xor`1(!0,!0)->!0",
            "Hw.Add`1(CSharpHDL.Bits`1<!0>,CSharpHDL.Bits`1<!0>)->CSharpHDL.Bits`1<!0>",
            "Hw.Add`1(CSharpHDL.SignedBits`1<!0>,CSharpHDL.SignedBits`1<!0>)->CSharpHDL.SignedBits`1<!0>",
            "Hw.Equal`1(!0,!0)->CSharpHDL.Logic4",
            "Hw.ExactEqual`1(!0,!0)->CSharpHDL.Logic4",
            "Hw.Mux`1(CSharpHDL.Logic4,!0,!0)->!0",
            "Hw.Is0`0(CSharpHDL.Logic4)->System.Boolean",
            "Hw.Is1`0(CSharpHDL.Logic4)->System.Boolean",
            "Hw.IsX`0(CSharpHDL.Logic4)->System.Boolean",
            "Hw.IsZ`0(CSharpHDL.Logic4)->System.Boolean",
            "Hw.AsSigned`1(CSharpHDL.Bits`1<!0>)->CSharpHDL.SignedBits`1<!0>",
            "Hw.AsUnsigned`1(CSharpHDL.SignedBits`1<!0>)->CSharpHDL.Bits`1<!0>",
            "To.ZeroExtend`1(CSharpHDL.Bits`1<!0>)->CSharpHDL.Bits`1<^0>",
            "To.ZeroExtend`1(CSharpHDL.SignedBits`1<!0>)->CSharpHDL.SignedBits`1<^0>",
            "To.SignExtend`1(CSharpHDL.SignedBits`1<!0>)->CSharpHDL.SignedBits`1<^0>",
            "To.Truncate`1(CSharpHDL.Bits`1<!0>)->CSharpHDL.Bits`1<^0>",
            "To.Truncate`1(CSharpHDL.SignedBits`1<!0>)->CSharpHDL.SignedBits`1<^0>",
            "To.Slice`1(CSharpHDL.Bits`1<!0>,System.Int32,System.Int32)->CSharpHDL.Bits`1<^0>",
            "To.Slice`1(CSharpHDL.SignedBits`1<!0>,System.Int32,System.Int32)->CSharpHDL.Bits`1<^0>",
            "To.Concat`2(CSharpHDL.Bits`1<!0>,CSharpHDL.Bits`1<!1>)->CSharpHDL.Bits`1<^0>",
            "To.Concat`2(CSharpHDL.SignedBits`1<!0>,CSharpHDL.Bits`1<!1>)->CSharpHDL.Bits`1<^0>",
            "To.Concat`2(CSharpHDL.Bits`1<!0>,CSharpHDL.SignedBits`1<!1>)->CSharpHDL.Bits`1<^0>",
            "To.Concat`2(CSharpHDL.SignedBits`1<!0>,CSharpHDL.SignedBits`1<!1>)->CSharpHDL.Bits`1<^0>"
        }, StringComparer.Ordinal);
        private static readonly HashSet<string> StructuredSignatures = new HashSet<string>(new[] {
            "Hw.Enum`1(!0)->CSharpHDL.EnumBits`1<!0>",
            "To.MultiplyFull`2(CSharpHDL.Bits`1<!0>,CSharpHDL.Bits`1<!1>)->CSharpHDL.Bits`1<^0>",
            "To.MultiplyFull`2(CSharpHDL.SignedBits`1<!0>,CSharpHDL.SignedBits`1<!1>)->CSharpHDL.SignedBits`1<^0>",
            "To.MultiplyNarrow`2(CSharpHDL.Bits`1<!0>,CSharpHDL.Bits`1<!1>)->CSharpHDL.Bits`1<^0>",
            "To.MultiplyNarrow`2(CSharpHDL.SignedBits`1<!0>,CSharpHDL.SignedBits`1<!1>)->CSharpHDL.SignedBits`1<^0>",
            "Hw.ShiftLeft`2(CSharpHDL.Bits`1<!0>,CSharpHDL.Bits`1<!1>)->CSharpHDL.Bits`1<!0>",
            "Hw.ShiftLeft`2(CSharpHDL.SignedBits`1<!0>,CSharpHDL.Bits`1<!1>)->CSharpHDL.SignedBits`1<!0>",
            "Hw.ShiftLeft`1(CSharpHDL.Bits`1<!0>,System.Int32)->CSharpHDL.Bits`1<!0>",
            "Hw.ShiftLeft`1(CSharpHDL.SignedBits`1<!0>,System.Int32)->CSharpHDL.SignedBits`1<!0>",
            "Hw.LogicalShiftRight`2(CSharpHDL.Bits`1<!0>,CSharpHDL.Bits`1<!1>)->CSharpHDL.Bits`1<!0>",
            "Hw.LogicalShiftRight`2(CSharpHDL.SignedBits`1<!0>,CSharpHDL.Bits`1<!1>)->CSharpHDL.SignedBits`1<!0>",
            "Hw.LogicalShiftRight`1(CSharpHDL.Bits`1<!0>,System.Int32)->CSharpHDL.Bits`1<!0>",
            "Hw.LogicalShiftRight`1(CSharpHDL.SignedBits`1<!0>,System.Int32)->CSharpHDL.SignedBits`1<!0>",
            "Hw.ArithmeticShiftRight`2(CSharpHDL.SignedBits`1<!0>,CSharpHDL.Bits`1<!1>)->CSharpHDL.SignedBits`1<!0>",
            "Hw.ArithmeticShiftRight`1(CSharpHDL.SignedBits`1<!0>,System.Int32)->CSharpHDL.SignedBits`1<!0>"
        }, StringComparer.Ordinal);
        private static readonly HashSet<string> MemorySignatures = new HashSet<string>(new[] {
            "Hw.MemoryCapacity`1()->CSharpHDL.Bits`1<CSharpHDL.DepthCount`1<!0>>",
            "Hw.MemoryLastAddress`1()->CSharpHDL.Bits`1<CSharpHDL.DepthAddress`1<!0>>"
        }, StringComparer.Ordinal);
        private static readonly HashSet<string> ResolvedLogicSignatures = new HashSet<string>(new[] {
            "Hw.Read`1(CSharpHDL.Resolved`1<!0>)->!0",
            "Hw.Drive`1(CSharpHDL.Driver`1<!0>,!0)->System.Void",
            "Hw.Release`1(CSharpHDL.Driver`1<!0>)->System.Void",
            "Hw.BinaryBits`1(System.String)->CSharpHDL.BinaryBits`1<!0>",
            "Hw.StdLogicVector`1(System.String)->CSharpHDL.StdLogicVector`1<!0>"
        }, StringComparer.Ordinal);
        private static readonly HashSet<string> ResolvedLogicBoundarySignatures = new HashSet<string>(new[] {
            "Boundary.BinaryToLogic4`0(CSharpHDL.Logic2,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.Logic4",
            "Boundary.BinaryToLogic4`1(CSharpHDL.BinaryBits`1<!0>,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.Bits`1<!0>",
            "Boundary.BinaryToStdLogic9`0(CSharpHDL.Logic2,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.StdLogic9",
            "Boundary.BinaryToStdLogic9`1(CSharpHDL.BinaryBits`1<!0>,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.StdLogicVector`1<!0>",
            "Boundary.Logic4ToBinary`0(CSharpHDL.Logic4,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.Logic2",
            "Boundary.Logic4ToBinary`0(CSharpHDL.Logic4,System.String,CSharpHDL.BoundaryMode,System.String)->CSharpHDL.Logic2",
            "Boundary.Logic4ToBinary`1(CSharpHDL.Bits`1<!0>,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.BinaryBits`1<!0>",
            "Boundary.Logic4ToBinary`1(CSharpHDL.Bits`1<!0>,System.String,CSharpHDL.BoundaryMode,System.String)->CSharpHDL.BinaryBits`1<!0>",
            "Boundary.Logic4ToStdLogic9`0(CSharpHDL.Logic4,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.StdLogic9",
            "Boundary.Logic4ToStdLogic9`1(CSharpHDL.Bits`1<!0>,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.StdLogicVector`1<!0>",
            "Boundary.StdLogic9ToBinary`0(CSharpHDL.StdLogic9,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.Logic2",
            "Boundary.StdLogic9ToBinary`0(CSharpHDL.StdLogic9,System.String,CSharpHDL.BoundaryMode,System.String)->CSharpHDL.Logic2",
            "Boundary.StdLogic9ToBinary`1(CSharpHDL.StdLogicVector`1<!0>,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.BinaryBits`1<!0>",
            "Boundary.StdLogic9ToBinary`1(CSharpHDL.StdLogicVector`1<!0>,System.String,CSharpHDL.BoundaryMode,System.String)->CSharpHDL.BinaryBits`1<!0>",
            "Boundary.StdLogic9ToLogic4`0(CSharpHDL.StdLogic9,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.Logic4",
            "Boundary.StdLogic9ToLogic4`1(CSharpHDL.StdLogicVector`1<!0>,System.String,CSharpHDL.BoundaryMode)->CSharpHDL.Bits`1<!0>"
        }, StringComparer.Ordinal);
        internal static readonly string[] ResolvedLogicTypes = { "Logic2", "BinaryBits`1", "StdLogic9", "StdLogicVector`1", "Resolved`1", "Driver`1", "DriverForAttribute", "BoundaryMode" };
        internal static readonly string[] MemoryTypes = { "IMemoryDepth", "MemoryDepthAttribute", "Ram`2", "Rom`2", "DepthAddress`1", "DepthCount`1", "InitialZeroAttribute", "MemoryImageAttribute", "MemoryPortsAttribute", "FifoContractAttribute", "MemoryCollisionMode" };
        public IAssemblySymbol Assembly { get; }
        internal static readonly string[] M17Types = { "RegisterBankAttribute", "RegisterWordAttribute", "RegisterWord`1", "RegisterAccess" };
        private readonly HashSet<IMethodSymbol> fixedPointMethods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        private static IEnumerable<string> FixedPointSignatures()
        {
            const string overflow = "CSharpHDL.FixedPointOverflow";
            const string rounding = "CSharpHDL.FixedPointRounding";
            const string integer = "System.Int32";
            foreach (var kind in new[] { "Bits", "SignedBits" })
            {
                string operand = "CSharpHDL." + kind + "`1<!0>";
                foreach (var operation in new[] { "Add", "Subtract" })
                    yield return $"FixedPoint.{operation}`1({operand},{operand},{integer},{overflow})->{operand}";
                yield return $"FixedPoint.Multiply`1({operand},{operand},{integer},{rounding},{overflow})->{operand}";
                string input = "CSharpHDL." + kind + "`1<!1>";
                yield return $"FixedPoint.ConvertUnsigned`2({input},{integer},{integer},{rounding},{overflow})->CSharpHDL.Bits`1<!0>";
                yield return $"FixedPoint.ConvertSigned`2({input},{integer},{integer},{rounding},{overflow})->CSharpHDL.SignedBits`1<!0>";
            }
        }

        private void BindFixedPoint(IAssemblySymbol assembly, bool required)
        {
            var owner = assembly.GetTypeByMetadataName("CSharpHDL.FixedPoint");
            var overflow = assembly.GetTypeByMetadataName("CSharpHDL.FixedPointOverflow");
            var rounding = assembly.GetTypeByMetadataName("CSharpHDL.FixedPointRounding");
            if (owner == null || overflow?.TypeKind != TypeKind.Enum || rounding?.TypeKind != TypeKind.Enum)
            {
                if (required) throw new ArgumentException("Missing fixed-point API.");
                return;
            }
            types.Add("FixedPointOverflow", overflow);
            types.Add("FixedPointRounding", rounding);
            var expected = new HashSet<string>(FixedPointSignatures(), StringComparer.Ordinal);
            foreach (var method in owner.GetMembers().OfType<IMethodSymbol>())
                if (method.IsStatic && method.DeclaredAccessibility == Accessibility.Public && method.MethodKind == MethodKind.Ordinary &&
                    !method.IsExtensionMethod && !method.ReturnsByRef && !method.ReturnsByRefReadonly &&
                    method.Parameters.All(p => p.RefKind == RefKind.None && !p.IsParams && !p.IsOptional && SignatureTypeIsTrusted(p.Type)) &&
                    SignatureTypeIsTrusted(method.ReturnType) && Constraints(method) && expected.Contains(Signature(method)))
                    fixedPointMethods.Add(method.OriginalDefinition);
            if (required && fixedPointMethods.Count != expected.Count)
                throw new ArgumentException("Incomplete fixed-point intrinsic signature inventory.");
        }

        private ApiSymbols(IAssemblySymbol assembly, bool m15, bool m16, bool m17, bool m30, bool m31, bool asyncReset, bool fixedPoint)
        {
            Assembly = assembly;
            var resetValue = assembly.GetTypeByMetadataName("CSharpHDL.AsyncResetValueAttribute");
            if (resetValue != null) types.Add("AsyncResetValueAttribute", resetValue);
            else if (asyncReset) throw new ArgumentException("Missing asynchronous register reset API.");
            if (m30) { var domain = assembly.GetTypeByMetadataName("CSharpHDL.ClockDomainAttribute"); if (domain == null) throw new ArgumentException("Missing M30 domain API."); types.Add("ClockDomainAttribute", domain); }
            foreach (var name in new[] { "ModuleAttribute", "CombinationalAttribute", "ClockedAttribute", "InitialAttribute", "BitWidthAttribute", "InstanceAttribute", "ConnectAttribute", "IWidth", "IHardwareValue", "Logic4", "Bits`1", "SignedBits`1", "Input`1", "Output`1", "Signal`1", "Register`1", "Hw" })
            {
                var symbol = assembly.GetTypeByMetadataName("CSharpHDL." + name);
                if (symbol == null) throw new ArgumentException("Incomplete API reference.");
                types.Add(name, symbol);
            }
            if (m15) foreach (var name in new[] { "EnumBits`1", "BundleAttribute", "HardwareArrayAttribute", "RepeatAttribute", "SelectAttribute", "StreamAttribute", "StreamDirection", "HardwareLatencyAttribute", "HardwareResourceAttribute" })
            {
                var symbol = assembly.GetTypeByMetadataName("CSharpHDL." + name);
                if (symbol == null) throw new ArgumentException("Incomplete M15 API reference.");
                types.Add(name, symbol);
            }
            if (m16) foreach (var name in MemoryTypes)
            {
                var symbol = assembly.GetTypeByMetadataName("CSharpHDL." + name);
                if (symbol == null) throw new ArgumentException("Incomplete M16 API reference.");
                types.Add(name, symbol);
            }
            if (m17) foreach (var name in M17Types)
            {
                var symbol = assembly.GetTypeByMetadataName("CSharpHDL." + name);
                if (symbol == null) throw new ArgumentException("Incomplete M17 API reference.");
                types.Add(name, symbol);
            }
            if (m31) foreach (var name in ResolvedLogicTypes)
            {
                var symbol = assembly.GetTypeByMetadataName("CSharpHDL." + name);
                if (symbol == null) throw new ArgumentException("Incomplete M31 API reference.");
                types.Add(name, symbol);
            }
            BindValueOperators(types["Logic4"]);
            BindValueOperators(types["Bits`1"], addition: true, subtraction: m17);
            BindValueOperators(types["SignedBits`1"], addition: true, subtraction: m17);
            if (m31)
            {
                BindValueOperators(types["Logic2"]);
                BindValueOperators(types["BinaryBits`1"]);
                BindValueOperators(types["StdLogic9"]);
                BindValueOperators(types["StdLogicVector`1"]);
            }
            var conversion = types["Hw"].GetTypeMembers("To", 1).Single();
            if (!WidthConstraint(conversion.TypeParameters.Single())) throw new ArgumentException("Unsupported conversion API constraints.");
            var boundary = m31 ? types["Hw"].GetTypeMembers("Boundary", 0).Single() : null;
            int vectorMethods = 0;
            foreach (var method in types["Hw"].GetMembers().OfType<IMethodSymbol>().Concat(conversion.GetMembers().OfType<IMethodSymbol>()).Concat(boundary == null ? Enumerable.Empty<IMethodSymbol>() : boundary.GetMembers().OfType<IMethodSymbol>()))
            {
                if (method.IsStatic && method.DeclaredAccessibility == Accessibility.Public && method.MethodKind == MethodKind.Ordinary &&
                    !method.IsExtensionMethod && !method.ReturnsByRef && !method.ReturnsByRefReadonly &&
                    method.Parameters.All(p => p.RefKind == RefKind.None && !p.IsParams && !p.IsOptional) &&
                    SignatureTypeIsTrusted(method.ReturnType) && method.Parameters.All(p => SignatureTypeIsTrusted(p.Type)) &&
                    Constraints(method))
                {
                    string signature = Signature(method);
                    if (ValueSignatures.Contains(signature) || m15 && StructuredSignatures.Contains(signature) ||
                        m16 && MemorySignatures.Contains(signature) ||
                        m31 && (ResolvedLogicSignatures.Contains(signature) || ResolvedLogicBoundarySignatures.Contains(signature)))
                        methods.Add(method.OriginalDefinition);
                    // Existing reference assemblies still provide the original M17 API.
                    else if (m17 && VectorArithmeticSignatures.Contains(signature) && methods.Add(method.OriginalDefinition))
                        vectorMethods++;
                }
            }
            if (methods.Count - vectorMethods != ValueSignatures.Count + (m15 ? StructuredSignatures.Count : 0) + (m16 ? MemorySignatures.Count : 0) + (m31 ? ResolvedLogicSignatures.Count + ResolvedLogicBoundarySignatures.Count : 0)) throw new ArgumentException("Incomplete selected intrinsic signature inventory.");
            BindFixedPoint(assembly, fixedPoint);
            foreach (var property in types["Logic4"].GetMembers().OfType<IPropertySymbol>())
                if (property.IsStatic && property.DeclaredAccessibility == Accessibility.Public && property.GetMethod != null &&
                    property.GetMethod.DeclaredAccessibility == Accessibility.Public && property.SetMethod == null &&
                    property.Parameters.Length == 0 && IsType(property.Type, "Logic4") &&
                    new[] { "Zero", "One", "X", "Z" }.Contains(property.Name, StringComparer.Ordinal)) literals.Add(property.OriginalDefinition);
            if (literals.Count != 4) throw new ArgumentException("Incomplete selected scalar literal inventory.");
            if (m31)
            {
                foreach (var name in new[] { "Logic2", "StdLogic9" }) foreach (var property in types[name].GetMembers().OfType<IPropertySymbol>())
                    if (property.IsStatic && property.DeclaredAccessibility == Accessibility.Public && property.GetMethod != null &&
                        property.GetMethod.DeclaredAccessibility == Accessibility.Public && property.SetMethod == null && property.Parameters.Length == 0 && IsType(property.Type, name) &&
                        (name == "Logic2" ? new[] { "Zero", "One" } : new[] { "U", "X", "Zero", "One", "Z", "W", "L", "H", "Dash" }).Contains(property.Name, StringComparer.Ordinal)) literals.Add(property.OriginalDefinition);
                if (literals.Count != 15) throw new ArgumentException("Incomplete selected M31 scalar literal inventory.");
            }
        }

        private static readonly HashSet<string> VectorArithmeticSignatures = new HashSet<string>(new[]
        {
            "Hw.Subtract`1(CSharpHDL.Bits`1<!0>,CSharpHDL.Bits`1<!0>)->CSharpHDL.Bits`1<!0>",
            "Hw.Subtract`1(CSharpHDL.SignedBits`1<!0>,CSharpHDL.SignedBits`1<!0>)->CSharpHDL.SignedBits`1<!0>",
            "Hw.UnsignedLessThan`1(CSharpHDL.Bits`1<!0>,CSharpHDL.Bits`1<!0>)->CSharpHDL.Logic4",
            "Hw.UnsignedGreaterThanOrEqual`1(CSharpHDL.Bits`1<!0>,CSharpHDL.Bits`1<!0>)->CSharpHDL.Logic4",
            "Hw.SignedLessThan`1(CSharpHDL.SignedBits`1<!0>,CSharpHDL.SignedBits`1<!0>)->CSharpHDL.Logic4",
            "Hw.SignedGreaterThanOrEqual`1(CSharpHDL.SignedBits`1<!0>,CSharpHDL.SignedBits`1<!0>)->CSharpHDL.Logic4",
        }, StringComparer.Ordinal);

        private void BindValueOperators(INamedTypeSymbol owner, bool addition = false, bool subtraction = false)
        {
            foreach (var method in owner.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.MethodKind != MethodKind.UserDefinedOperator || !method.IsStatic ||
                    method.DeclaredAccessibility != Accessibility.Public || method.Arity != 0 ||
                    method.ReturnsByRef || method.ReturnsByRefReadonly ||
                    !SymbolEqualityComparer.Default.Equals(method.ReturnType, owner) ||
                    method.Parameters.Any(parameter => parameter.RefKind != RefKind.None ||
                        !SymbolEqualityComparer.Default.Equals(parameter.Type, owner))) continue;

                IrOp op;
                switch (method.MetadataName)
                {
                    case "op_OnesComplement": op = IrOp.Not; break;
                    case "op_BitwiseAnd": op = IrOp.And; break;
                    case "op_BitwiseOr": op = IrOp.Or; break;
                    case "op_ExclusiveOr": op = IrOp.Xor; break;
                    case "op_Addition" when addition: op = IrOp.Add; break;
                    case "op_Subtraction" when subtraction: op = IrOp.Subtract; break;
                    default: continue;
                }
                if (method.Parameters.Length == (op == IrOp.Not ? 1 : 2))
                    valueOperators.Add(method.OriginalDefinition, op);
            }
        }

        internal bool TryValueOperator(IOperation operation, out IrOp op, out IMethodSymbol method)
        {
            method = null;
            if (operation is IUnaryOperation unary && !unary.IsLifted && unary.OperatorKind == UnaryOperatorKind.BitwiseNegation)
                method = unary.OperatorMethod;
            if (operation is IBinaryOperation binary && !binary.IsLifted &&
                (binary.OperatorKind == BinaryOperatorKind.And || binary.OperatorKind == BinaryOperatorKind.Or ||
                 binary.OperatorKind == BinaryOperatorKind.ExclusiveOr || binary.OperatorKind == BinaryOperatorKind.Add ||
                 binary.OperatorKind == BinaryOperatorKind.Subtract))
                method = binary.OperatorMethod;
            op = default(IrOp);
            return method != null && valueOperators.TryGetValue(method.OriginalDefinition, out op);
        }

        public static ApiSymbols Create(Compilation compilation, string profile = null)
        {
            bool asyncReset = profile == CSharpHDL.Model.IrProfile.AsyncRegisterReset.Id;
            bool fixedPoint = profile == CSharpHDL.Model.IrProfile.FixedPoint.Id;
            if (!string.IsNullOrEmpty(profile) && profile != "m02-v1" && profile != "m15-v1" && profile != "m16-v1" && profile != "m17-v1" && profile != "m30-v1" && profile != "m31-v1" && !asyncReset && !fixedPoint) return null;
            var assemblies = compilation.References.Select(compilation.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>().Distinct<IAssemblySymbol>(SymbolEqualityComparer.Default)
                .Where(a => a.Identity.Name == "CSharpHDL.Abstractions" && a.Identity.Version == new Version(1, 0, 0, 0) && a.Identity.PublicKeyToken.Length == 0 && string.IsNullOrEmpty(a.Identity.CultureName)).ToArray();
            if (assemblies.Length != 1) return null;
            try { return new ApiSymbols(assemblies[0], profile == "m15-v1" || profile == "m16-v1" || profile == "m17-v1" || profile == "m30-v1" || profile == "m31-v1", profile == "m16-v1" || profile == "m17-v1", profile == "m17-v1", profile == "m30-v1" || profile == "m31-v1", profile == "m31-v1", asyncReset, fixedPoint); } catch (ArgumentException) { return null; } catch (InvalidOperationException) { return null; }
        }
        public bool IsType(ITypeSymbol type, string name)
        {
            INamedTypeSymbol expected;
            return type is INamedTypeSymbol named && types.TryGetValue(name, out expected) && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, expected);
        }
        internal bool IsM17Type(ITypeSymbol type) => type is INamedTypeSymbol named && M17Types.Any(name => SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, Assembly.GetTypeByMetadataName("CSharpHDL." + name)));
        internal bool IsM31Type(ITypeSymbol type) => type is INamedTypeSymbol named && ResolvedLogicTypes.Any(name => SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, Assembly.GetTypeByMetadataName("CSharpHDL." + name)));
        public bool IsDepthInterface(ITypeSymbol type) => IsType(type, "IMemoryDepth");
        internal bool IsM16Type(ITypeSymbol type) => type is INamedTypeSymbol named && MemoryTypes.Any(name => SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, Assembly.GetTypeByMetadataName("CSharpHDL." + name)));
        internal bool IsM16Attribute(AttributeData attribute) => IsM16Type(attribute.AttributeClass);
        public bool IsWidthInterface(ITypeSymbol type) => SymbolEqualityComparer.Default.Equals(type, types["IWidth"]);
        internal INamedTypeSymbol TypeSymbol(string name) => types[name];
        internal bool IsM15Attribute(AttributeData attribute)
        {
            return attribute.AttributeClass != null && new[] { "BundleAttribute", "HardwareArrayAttribute", "RepeatAttribute", "SelectAttribute", "StreamAttribute", "HardwareLatencyAttribute", "HardwareResourceAttribute" }
                .Any(name => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass.OriginalDefinition, Assembly.GetTypeByMetadataName("CSharpHDL." + name)));
        }
        internal bool IsM30Attribute(AttributeData a) => a.AttributeClass != null && SymbolEqualityComparer.Default.Equals(a.AttributeClass.OriginalDefinition, Assembly.GetTypeByMetadataName("CSharpHDL.ClockDomainAttribute"));
        public AttributeData Attribute(ISymbol symbol, string name) => symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass != null && IsType(a.AttributeClass, name));
        internal bool IsM31Boundary(IMethodSymbol method) => method != null && SymbolEqualityComparer.Default.Equals(method.ContainingType.OriginalDefinition, Assembly.GetTypeByMetadataName("CSharpHDL.Hw+Boundary"));
        internal bool IsM31BoundaryType(ITypeSymbol type) => type != null && SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, Assembly.GetTypeByMetadataName("CSharpHDL.Hw+Boundary"));
        internal bool IsFixedPointIntrinsic(IMethodSymbol method) => fixedPointMethods.Contains(method.OriginalDefinition);
        public bool IsIntrinsic(IMethodSymbol method) => methods.Contains(method.OriginalDefinition) || IsFixedPointIntrinsic(method);
        public bool IsLiteral(IPropertySymbol property) => literals.Contains(property.OriginalDefinition);
        private bool WidthConstraint(ITypeParameterSymbol parameter) => Constraint(parameter, "IWidth");
        private bool Constraint(ITypeParameterSymbol parameter, string type)
            => parameter.HasValueTypeConstraint && !parameter.HasReferenceTypeConstraint && !parameter.HasUnmanagedTypeConstraint &&
                parameter.ConstraintTypes.Length == 1 && IsType(parameter.ConstraintTypes[0], type);
        private bool Constraints(IMethodSymbol method)
        {
            if (method.ContainingType.Name == "Hw" && (method.Name == "MemoryCapacity" || method.Name == "MemoryLastAddress"))
                return method.TypeParameters.Length == 1 && Constraint(method.TypeParameters[0], "IMemoryDepth");
            if (method.ContainingType.Name == "Hw" && method.Name == "Enum")
                return method.TypeParameters.Length == 1 && method.TypeParameters[0].HasValueTypeConstraint &&
                    !method.TypeParameters[0].HasUnmanagedTypeConstraint && method.TypeParameters[0].ConstraintTypes.Length == 1 &&
                    method.TypeParameters[0].ConstraintTypes[0].SpecialType == SpecialType.System_Enum;
            bool hardware = method.ContainingType.Name == "Hw" && new[] {
                "Read", "Q", "Next", "Drive", "Release", "Not", "And", "Or", "Xor", "Equal", "ExactEqual", "Mux"
            }.Contains(method.Name, StringComparer.Ordinal);
            return method.TypeParameters.All(p => Constraint(p, hardware ? "IHardwareValue" : "IWidth"));
        }
        private static string Signature(IMethodSymbol method)
            => method.ContainingType.Name + "." + method.Name + "`" + method.Arity.ToString(CultureInfo.InvariantCulture) + "(" +
                string.Join(",", method.Parameters.Select(p => SignatureType(p.Type))) + ")->" + SignatureType(method.ReturnType);
        private bool SignatureTypeIsTrusted(ITypeSymbol type)
        {
            if (type is ITypeParameterSymbol) return true;
            var named = type as INamedTypeSymbol;
            if (named == null) return false;
            if (named.SpecialType != SpecialType.None) return true;
            return types.ContainsKey(named.MetadataName) && IsType(named, named.MetadataName) && named.TypeArguments.All(SignatureTypeIsTrusted);
        }
        private static string SignatureType(ITypeSymbol type)
        {
            var parameter = type as ITypeParameterSymbol;
            if (parameter != null) return (parameter.TypeParameterKind == TypeParameterKind.Method ? "!" : "^") + parameter.Ordinal.ToString(CultureInfo.InvariantCulture);
            var named = type as INamedTypeSymbol;
            if (named == null) return "unsupported";
            string name = named.ContainingNamespace.ToDisplayString() + "." + named.MetadataName;
            return name + (named.Arity == 0 ? "" : "<" + string.Join(",", named.TypeArguments.Select(SignatureType)) + ">");
        }
        public static string TypeKey(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        public static string DeclarationKey(ISymbol symbol)
        {
            if (symbol is INamedTypeSymbol type) return TypeKey(type.OriginalDefinition);
            return TypeKey(symbol.ContainingType.OriginalDefinition) + "." + symbol.MetadataName;
        }
    }
}
