using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CSharpHDL.Model
{
    public sealed class IrFinding
    {
        public IrFinding(string code, string message, string element, IrSource source, string related = null)
        { Code = code; Message = message; Element = element; Source = source; Related = related; }
        public string Code { get; }
        public string Message { get; }
        public string Element { get; }
        public IrSource Source { get; }
        public string Related { get; }

        /// <summary>Formats the finding's code, classification and available logical location for a consumer diagnostic.</summary>
        public string FormatDiagnostic(string diagnosticCode, string classification)
        {
            string diagnostic = diagnosticCode + " (" + classification + ")";
            if (Source != null && Source.Path.Length <= 512 && Source.Path.IndexOf('\\') < 0 && IsRelativePath(Source.Path))
            {
                diagnostic += " at " + Source.Path;
                if (Source.Start >= 0 && Source.Length >= 0)
                    diagnostic += FormattableString.Invariant($" (UTF-16 offset {Source.Start}, length {Source.Length})");
            }
            if (Element != null && Element.Length == 64 && Element.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                diagnostic += " [element " + Element + "]";
            return diagnostic;
        }

        private static bool IsRelativePath(string path)
        {
            try { return IrIdentity.RelativePath(path) == path; }
            catch (ArgumentException) { return false; }
        }
    }

    public sealed class IrVerificationLimits
    {
        public IrVerificationLimits(int maxWidth = 1048576, int maxElements = 100000, int maxDepth = 128)
        {
            if (maxWidth < 1 || maxElements < 1 || maxDepth < 1) throw new ArgumentOutOfRangeException(nameof(maxWidth));
            MaxWidth = maxWidth; MaxElements = maxElements; MaxDepth = maxDepth;
        }
        public int MaxWidth { get; }
        public int MaxElements { get; }
        public int MaxDepth { get; }
    }

    public static class IrVerifier
    {
        public static IReadOnlyList<IrFinding> Verify(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> currentSources = null,
            CancellationToken cancellationToken = default(CancellationToken), IrVerificationLimits limits = null)
            => new Audit(model, currentSources, cancellationToken, limits ?? new IrVerificationLimits()).Run(false);

        /// <summary>Selected-profile type gate for an expression-stage context with empty process bodies. Uncataloged M15 contexts are construction data only; this never replaces full-model admission.</summary>
        public static IReadOnlyList<IrFinding> VerifyExpressions(HardwareModel context, IReadOnlyDictionary<string, IrSourceFile> currentSources = null,
            CancellationToken cancellationToken = default(CancellationToken), IrVerificationLimits limits = null)
            => new Audit(context, currentSources, cancellationToken, limits ?? new IrVerificationLimits()).Run(true);

        // Only the declared-model catalog builder uses this gate. Public Verify,
        // serialization and runtime admission still require complete M15 catalogs.
        internal static IReadOnlyList<IrFinding> VerifyUncatalogedDeclarations(HardwareModel model, CancellationToken cancellationToken)
            => new Audit(model, null, cancellationToken, new IrVerificationLimits()).Run(false, true);

        internal static IReadOnlyList<IrFinding> VerifyUncatalogedM17Declarations(HardwareModel model, CancellationToken token)
            => new Audit(model, null, token, new IrVerificationLimits()).Run(false, true);

        private sealed class Audit
        {
            private readonly HardwareModel model;
            private readonly IReadOnlyDictionary<string, IrSourceFile> current;
            private readonly CancellationToken token;
            private readonly IrVerificationLimits limits;
            private readonly List<IrFinding> findings = new List<IrFinding>();
            private readonly Dictionary<string, IrElement> elements = new Dictionary<string, IrElement>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrSourceFile> sources = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrInstance> instances = new Dictionary<string, IrInstance>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrStorage> storage = new Dictionary<string, IrStorage>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrExpression> expressions = new Dictionary<string, IrExpression>(StringComparer.Ordinal);
            private readonly Dictionary<string, IrProcess> processes = new Dictionary<string, IrProcess>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> localOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly Dictionary<string, string> writers = new Dictionary<string, string>(StringComparer.Ordinal);

            public Audit(HardwareModel model, IReadOnlyDictionary<string, IrSourceFile> current, CancellationToken token, IrVerificationLimits limits)
            {
                this.model = model; this.current = current; this.token = token;
                this.limits = IrProfile.IsM15(model?.Profile) || IrProfile.IsM16(model?.Profile) || IrProfile.IsM17(model?.Profile) || IrProfile.IsM30(model?.Profile) || IrProfile.IsM31(model?.Profile)
                    ? new IrVerificationLimits(Math.Min(limits.MaxWidth, 1048576), Math.Min(limits.MaxElements, 100000), Math.Min(limits.MaxDepth, 128)) : limits;
            }

            public IReadOnlyList<IrFinding> Run(bool expressionStage, bool declarationStage = false)
            {
                token.ThrowIfCancellationRequested();
                if (model == null) { Error("MalformedModel", "A model is required."); return findings.AsReadOnly(); }
                var p = model.Profile;
                bool asyncReset = IrProfile.IsAsyncRegisterReset(p);
                var cataloged = IrProfile.IsM15(p) || IrProfile.IsM16(p) || IrProfile.IsM17(p) || IrProfile.IsM30(p) || IrProfile.IsM31(p);
                var memoryProfile = IrProfile.IsM16(p) || IrProfile.IsM17(p);
                if (!IrProfile.IsSupported(p))
                    Error("UnsupportedProfile", "Schema, semantics, digest and native rules must match the bounded profile.");
                if (!IrProfile.IsM30(p) && !IrProfile.IsM31(p) && model.ClockMetadata != null) Error("UnsupportedProfile", "Clock-domain metadata requires the exact selected domain profile.");
                if (!IrProfile.IsM31(p) && model.ResolutionMetadata != null) Error("UnsupportedProfile", "Resolution metadata requires the exact M31 profile.");
                if (!asyncReset && model.AsyncResets != null) Error("UnsupportedProfile", "Asynchronous reset metadata requires the exact asynchronous register reset profile.");
                if (!cataloged && (model.Metadata != null || model.Storage.Any(s => s.TypeId != null) || model.Expressions.Any(e => e.TypeId != null) || model.Processes.Any(proc => proc.Locals.Any(l => l.TypeId != null))))
                    Error("UnsupportedProfile", "Legacy profiles cannot carry M15 metadata or typed catalog references.");
                if (!memoryProfile && model.MemoryMetadata != null)
                    Error("UnsupportedProfile", "Only exact M16/M17 profiles may carry memory catalogs.");
                if (!IrProfile.IsM17(p) && model.RegisterMetadata != null)
                    Error("UnsupportedProfile", "Only the exact M17 profile may carry register catalogs.");
                bool typedReferences = model.Storage.Any(s => s.TypeId != null) || model.Expressions.Any(e => e.TypeId != null) || model.Processes.Any(proc => proc.Locals.Any(l => l.TypeId != null));
                if (declarationStage && (!(IrProfile.IsM15(p) || IrProfile.IsM17(p) || IrProfile.IsM30(p) || IrProfile.IsM31(p)) || model.Metadata != null || model.RegisterMetadata != null || typedReferences))
                    Error("InvalidDeclarationContext", "The construction-only gate requires explicitly selected uncataloged M15/M17 declarations.");
                if (expressionStage && cataloged && model.Metadata == null && typedReferences)
                    Error("MissingMetadata", "Uncataloged expression contexts cannot carry detached nominal type references.");
                if (!declarationStage && memoryProfile && (!expressionStage || model.Metadata != null || model.MemoryMetadata != null))
                {
                    findings.AddRange(MemoryVerifier.Preflight(model, token, limits));
                    if (findings.Any(f => f.Code == "ResourceLimit" || f.Code == "MissingMetadata" || f.Code == "InvalidConfiguration")) return findings.AsReadOnly();
                }
                if (!declarationStage && IrProfile.IsM17(p) && (!expressionStage || model.Metadata != null || model.RegisterMetadata != null))
                {
                    findings.AddRange(NativeVerifier.Preflight(model, token, limits));
                    if (findings.Any(f => f.Code == "ResourceLimit" || f.Code == "MissingMetadata" || f.Code == "InvalidConfiguration")) return findings.AsReadOnly();
                }
                if ((long)model.Sources.Count + model.Instances.Count + model.Storage.Count + model.Expressions.Count + model.Processes.Count + model.Connections.Count > limits.MaxElements)
                { Error("ResourceLimit", "Model exceeds the configured element budget."); return findings.AsReadOnly(); }

                foreach (var file in model.Sources)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Path(file.Path) || !Hash(file.Hash) || file.Utf16Length < 0) Error("InvalidSource", "Invalid source catalog entry.");
                    if (sources.ContainsKey(file.Path)) Error("DuplicateSource", "Source paths must be unique."); else sources.Add(file.Path, file);
                    if (current != null && (!current.TryGetValue(file.Path, out var actual) || actual.Path != file.Path || actual.Hash != file.Hash || actual.Utf16Length != file.Utf16Length))
                    {
                        var location = new IrSource(file.Path, file.Hash, 0, file.Utf16Length, "");
                        findings.Add(new IrFinding("StaleSource", "Source catalog does not match current compilation inputs.", model.Id, location));
                    }
                }
                foreach (var instance in model.Instances)
                {
                    Register(instance, "instance");
                    if (!Path(instance.Instance)) Error("InvalidInstance", "Instance paths must be normalized relative paths.", instance);
                    if (instances.ContainsKey(instance.Instance)) Error("DuplicateInstance", "Instance paths must be unique.", instance); else instances.Add(instance.Instance, instance);
                }
                if (!instances.TryGetValue(model.Root, out var root)) Error("InvalidStructure", "Root instance is missing.");
                else if (model.Id != (asyncReset ? AsyncResetMetadata.ModelId(model.Root, root.Key, model.AsyncResets, model.Connections)
                    : IrIdentity.Element("model", model.Root, root.Key))) Error("InvalidIdentity", "Model logical identity is inconsistent.", root);
                foreach (var instance in model.Instances.Where(i => i.Instance != model.Root))
                {
                    int slash = instance.Instance.LastIndexOf('/');
                    if (!instance.Instance.StartsWith(model.Root + "/", StringComparison.Ordinal) || slash < 0 || !instances.ContainsKey(instance.Instance.Substring(0, slash)))
                        Error("InvalidStructure", "Every child requires a declared parent under the root.", instance);
                }
                foreach (var item in model.Storage)
                {
                    Register(item, "storage"); Put(storage, item); Type(item.Type, item);
                    if (!Defined(item.Kind) || item.Type.Domain == IrDomain.Predicate || !IrProfile.IsM31(p) && (item.Kind == IrStorageKind.Driver || item.Kind == IrStorageKind.Resolved)) Error("InvalidStorage", "Storage requires an exact selected-profile kind/type.", item);
                    bool initialAllowed = item.Kind == IrStorageKind.Register || IrProfile.IsM31(p) && (item.Kind == IrStorageKind.Driver || ResolvedLogicTypes.IsNewDomain(item.Type.Domain) && item.Kind != IrStorageKind.Resolved);
                    if (item.Initial != null && (!initialAllowed || !Literal(item.Initial, item.Type))) Error("InvalidInitialization", "Initialization must be permitted for this exact storage kind/domain and preserve its alphabet/width.", item);
                }
                foreach (var item in model.Expressions) { Register(item, "expression"); Put(expressions, item); Type(item.Type, item); }
                foreach (var process in model.Processes)
                {
                    Register(process, "process"); Put(processes, process);
                    foreach (var local in process.Locals)
                    {
                        Register(local, "local"); Type(local.Type, local);
                        if (local.Instance != process.Instance) Error("InvalidLocal", "Local belongs to a different instance.", local);
                        if (!localOwners.ContainsKey(local.Id)) localOwners.Add(local.Id, process.Id);
                    }
                    RegisterStatements(process.Body, process.Instance, 0);
                }
                foreach (var connection in model.Connections) Register(connection, "connection");
                if (memoryProfile && model.MemoryMetadata != null)
                    foreach (var element in model.MemoryMetadata.Elements) Register(element, MemoryVerifier.Kind(element));
                if (IrProfile.IsM17(p) && model.RegisterMetadata != null)
                    foreach (var element in model.RegisterMetadata.Elements) Register(element, NativeVerifier.Kind(element));
                if (findings.Any(f => f.Code == "ResourceLimit")) return findings.AsReadOnly();
                foreach (var element in elements.Values)
                    if (!instances.ContainsKey(element.Instance)) Error("InvalidInstance", "Element refers to an undeclared instance.", element);
                foreach (var expression in model.Expressions) Expression(expression);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var expression in model.Expressions) Cycle(expression, new HashSet<string>(StringComparer.Ordinal), seen, 0);
                if (memoryProfile && model.MemoryMetadata != null)
                    foreach (var port in model.MemoryMetadata.ReadPorts)
                    {
                        token.ThrowIfCancellationRequested();
                        if (port.ResultRegisterId != null && storage.ContainsKey(port.ResultRegisterId))
                        {
                            if (writers.TryGetValue(port.ResultRegisterId, out var previous)) Error("MultipleOwners", "Memory read result has more than one owner.", port, previous);
                            else writers.Add(port.ResultRegisterId, port.Id);
                        }
                    }
                foreach (var process in model.Processes)
                {
                    if (expressionStage && process.Body.Count != 0) Error("InvalidExpressionContext", "Expression-stage contexts must have empty process bodies.", process);
                    Process(process, !expressionStage);
                }
                var destinations = new HashSet<string>(StringComparer.Ordinal);
                var incoming = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var connection in model.Connections)
                {
                    if (!storage.TryGetValue(connection.From, out var from) || !storage.TryGetValue(connection.To, out var to)) Error("DanglingReference", "Connection endpoint is missing.", connection);
                    else
                    {
                        bool direction = from.Kind == IrStorageKind.Output && to.Kind == IrStorageKind.Input ||
                            from.Kind == IrStorageKind.Input && to.Kind == IrStorageKind.Input && Descendant(to.Instance, from.Instance) ||
                            from.Kind == IrStorageKind.Output && to.Kind == IrStorageKind.Output && Descendant(from.Instance, to.Instance);
                        if (!direction || !from.Type.Equals(to.Type)) Error("PortMismatch", "Connection direction/type must respect port boundaries.", connection);
                        if (to.Kind == IrStorageKind.Output)
                        {
                            if (writers.TryGetValue(to.Id, out var writer)) Error("MultipleOwners", "Connected output also has a process/connection owner.", connection, writer);
                            else writers[to.Id] = connection.Id;
                        }
                    }
                    if (!destinations.Add(connection.To)) Error("MultipleOwners", "Input has more than one connection.", connection);
                    else incoming.Add(connection.To, connection.From);
                }
                var clocks = new HashSet<string>(StringComparer.Ordinal);
                void Clock(string id, IrElement at)
                {
                    var clock = id;
                    var seenClocks = new HashSet<string>(StringComparer.Ordinal);
                    while (clock != null && incoming.TryGetValue(clock, out var parent) && seenClocks.Add(clock)) { token.ThrowIfCancellationRequested(); clock = parent; }
                    if (clock == null || !storage.TryGetValue(clock, out var rootClock) || rootClock.Kind != IrStorageKind.Input || rootClock.Instance != model.Root || memoryProfile && !rootClock.Type.Equals(IrType.Logic))
                        Error("InvalidTrigger", memoryProfile ? "Native clock must resolve through input forwarding to a root Logic4 input." : "Native clock must resolve through input forwarding to a root input.", at);
                    clocks.Add(clock);
                }
                foreach (var process in model.Processes.Where(x => x.Kind == IrProcessKind.Clocked && x.Clock != null)) Clock(process.Clock, process);
                if (memoryProfile && model.MemoryMetadata != null)
                {
                    foreach (var port in model.MemoryMetadata.ReadPorts) Clock(port.ClockId, port);
                    foreach (var port in model.MemoryMetadata.WritePorts) Clock(port.ClockId, port);
                }
                if (IrProfile.IsM17(p) && model.RegisterMetadata != null)
                    foreach (var bank in model.RegisterMetadata.Banks) Clock(bank.ClockId, bank);
                bool twoRoots = asyncReset || IrProfile.IsM30(p) || IrProfile.IsM31(p);
                if (clocks.Count > (twoRoots ? 2 : 1)) Error("UnsupportedClockDomain", twoRoots ? "The selected domain profile supports at most two independent native roots." : "Only one native clock is supported.", (IrElement)model.Processes.FirstOrDefault(x => x.Kind == IrProcessKind.Clocked) ?? model.MemoryMetadata?.ReadPorts.FirstOrDefault());
                if (!expressionStage) foreach (var item in model.Storage.Where(x => x.Kind == IrStorageKind.Output || x.Kind == IrStorageKind.Signal))
                    if (!writers.ContainsKey(item.Id)) Error("IncompleteAssignment", "Combinational destination has no owner.", item);
                if (cataloged && findings.Count == 0 && !declarationStage && (!expressionStage || model.Metadata != null))
                {
                    var auditBudget = IrProfile.IsM17(p) ? new NativeAuditBudget(model, token) : null;
                    findings.AddRange(StructuredVerifier.Verify(model, token, limits, auditBudget));
                    if (findings.Count == 0 && memoryProfile) findings.AddRange(MemoryVerifier.Verify(model, token, limits, auditBudget));
                    if (findings.Count == 0 && IrProfile.IsM17(p)) findings.AddRange(NativeVerifier.Verify(model, token, limits, auditBudget));
                }
                if (findings.Count == 0 && IrProfile.IsM30(p) && !expressionStage) findings.AddRange(ClockedVerifier.Verify(model, token, limits));
                if (findings.Count == 0 && asyncReset && !expressionStage)
                    findings.AddRange(AsyncResetVerifier.Verify(model, processes, storage, writers, incoming, sources, clocks, token, limits));
                if (findings.Count == 0 && IrProfile.IsM31(p) && !declarationStage) findings.AddRange(ResolvedLogicBoundaryVerifier.Verify(model, token));
                if (findings.Count == 0 && IrProfile.IsM31(p) && !expressionStage && !declarationStage)
                {
                    findings.AddRange(ClockedVerifier.VerifyM31(model, token, limits));
                    if (findings.Count == 0) findings.AddRange(ResolvedLogicVerifier.Verify(model, token, limits));
                }
                return findings.OrderBy(f => f.Element, StringComparer.Ordinal).ThenBy(f => f.Code, StringComparer.Ordinal).ThenBy(f => f.Message, StringComparer.Ordinal).ToArray();
            }

            private void Register(IrElement element, string kind)
            {
                token.ThrowIfCancellationRequested();
                if (elements.Count >= limits.MaxElements) { Error("ResourceLimit", "Model exceeds the configured element budget.", element); return; }
                if (string.IsNullOrEmpty(element.Key) || element.Key.Any(char.IsControl) || element.Id != IrIdentity.Element(kind, element.Instance, element.Key))
                    Error("InvalidIdentity", "Element identity must match kind, instance and logical key.", element);
                if (elements.ContainsKey(element.Id)) Error("DuplicateId", "Element IDs must be globally unique.", element); else elements.Add(element.Id, element);
                Source(element);
            }

            private void RegisterStatements(IReadOnlyList<IrStatement> body, string instance, int depth)
            {
                if (depth > limits.MaxDepth) { Error("ResourceLimit", "Statement nesting exceeds the configured depth."); return; }
                foreach (var statement in body)
                {
                    Register(statement, "statement");
                    if (statement.Instance != instance) Error("InvalidInstance", "Statement belongs to a different process instance.", statement);
                    if (!Defined(statement.Kind) || statement.Kind == IrStatementKind.Release && !IrProfile.IsM31(model.Profile)) Error("UnsupportedStatement", "Unsupported process statement for the exact profile.", statement);
                    if (statement.Kind != IrStatementKind.If && (statement.WhenTrue.Count != 0 || statement.WhenFalse.Count != 0)) Error("UnsupportedStatement", "Only If has nested bodies.", statement);
                    RegisterStatements(statement.WhenTrue, instance, depth + 1); RegisterStatements(statement.WhenFalse, instance, depth + 1);
                }
            }

            private void Source(IrElement element)
            {
                var source = element.Source;
                if (source == null) { Error("InvalidSource", "Every element requires source provenance.", element); return; }
                if (!sources.TryGetValue(source.Path, out var file) || source.Hash != file.Hash) Error("StaleSource", "Source span hash/path must match the source catalog.", element);
                else if (source.Start < 0 || source.Length < 0 || (long)source.Start + source.Length > file.Utf16Length) Error("InvalidSpan", "Span lies outside its exact UTF-16 source text.", element);
                if (string.IsNullOrEmpty(source.Declaration) || source.Declaration.Any(char.IsControl)) Error("InvalidSource", "Bound declaration provenance is required.", element);
            }

            private bool Type(IrType type, IrElement at)
            {
                if (type != null && type.Width <= 0) { Error("InvalidWidth", "Bit width must be positive.", at); return false; }
                if (!ResolvedLogicTypes.IsAdmittedType(model.Profile, type))
                { Error("InvalidType", "Invalid domain, scalar width or signedness.", at); return false; }
                if (type.Width > limits.MaxWidth) { Error("ResourceLimit", "Bit width exceeds the configured tool resource budget.", at); return false; }
                return true;
            }

            private void Expression(IrExpression e)
            {
                token.ThrowIfCancellationRequested();
                if (!processes.TryGetValue(e.Process, out var owner) || owner.Instance != e.Instance) Error("InvalidProcess", "Expression requires its owning process instance.", e);
                if (!Defined(e.Op) || !model.Profile.Operations.Contains(e.Op.ToString(), StringComparer.Ordinal)) { Error("UnsupportedExpression", "Unsupported operation for this profile.", e); return; }
                int arity = e.Op == IrOp.Literal || e.Op == IrOp.Read || e.Op == IrOp.Q || e.Op == IrOp.Local ? 0 : e.Op == IrOp.Mux ? 3 :
                    e.Op == IrOp.And || e.Op == IrOp.Or || e.Op == IrOp.Xor || e.Op == IrOp.Add || e.Op == IrOp.Equal || e.Op == IrOp.ExactEqual || e.Op == IrOp.Concat ||
                    e.Op == IrOp.Subtract || e.Op == IrOp.LessThan || e.Op == IrOp.GreaterThanOrEqual ||
                    e.Op == IrOp.MultiplyFull || e.Op == IrOp.MultiplyNarrow || e.Op == IrOp.ShiftLeft || e.Op == IrOp.LogicalShiftRight || e.Op == IrOp.ArithmeticShiftRight || (IrFixedPoint.IsOperation(e.Op) && e.Op != IrOp.FixedConvert) ? 2 : 1;
                if (e.Arguments.Count != arity) { Error("InvalidExpression", "Wrong operand count.", e); return; }
                var args = new List<IrExpression>();
                foreach (var id in e.Arguments)
                    if (expressions.TryGetValue(id, out var value)) { args.Add(value); if (value.Process != e.Process) Error("InvalidProcess", "Expression operand belongs to another process.", e); }
                    else Error("DanglingReference", "Expression operand is missing.", e);
                if (args.Count != arity || !Type(e.Type, e) || args.Any(operand => !Type(operand.Type, operand))) return;
                if ((ResolvedLogicTypes.IsNewDomain(e.Type.Domain) || args.Any(operand => ResolvedLogicTypes.IsNewDomain(operand.Type.Domain))) &&
                    e.Op != IrOp.Literal && e.Op != IrOp.Read && e.Op != IrOp.Q && e.Op != IrOp.Local &&
                    e.Op != IrOp.Not && e.Op != IrOp.And && e.Op != IrOp.Or && e.Op != IrOp.Xor && e.Op != IrOp.ExactEqual && e.Op != IrOp.Mux && !ResolvedLogicBoundaries.IsConversion(e.Op))
                { Error("UnsupportedExpression", "New-domain operations require their separately implemented explicit operation/conversion profile.", e); return; }
                bool targetOp = e.Op == IrOp.Read || e.Op == IrOp.Q || e.Op == IrOp.Local;
                if ((!targetOp && e.Target != null) || (e.Op != IrOp.Literal && e.Bits != null) || (e.Op != IrOp.Slice && (e.High != 0 || e.Low != 0)))
                    Error("InvalidExpression", "Operation carries undeclared extra fields.", e);
                if (IrFixedPoint.IsOperation(e.Op))
                {
                    if (e.FixedPoint == null || !e.FixedPoint.IsValid(e.Op, args[0].Type, e.Type,
                        args.Count == 2 ? args[1].Type : null))
                        Error("InvalidFixedPoint", "Fixed-point operation requires the declared bit widths, scales and explicit arithmetic modes.", e);
                    return;
                }
                if (e.FixedPoint != null) Error("InvalidExpression", "Only fixed-point operations carry scale and mode metadata.", e);
                if (e.Op == IrOp.Literal) { if (!Literal(e.Bits, e.Type)) Error("InvalidLiteral", "Literal must preserve exact width/states.", e); return; }
                if (e.Op == IrOp.Local)
                {
                    if (e.Target == null || !elements.TryGetValue(e.Target, out var local) || !(local is IrLocal typed) || !localOwners.TryGetValue(e.Target, out var process) || process != e.Process)
                        Error("InvalidLocal", "Local read must refer to its owning process local.", e);
                    else if (!e.Type.Equals(typed.Type)) Error("TypeMismatch", "Local read type differs.", e);
                    return;
                }
                if (e.Op == IrOp.Read || e.Op == IrOp.Q)
                {
                    if (e.Target == null || !storage.TryGetValue(e.Target, out var item)) Error("DanglingReference", "Read target is missing.", e);
                    else if (item.Instance != e.Instance || item.Kind == IrStorageKind.Driver || (e.Op == IrOp.Q) != (item.Kind == IrStorageKind.Register) || !e.Type.Equals(item.Type)) Error("TypeMismatch", "Read must use its instance/type and explicit Q for registers; driver slots are not readable source handles.", e);
                    return;
                }
                if (ResolvedLogicBoundaries.IsConversion(e.Op))
                {
                    if (!IrProfile.IsM31(model.Profile) || !ResolvedLogicBoundaries.IsTypedConversion(e.Op, args[0].Type, e.Type))
                        Error("TypeMismatch", "Boundary direction requires exact unsigned same-width source and target domains.", e);
                    return;
                }
                var a = args[0].Type;
                bool valid;
                switch (e.Op)
                {
                    case IrOp.Not: case IrOp.And: case IrOp.Or: case IrOp.Xor:
                        valid = args.All(x => x.Type.Equals(a)) && e.Type.Equals(a); break;
                    case IrOp.Add: case IrOp.Subtract:
                        valid = a.Domain == IrDomain.Bits4 && args.All(x => x.Type.Equals(a)) && e.Type.Equals(a); break;
                    case IrOp.LessThan: case IrOp.GreaterThanOrEqual:
                        valid = a.Domain == IrDomain.Bits4 && a.Equals(args[1].Type) && e.Type.Equals(IrType.Logic); break;
                    case IrOp.MultiplyFull: case IrOp.MultiplyNarrow:
                        valid = a.Domain == IrDomain.Bits4 && args[1].Type.Domain == IrDomain.Bits4 && e.Type.Domain == IrDomain.Bits4 &&
                            a.Signed == args[1].Type.Signed && e.Type.Signed == a.Signed &&
                            (e.Op == IrOp.MultiplyFull ? e.Type.Width == (long)a.Width + args[1].Type.Width : e.Type.Width < (long)a.Width + args[1].Type.Width); break;
                    case IrOp.ShiftLeft: case IrOp.LogicalShiftRight: case IrOp.ArithmeticShiftRight:
                        valid = a.Domain == IrDomain.Bits4 && e.Type.Equals(a) && args[1].Type.Domain == IrDomain.Bits4 && !args[1].Type.Signed &&
                            (e.Op != IrOp.ArithmeticShiftRight || a.Signed); break;
                    case IrOp.Equal: case IrOp.ExactEqual:
                        valid = a.Domain != IrDomain.Predicate && args[1].Type.Equals(a) && e.Type.Equals(IrType.Logic); break;
                    case IrOp.Mux:
                        valid = a.Equals(IrType.Logic) && args[1].Type.Domain != IrDomain.Predicate && args[1].Type.Equals(args[2].Type) && e.Type.Equals(args[1].Type); break;
                    case IrOp.Is0: case IrOp.Is1: case IrOp.IsX: case IrOp.IsZ:
                        valid = a.Equals(IrType.Logic) && e.Type.Equals(IrType.Boolean); break;
                    case IrOp.Slice:
                        valid = a.Domain == IrDomain.Bits4 && e.Type.Domain == IrDomain.Bits4 && !e.Type.Signed && e.Low >= 0 && e.High >= e.Low && e.High < a.Width && e.Type.Width == (long)e.High - e.Low + 1; break;
                    case IrOp.Concat:
                        valid = a.Domain == IrDomain.Bits4 && args[1].Type.Domain == IrDomain.Bits4 && e.Type.Domain == IrDomain.Bits4 && !e.Type.Signed && e.Type.Width == (long)a.Width + args[1].Type.Width; break;
                    case IrOp.ZeroExtend: case IrOp.SignExtend: case IrOp.Truncate:
                        valid = a.Domain == IrDomain.Bits4 && e.Type.Domain == IrDomain.Bits4 && a.Signed == e.Type.Signed && (e.Op != IrOp.SignExtend || a.Signed) &&
                            (e.Op == IrOp.Truncate ? e.Type.Width < a.Width : e.Type.Width > a.Width); break;
                    case IrOp.AsSigned: case IrOp.AsUnsigned:
                        valid = a.Domain == IrDomain.Bits4 && e.Type.Domain == IrDomain.Bits4 && a.Width == e.Type.Width && e.Type.Signed == (e.Op == IrOp.AsSigned); break;
                    default: valid = false; break;
                }
                if (!valid) Error("TypeMismatch", "Operation violates exact width/domain/sign or conversion rules.", e);
            }

            private void Cycle(IrExpression e, HashSet<string> active, HashSet<string> seen, int depth)
            {
                token.ThrowIfCancellationRequested();
                if (depth > limits.MaxDepth) { Error("ResourceLimit", "Expression nesting exceeds the configured depth.", e); return; }
                if (!active.Add(e.Id)) { Error("ExpressionCycle", "Expression graph must be acyclic.", e); return; }
                if (seen.Add(e.Id)) foreach (var id in e.Arguments) if (expressions.TryGetValue(id, out var child)) Cycle(child, active, seen, depth + 1);
                active.Remove(e.Id);
            }

            private void Process(IrProcess p, bool checkFlow)
            {
                if (!Defined(p.Kind) || !Defined(p.Trigger)) Error("UnsupportedProcess", "Unsupported process/trigger form.", p);
                if (p.Kind == IrProcessKind.Combinational)
                { if (p.Trigger != IrTrigger.None || p.Clock != null) Error("InvalidTrigger", "Combinational process cannot carry a clock.", p); }
                else if (p.Trigger != IrTrigger.ExactZeroToOne || p.Clock == null || !storage.TryGetValue(p.Clock, out var clock) || clock.Kind != IrStorageKind.Input || !clock.Type.Equals(IrType.Logic) || clock.Instance != p.Instance)
                    Error("InvalidTrigger", "Clocked process requires its native Logic4 input clock.", p);
                if (!checkFlow) return;
                var allWrites = new HashSet<string>(StringComparer.Ordinal);
                var state = Flow(p, p.Body, new FlowState(), allWrites, 0);
                if (p.Kind == IrProcessKind.Combinational)
                    foreach (var id in allWrites.Where(id => !state.Writes.Contains(id))) Error("IncompleteAssignment", "Combinational write is absent on at least one path.", storage[id], p.Id);
            }

            private FlowState Flow(IrProcess p, IReadOnlyList<IrStatement> body, FlowState state, HashSet<string> allWrites, int depth)
            {
                if (depth > limits.MaxDepth) return state;
                foreach (var s in body)
                {
                    token.ThrowIfCancellationRequested();
                    if (s.Kind == IrStatementKind.Release)
                    {
                        if (!IrProfile.IsM31(model.Profile) || s.Value != string.Empty || s.Target == null || !storage.TryGetValue(s.Target, out var released) || released.Kind != IrStorageKind.Driver || released.Instance != p.Instance || p.Kind != IrProcessKind.Combinational)
                        { Error("InvalidRelease", "Release requires exact M31, an empty value and an owned same-instance driver target.", s); continue; }
                        if (writers.TryGetValue(released.Id, out var previous) && previous != p.Id) Error("MultipleOwners", "Released driver has conflicting process owners.", s, previous); else writers[released.Id] = p.Id;
                        allWrites.Add(released.Id); state.Writes.Add(released.Id); continue;
                    }
                    if (!expressions.TryGetValue(s.Value, out var value)) { Error("DanglingReference", "Statement value/condition is missing.", s); continue; }
                    if (value.Process != p.Id) Error("InvalidProcess", "Statement expression belongs to a different process.", s);
                    Uses(value, state.Assigned, new HashSet<string>(StringComparer.Ordinal), 0);
                    if (s.Kind == IrStatementKind.If)
                    {
                        if (!value.Type.Equals(IrType.Boolean) || s.Target != null) Error("ImplicitControl", "If requires an explicit exact-state predicate.", s);
                        var a = Flow(p, s.WhenTrue, state.Copy(), allWrites, depth + 1); var b = Flow(p, s.WhenFalse, state.Copy(), allWrites, depth + 1);
                        a.Assigned.IntersectWith(b.Assigned); a.Writes.IntersectWith(b.Writes); state = a; continue;
                    }
                    if (s.Kind == IrStatementKind.AssignLocal)
                    {
                        if (s.Target == null || !elements.TryGetValue(s.Target, out var local) || !(local is IrLocal l) || !localOwners.TryGetValue(s.Target, out var owner) || owner != p.Id)
                            Error("InvalidLocal", "Assignment target must be a local owned by this process.", s);
                        else { if (!l.Type.Equals(value.Type)) Error("TypeMismatch", "Local assignment type differs.", s); state.Assigned.Add(s.Target); }
                        continue;
                    }
                    if (!Defined(s.Kind)) continue;
                    if (s.Target == null || !storage.TryGetValue(s.Target, out var target)) { Error("DanglingReference", "Write target is missing.", s); continue; }
                    if (target.Instance != p.Instance || !target.Type.Equals(value.Type)) Error("TypeMismatch", "Write target instance/type differs.", s);
                    if ((s.Kind == IrStatementKind.Next && (p.Kind != IrProcessKind.Clocked || target.Kind != IrStorageKind.Register)) ||
                        (s.Kind == IrStatementKind.Drive && (p.Kind != IrProcessKind.Combinational || (target.Kind != IrStorageKind.Output && target.Kind != IrStorageKind.Signal && !(IrProfile.IsM31(model.Profile) && target.Kind == IrStorageKind.Driver)))))
                        Error("InvalidWrite", "Staged writes require the correct process and destination kind.", s);
                    if (writers.TryGetValue(target.Id, out var writer) && writer != p.Id) Error("MultipleOwners", "Destination has conflicting process owners.", s, writer);
                    else writers[target.Id] = p.Id;
                    allWrites.Add(target.Id); state.Writes.Add(target.Id);
                }
                return state;
            }

            private void Uses(IrExpression value, HashSet<string> assigned, HashSet<string> seen, int depth)
            {
                if (depth > limits.MaxDepth || !seen.Add(value.Id)) return;
                if (value.Op == IrOp.Local && (value.Target == null || !assigned.Contains(value.Target))) Error("InvalidLocal", "Local read precedes definite assignment.", value);
                foreach (var id in value.Arguments) if (expressions.TryGetValue(id, out var child)) Uses(child, assigned, seen, depth + 1);
            }

            private static bool Literal(string bits, IrType type) => ResolvedLogicTypes.IsLiteral(type, bits);
            private static bool Hash(string value) => value != null && value.Length == 64 && value.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f');
            private static bool Path(string path) { try { return IrIdentity.RelativePath(path) == path; } catch (ArgumentException) { return false; } }
            private static bool Defined<T>(T value) => Enum.IsDefined(typeof(T), value);
            private static bool Descendant(string child, string parent) => child.StartsWith(parent + "/", StringComparison.Ordinal);
            private static void Put<T>(Dictionary<string, T> index, T element) where T : IrElement { if (!index.ContainsKey(element.Id)) index.Add(element.Id, element); }
            private void Error(string code, string message, IrElement at = null, string related = null) => findings.Add(new IrFinding(code, message, at?.Id ?? model?.Id ?? "", at?.Source ?? model?.Instances.FirstOrDefault()?.Source, related));
            private sealed class FlowState
            {
                public HashSet<string> Assigned { get; } = new HashSet<string>(StringComparer.Ordinal);
                public HashSet<string> Writes { get; } = new HashSet<string>(StringComparer.Ordinal);
                public FlowState Copy() { var copy = new FlowState(); copy.Assigned.UnionWith(Assigned); copy.Writes.UnionWith(Writes); return copy; }
            }
        }
    }
}
