using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CSharpHDL.Model
{
    public static class IrIdentity
    {
        public static string Hash(string text)
        {
            using (var hash = SHA256.Create())
                return string.Concat(hash.ComputeHash(new UTF8Encoding(false, true).GetBytes(text)).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        // Length prefixes prevent ambiguous component concatenation. Source bytes/spans are deliberately absent.
        public static string Element(string kind, string instance, string key) => Hash(Part(kind) + Part(instance) + Part(key));
        private static string Part(string text) => text.Length.ToString(CultureInfo.InvariantCulture) + ":" + text;

        public static string RelativePath(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("A relative path is required.", nameof(path));
            var normalized = path.Replace('\\', '/');
            var parts = normalized.Split('/');
            if (normalized.StartsWith("/", StringComparison.Ordinal) || normalized.Contains(":") || parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.Any(char.IsControl)))
                throw new ArgumentException("Only normalized relative paths are permitted.", nameof(path));
            return normalized;
        }
    }

    public sealed class IrProfile
    {
        public const string ContractDigest = "2d94e9b3077d9f4c3df6041b6c59a8487c05212de68e4c11b6eec7da53fe5ee2";
        public const string NativeContract = "clock=exact-0-to-1;init=X;comb=startup;read=old-snapshot;write=staged-last;commit=simultaneous;phase=intake,pre-commit,commit,propagate,settled;time=uint128-fs;delta=32-final-no-change;reset=sync-active-high-mux-priority";
        public static IrProfile Current { get; } = new IrProfile(1, "m02-v1", "m01-v1", ContractDigest, NativeContract);
        public const string StructuredContractDigest = "7c20236002a3b185e746dc687d121adaba610399855187db9e5562d16571bc79";
        public static IrProfile M15 { get; } = new IrProfile(2, "m15-v1", "m15-semantics-v1", StructuredContractDigest, NativeContract + ";extension=m15-v1");
        public const string MemoryContractDigest = "f0c098cd1972e27d011b2b056399f03b638cce45ec852a53f564a68eca1a7b0b";
        public static IrProfile M16 { get; } = new IrProfile(3, "m16-v1", "m16-semantics-v1", MemoryContractDigest, NativeContract + ";extension=m16-v1");
        public const string M17ContractDigest = "1e79d5665a0f05dc1e3fe64d5cce7239405dca4cf43121828c3b32bf617b5298";
        public static IrProfile M17 { get; } = new IrProfile(4, "m17-v1", "m17-semantics-v1", M17ContractDigest, NativeContract + ";extension=m17-v1");
        public const string M30ContractDigest = "88b3e81a1496a81b6b8ab0212bbd961b77a193f687ca38e26487f53a0c344c1c";
        public static IrProfile M30 { get; } = new IrProfile(5, "m30-v1", "m30-semantics-v1", M30ContractDigest, NativeContract + ";extension=m30-v1");
        public const string ResolvedLogicContractDigest = "3bec0a3a9ada5709d344694ed80d046ea59537c7dcf58ea0be75e849077ad06b";
        public static IrProfile M31 { get; } = new IrProfile(6, "m31-v1", "m31-semantics-v1", ResolvedLogicContractDigest, NativeContract + ";extension=m31-v1;resolved=fixed-slots;init=typed-explicit;round=drivers,resolver,sinks");
        public const string AsyncRegisterResetContractDigest = "81de520eadce588f5bbcdb4851d35adb0eee28ec58f7a6a6ebea4f4a8a0277d2";
        public const string AsyncRegisterResetFrontend = "async-register-reset-frontend-v1";
        public static IrProfile AsyncRegisterReset { get; } = new IrProfile(7, "async-register-reset-v1", "async-register-reset-semantics-v1",
            AsyncRegisterResetContractDigest, "clock=exact-0-to-1;reset=binary-assert-immediate;release=clock-only;startup=active-seed-wins;read=old-snapshot;commit=simultaneous;phase=intake,pre-commit,commit,propagate,settled;time=uint128-fs;delta=32-final-no-change");
        public const string FixedPointContractDigest = "4f27e55652c2e17a7c2c1c4b8b1028db24d76456dc05c5db60a0f54709b5ba4e";
        public const string FixedPointFrontend = "fixed-point-frontend-v1";
        public static IrProfile FixedPoint { get; } = new IrProfile(8, "fixed-point-v1", "fixed-point-semantics-v1",
            FixedPointContractDigest, NativeContract + ";fixed=integer;round=before-overflow;unknown=all-X");
        private static readonly IReadOnlyList<string> inheritedOperations = Array.AsReadOnly(new[] { "Literal", "Read", "Q", "Local", "Not", "And", "Or", "Xor", "Add", "Equal", "ExactEqual", "Mux", "Is0", "Is1", "IsX", "IsZ", "Slice", "Concat", "ZeroExtend", "SignExtend", "Truncate", "AsSigned", "AsUnsigned" });
        private static readonly IReadOnlyList<string> m15Operations = Array.AsReadOnly(inheritedOperations.Concat(new[] { "MultiplyFull", "MultiplyNarrow", "ShiftLeft", "LogicalShiftRight", "ArithmeticShiftRight" }).ToArray());
        private static readonly IReadOnlyList<string> m17Operations = Array.AsReadOnly(m15Operations.Concat(new[] { "Subtract", "LessThan", "GreaterThanOrEqual" }).ToArray());
        private static readonly IReadOnlyList<string> m31Operations = Array.AsReadOnly(m15Operations.Concat(new[] { "BinaryToLogic4", "BinaryToStdLogic9", "Logic4ToBinary", "Logic4ToStdLogic9", "StdLogic9ToBinary", "StdLogic9ToLogic4" }).ToArray());
        private static readonly IReadOnlyList<string> fixedPointOperations = Array.AsReadOnly(inheritedOperations.Concat(
            new[] { "FixedAdd", "FixedSubtract", "FixedMultiply", "FixedConvert" }).ToArray());
        private static readonly IReadOnlyList<string> unsupportedOperations = Array.AsReadOnly(new string[0]);
        public IReadOnlyList<string> Operations => IsFixedPoint(this) ? fixedPointOperations : IsM31(this) ? m31Operations : IsM17(this) ? m17Operations : IsM15(this) || IsM16(this) || IsM30(this) ? m15Operations : Same(this, Current) || IsAsyncRegisterReset(this) ? inheritedOperations : unsupportedOperations;
        public static bool IsSupported(IrProfile profile) => Same(profile, Current) || Same(profile, M15) || Same(profile, M16) || Same(profile, M17) || Same(profile, M30) || Same(profile, M31) || IsAsyncRegisterReset(profile) || IsFixedPoint(profile);
        public static bool IsFixedPoint(IrProfile profile) => Same(profile, FixedPoint);
        public static bool IsAsyncRegisterReset(IrProfile profile) => Same(profile, AsyncRegisterReset);
        public static bool IsM31(IrProfile profile) => Same(profile, M31);
        public static bool IsM30(IrProfile profile) => Same(profile, M30);
        public static bool IsM15(IrProfile profile) => Same(profile, M15);
        public static bool IsM16(IrProfile profile) => Same(profile, M16);
        public static bool IsM17(IrProfile profile) => Same(profile, M17);
        public static bool MatchesFrontend(IrProfile profile, string frontendVersion)
            => Same(profile, Current) && frontendVersion == "m02-frontend-v1" || Same(profile, M15) && frontendVersion == "m15-frontend-v1" || Same(profile, M16) && frontendVersion == "m16-frontend-v1" || Same(profile, M17) && frontendVersion == "m17-frontend-v1" || Same(profile, M30) && frontendVersion == "m30-frontend-v1" || Same(profile, M31) && frontendVersion == "m31-frontend-v1" || IsAsyncRegisterReset(profile) && frontendVersion == AsyncRegisterResetFrontend || IsFixedPoint(profile) && frontendVersion == FixedPointFrontend;
        private static bool Same(IrProfile a, IrProfile b) => a != null && b != null && a.Schema == b.Schema && a.Id == b.Id && a.Semantics == b.Semantics && a.ContractHash == b.ContractHash && a.NativeRules == b.NativeRules;
        public IrProfile(int schema, string id, string semantics, string contractHash, string nativeRules)
        { Schema = schema; Id = id; Semantics = semantics; ContractHash = contractHash; NativeRules = nativeRules; }
        public int Schema { get; }
        public string Id { get; }
        public string Semantics { get; }
        public string ContractHash { get; }
        public string NativeRules { get; }
    }

    public sealed class IrSourceFile
    {
        public IrSourceFile(string path, string hash, int utf16Length) { Path = path ?? throw new ArgumentNullException(nameof(path)); Hash = hash ?? throw new ArgumentNullException(nameof(hash)); Utf16Length = utf16Length; }
        public static IrSourceFile FromText(string path, string text) => new IrSourceFile(IrIdentity.RelativePath(path), IrIdentity.Hash(text), text.Length);
        public string Path { get; }
        public string Hash { get; }
        public int Utf16Length { get; }
    }

    public sealed class IrSource
    {
        public IrSource(string path, string hash, int start, int length, string declaration)
        { Path = path ?? throw new ArgumentNullException(nameof(path)); Hash = hash ?? throw new ArgumentNullException(nameof(hash)); Start = start; Length = length; Declaration = declaration; }
        public string Path { get; }
        public string Hash { get; }
        public int Start { get; }
        public int Length { get; }
        public string Declaration { get; }
    }

    public enum IrDomain { Logic4, Bits4, Predicate, Binary2, StdLogic9 }
    public sealed class IrType : IEquatable<IrType>
    {
        public IrType(int width, bool signed = false, IrDomain domain = IrDomain.Bits4) { Width = width; Signed = signed; Domain = domain; }
        public static IrType Logic { get; } = new IrType(1, false, IrDomain.Logic4);
        public static IrType Boolean { get; } = new IrType(1, false, IrDomain.Predicate);
        public int Width { get; }
        public bool Signed { get; }
        public IrDomain Domain { get; }
        public bool Equals(IrType other) => other != null && Width == other.Width && Signed == other.Signed && Domain == other.Domain;
        public override bool Equals(object other) => Equals(other as IrType);
        public override int GetHashCode() => Width * 397 ^ (int)Domain * 17 ^ (Signed ? 1 : 0);
    }

    public abstract class IrElement
    {
        protected IrElement(string kind, string instance, string key, IrSource source, string id)
        { Instance = instance ?? throw new ArgumentNullException(nameof(instance)); Key = key ?? throw new ArgumentNullException(nameof(key)); Source = source; Id = id ?? IrIdentity.Element(kind, instance, key); }
        public string Id { get; }
        public string Instance { get; }
        public string Key { get; }
        public IrSource Source { get; }
    }

    public sealed class IrInstance : IrElement
    {
        public IrInstance(string path, string declaration, IrSource source, string id = null) : base("instance", path, declaration, source, id) { }
    }

    public enum IrStorageKind { Input, Output, Signal, Register, Resolved, Driver }
    public sealed class IrStorage : IrElement
    {
        public IrStorage(string instance, string key, IrSource source, IrStorageKind kind, IrType type, string initial = null, string id = null)
            : this(instance, key, source, kind, type, initial, id, null) { }
        public IrStorage(string instance, string key, IrSource source, IrStorageKind kind, IrType type, string initial, string id, string typeId)
            : base("storage", instance, key, source, id) { Kind = kind; Type = type ?? throw new ArgumentNullException(nameof(type)); Initial = initial; TypeId = typeId; }
        public IrStorageKind Kind { get; }
        public IrType Type { get; }
        public string Initial { get; }
        public string TypeId { get; }
    }

    public enum IrOp { Literal, Read, Q, Local, Not, And, Or, Xor, Add, Equal, ExactEqual, Mux, Is0, Is1, IsX, IsZ, Slice, Concat, ZeroExtend, SignExtend, Truncate, AsSigned, AsUnsigned, MultiplyFull, MultiplyNarrow, ShiftLeft, LogicalShiftRight, ArithmeticShiftRight, BinaryToLogic4, BinaryToStdLogic9, Logic4ToBinary, Logic4ToStdLogic9, StdLogic9ToBinary, StdLogic9ToLogic4, FixedAdd, FixedSubtract, FixedMultiply, FixedConvert, Subtract, LessThan, GreaterThanOrEqual }
    public sealed class IrExpression : IrElement
    {
        public IrExpression(string instance, string key, IrSource source, string process, IrOp op, IrType type,
            IEnumerable<string> arguments = null, string target = null, string bits = null, int high = 0, int low = 0, string id = null)
            : this(instance, key, source, process, op, type, arguments, target, bits, high, low, id, null) { }
        public IrExpression(string instance, string key, IrSource source, string process, IrOp op, IrType type,
            IEnumerable<string> arguments, string target, string bits, int high, int low, string id, string typeId)
            : this(instance, key, source, process, op, type, arguments, target, bits, high, low, id, typeId, null) { }
        public IrExpression(string instance, string key, IrSource source, string process, IrOp op, IrType type,
            IEnumerable<string> arguments, string target, string bits, int high, int low, string id, string typeId, IrFixedPoint fixedPoint)
            : base("expression", instance, key, source, id)
        { Process = process ?? throw new ArgumentNullException(nameof(process)); Op = op; Type = type ?? throw new ArgumentNullException(nameof(type)); Arguments = IrCollections.Copy(arguments); Target = target; Bits = bits; High = high; Low = low; TypeId = typeId; FixedPoint = fixedPoint; }
        public string Process { get; }
        public IrOp Op { get; }
        public IrType Type { get; }
        public IReadOnlyList<string> Arguments { get; }
        public string Target { get; }
        public string Bits { get; }
        public int High { get; }
        public int Low { get; }
        public string TypeId { get; }
        public IrFixedPoint FixedPoint { get; }
    }

    public sealed class IrLocal : IrElement
    {
        public IrLocal(string instance, string key, IrSource source, IrType type, string id = null) : this(instance, key, source, type, id, null) { }
        public IrLocal(string instance, string key, IrSource source, IrType type, string id, string typeId) : base("local", instance, key, source, id) { Type = type ?? throw new ArgumentNullException(nameof(type)); TypeId = typeId; }
        public IrType Type { get; }
        public string TypeId { get; }
    }

    public enum IrStatementKind { AssignLocal, Next, Drive, If, Release }
    public sealed class IrStatement : IrElement
    {
        public IrStatement(string instance, string key, IrSource source, IrStatementKind kind, string value, string target = null,
            IEnumerable<IrStatement> whenTrue = null, IEnumerable<IrStatement> whenFalse = null, string id = null)
            : base("statement", instance, key, source, id)
        { Kind = kind; Value = value ?? throw new ArgumentNullException(nameof(value)); Target = target; WhenTrue = IrCollections.Copy(whenTrue); WhenFalse = IrCollections.Copy(whenFalse); }
        public IrStatementKind Kind { get; }
        public string Value { get; }
        public string Target { get; }
        public IReadOnlyList<IrStatement> WhenTrue { get; }
        public IReadOnlyList<IrStatement> WhenFalse { get; }
    }

    public enum IrProcessKind { Combinational, Clocked }
    public enum IrTrigger { None, ExactZeroToOne }
    public sealed class IrProcess : IrElement
    {
        public IrProcess(string instance, string key, IrSource source, IrProcessKind kind, IrTrigger trigger,
            string clock = null, IEnumerable<IrLocal> locals = null, IEnumerable<IrStatement> body = null, string id = null)
            : base("process", instance, key, source, id)
        { Kind = kind; Trigger = trigger; Clock = clock; Locals = IrCollections.Copy(locals); Body = IrCollections.Copy(body); }
        public IrProcessKind Kind { get; }
        public IrTrigger Trigger { get; }
        public string Clock { get; }
        public IReadOnlyList<IrLocal> Locals { get; }
        public IReadOnlyList<IrStatement> Body { get; }
    }

    public sealed class IrConnection : IrElement
    {
        public IrConnection(string instance, string key, IrSource source, string from, string to, string id = null)
            : base("connection", instance, key, source, id) { From = from ?? throw new ArgumentNullException(nameof(from)); To = to ?? throw new ArgumentNullException(nameof(to)); }
        public string From { get; }
        public string To { get; }
    }

    public sealed class HardwareModel
    {
        public HardwareModel(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances,
            IEnumerable<IrStorage> storage = null, IEnumerable<IrExpression> expressions = null,
            IEnumerable<IrProcess> processes = null, IEnumerable<IrConnection> connections = null, IrProfile profile = null, string id = null)
            : this(root, sources, instances, storage, expressions, processes, connections, profile, id, null) { }
        public HardwareModel(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances,
            IEnumerable<IrStorage> storage, IEnumerable<IrExpression> expressions, IEnumerable<IrProcess> processes,
            IEnumerable<IrConnection> connections, IrProfile profile, string id, StructuredModelMetadata metadata)
            : this(root, sources, instances, storage, expressions, processes, connections, profile, id, metadata, null) { }
        public HardwareModel(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances,
            IEnumerable<IrStorage> storage, IEnumerable<IrExpression> expressions, IEnumerable<IrProcess> processes,
            IEnumerable<IrConnection> connections, IrProfile profile, string id, StructuredModelMetadata metadata, MemoryModelMetadata memoryMetadata)
            : this(root, sources, instances, storage, expressions, processes, connections, profile, id, metadata, memoryMetadata, null) { }
        public HardwareModel(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances,
            IEnumerable<IrStorage> storage, IEnumerable<IrExpression> expressions, IEnumerable<IrProcess> processes,
            IEnumerable<IrConnection> connections, IrProfile profile, string id, StructuredModelMetadata metadata, MemoryModelMetadata memoryMetadata,
            NativeModelMetadata registerMetadata, MultiClockMetadata clockMetadata = null)
            : this(root, sources, instances, storage, expressions, processes, connections, profile, id, metadata, memoryMetadata, registerMetadata, clockMetadata, null) { }
        public HardwareModel(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances,
            IEnumerable<IrStorage> storage, IEnumerable<IrExpression> expressions, IEnumerable<IrProcess> processes,
            IEnumerable<IrConnection> connections, IrProfile profile, string id, StructuredModelMetadata metadata, MemoryModelMetadata memoryMetadata,
            NativeModelMetadata registerMetadata, MultiClockMetadata clockMetadata, ResolvedLogicModelMetadata resolutionMetadata)
            : this(root, sources, instances, storage, expressions, processes, connections, profile, id,
                metadata, memoryMetadata, registerMetadata, clockMetadata, resolutionMetadata, null) { }
        public HardwareModel(string root, IEnumerable<IrSourceFile> sources, IEnumerable<IrInstance> instances,
            IEnumerable<IrStorage> storage, IEnumerable<IrExpression> expressions, IEnumerable<IrProcess> processes,
            IEnumerable<IrConnection> connections, IrProfile profile, string id, StructuredModelMetadata metadata, MemoryModelMetadata memoryMetadata,
            NativeModelMetadata registerMetadata, MultiClockMetadata clockMetadata, ResolvedLogicModelMetadata resolutionMetadata,
            AsyncResetMetadata asyncResets)
        {
            Root = root ?? throw new ArgumentNullException(nameof(root));
            if (IrProfile.IsM17(profile))
            {
                var copy = new NativeTopCopyBudget(root, id, profile, metadata, memoryMetadata, registerMetadata);
                Sources = copy.Copy(sources, value => copy.File(value));
                Instances = copy.Copy(instances, value => copy.Element(value));
                Storage = copy.Copy(storage, value => { copy.Element(value); copy.Text(value.Initial, value.TypeId); });
                Expressions = copy.Copy(expressions, value => { copy.Element(value); copy.Text(value.Process, value.Target, value.Bits, value.TypeId); copy.References(value.Arguments); });
                Processes = copy.Copy(processes, value => copy.Process(value));
                Connections = copy.Copy(connections, value => { copy.Element(value); copy.Text(value.From, value.To); });
            }
            else if (IrProfile.IsM16(profile))
            {
                var copy = new MemoryTopCopyBudget(root, id, profile);
                Sources = copy.Copy(sources, value => copy.File(value));
                Instances = copy.Copy(instances, value => copy.Element(value));
                Storage = copy.Copy(storage, value => { copy.Element(value); copy.Text(value.Initial); });
                Expressions = copy.Copy(expressions, value => { copy.Element(value); copy.Text(value.Process, value.Target, value.Bits, value.TypeId); copy.References(value.Arguments); });
                Processes = copy.Copy(processes, value => copy.Process(value));
                Connections = copy.Copy(connections, value => { copy.Element(value); copy.Text(value.From, value.To); });
            }
            else
            {
                Sources = IrCollections.Copy(sources); Instances = IrCollections.Copy(instances); Storage = IrCollections.Copy(storage);
                Expressions = IrCollections.Copy(expressions); Processes = IrCollections.Copy(processes); Connections = IrCollections.Copy(connections);
            }
            Profile = profile ?? IrProfile.Current;
            Metadata = metadata;
            MemoryMetadata = memoryMetadata;
            RegisterMetadata = registerMetadata;
            ClockMetadata = clockMetadata;
            ResolutionMetadata = resolutionMetadata;
            AsyncResets = asyncResets;
            string declaration = Instances.FirstOrDefault(i => i.Instance == root)?.Key ?? "missing";
            Id = id ?? (IrProfile.IsAsyncRegisterReset(Profile)
                ? AsyncResetMetadata.ModelId(root, declaration, asyncResets, Connections)
                : IrIdentity.Element("model", root, declaration));
        }
        public string Id { get; }
        public string Root { get; }
        public IrProfile Profile { get; }
        public StructuredModelMetadata Metadata { get; }
        public MemoryModelMetadata MemoryMetadata { get; }
        public NativeModelMetadata RegisterMetadata { get; }
        public MultiClockMetadata ClockMetadata { get; }
        public ResolvedLogicModelMetadata ResolutionMetadata { get; }
        public AsyncResetMetadata AsyncResets { get; }
        /// <summary>The complete selected-profile configuration, including every selected memory/register/artifact fact.</summary>
        public string ConfigurationHash => IrProfile.IsM31(Profile)
            ? Metadata == null || ClockMetadata == null || ResolutionMetadata == null ? null : IrIdentity.Hash(ResolvedLogicCanonical.Configuration(this).ToString(System.Xml.Linq.SaveOptions.DisableFormatting))
            : IrProfile.IsM30(Profile)
            ? Metadata == null || ClockMetadata == null ? null : IrIdentity.Hash(Metadata.ConfigurationHash + ClockedCanonical.Write(ClockMetadata).ToString(System.Xml.Linq.SaveOptions.DisableFormatting))
            : IrProfile.IsM17(Profile)
            ? Metadata == null || MemoryMetadata == null ? null : RegisterMetadata?.ConfigurationHash(Metadata.Configuration, MemoryMetadata)
            : IrProfile.IsM16(Profile)
            ? Metadata == null ? null : MemoryMetadata?.ConfigurationHash(Metadata.Configuration) : Metadata?.ConfigurationHash;
        public IReadOnlyList<IrSourceFile> Sources { get; }
        public IReadOnlyList<IrInstance> Instances { get; }
        public IReadOnlyList<IrStorage> Storage { get; }
        public IReadOnlyList<IrExpression> Expressions { get; }
        public IReadOnlyList<IrProcess> Processes { get; }
        public IReadOnlyList<IrConnection> Connections { get; }
    }

    internal static class IrCollections
    {
        public static ReadOnlyCollection<T> Copy<T>(IEnumerable<T> values)
        {
            var copy = (values ?? Enumerable.Empty<T>()).ToArray();
            if (copy.Any(value => ReferenceEquals(value, null))) throw new ArgumentException("Null collection entries are not allowed.", nameof(values));
            return Array.AsReadOnly(copy);
        }
    }
}
