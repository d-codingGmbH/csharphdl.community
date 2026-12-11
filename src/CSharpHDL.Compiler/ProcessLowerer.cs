using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace CSharpHDL.Compiler
{
    public sealed class ProcessLoweringResult
    {
        public ProcessLoweringResult(HardwareModel model, IEnumerable<FrontendFinding> findings)
        { Findings = Array.AsReadOnly(findings.ToArray()); Model = Findings.Count == 0 ? model : null; }
        public HardwareModel Model { get; }
        public IReadOnlyList<FrontendFinding> Findings { get; }
        public bool Success => Model != null && Findings.Count == 0;
    }

    public static class ProcessLowerer
    {
        public static ProcessLoweringResult Lower(CSharpCompilation compilation, string rootMetadataName, ElaborationOptions options = null, CancellationToken cancellationToken = default(CancellationToken))
            => LowerInAnalysis(compilation, rootMetadataName, (options ?? new ElaborationOptions()).ForAnalysis(), cancellationToken);
        internal static ProcessLoweringResult LowerInAnalysis(CSharpCompilation compilation, string rootMetadataName, ElaborationOptions configuration, CancellationToken cancellationToken)
        {
            try
            {
                if (configuration.IsM17 && configuration.RegisterPlan == null)
                {
                    var prepared = NativeGenerationPlanner.Prepare(compilation, configuration, cancellationToken, rootMetadataName);
                    if (prepared.Plan.Findings.Count != 0) return new ProcessLoweringResult(null, prepared.Plan.Findings);
                    compilation = prepared.AnalysisCompilation; configuration = configuration.WithRegisterPlan(prepared.Plan);
                }
                var result = LowerCore(compilation, rootMetadataName, configuration, cancellationToken);
                return configuration.IsM17 && !result.Success ? new ProcessLoweringResult(null, NativeFailureSources.Map(result.Findings, configuration.RegisterPlan, cancellationToken)) : result;
            }
            catch (StructuredProductionLimitException error) { return new ProcessLoweringResult(null, configuration.IsM17 ? NativeFailureSources.Map(new[] { error.Finding }, configuration.RegisterPlan, cancellationToken) : new[] { error.Finding }); }
        }
        private static ProcessLoweringResult LowerCore(CSharpCompilation compilation, string rootMetadataName, ElaborationOptions configuration, CancellationToken cancellationToken)
        {
            var discovery = SymbolElaborator.ElaborateInAnalysis(compilation, rootMetadataName, configuration, cancellationToken);
            if (!discovery.Success) return new ProcessLoweringResult(null, discovery.Findings.Select(f => ExpressionLowerer.WithRule(f, compilation, configuration)));
            var directCalls = DirectCalls(compilation, configuration, cancellationToken);
            if (directCalls.Count != 0) return new ProcessLoweringResult(null, directCalls);
            var design = discovery.Design;
            var processes = new List<IrProcess>(); var expressions = new List<IrExpression>(); var findings = new List<FrontendFinding>();
            var typeBindings = new List<StructuredDeclaredTypeBinding>(design.TypeBindings);
            var processCatalogs = new List<StructuredDeclaredCatalog>();
            var boundaries = new List<ResolvedLogicBoundary>();
            foreach (var process in design.Processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tree = configuration.IsM17 ? configuration.ProductionBudget.NativeSources.Tree(process.Body.Path) :
                    compilation.SyntaxTrees.Single(t => ExpressionBinding.Path(t.FilePath, configuration.SourceRoot) == process.Body.Path);
                var body = tree.GetRoot(cancellationToken).FindNode(new Microsoft.CodeAnalysis.Text.TextSpan(process.Body.Start, process.Body.Length), getInnermostNodeForTie: true);
                var semantic = compilation.GetSemanticModel(tree);
                var method = body.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().First();
                var cfg = ControlFlowGraph.Create(method, semantic, cancellationToken);
                if (cfg == null || cfg.Blocks.Length > 100000) { findings.Add(new FrontendFinding("ResourceLimit", "Process control-flow graph exceeds the prototype budget.", process.Source, ruleId: "M01-STATE-LOCAL")); continue; }
                foreach (var attribute in method.AttributeLists.SelectMany(list => list.Attributes))
                {
                    var constructor = semantic.GetSymbolInfo(attribute, cancellationToken).Symbol as IMethodSymbol;
                    var api = ApiSymbols.Create(compilation, configuration.Profile);
                    if (constructor == null || (!api.IsType(constructor.ContainingType, "ClockedAttribute") && !api.IsType(constructor.ContainingType, "CombinationalAttribute")))
                        findings.Add(new FrontendFinding("UnsupportedProcessAnnotation", "Hardware process annotations must belong to the selected bounded API.", new IrSource(process.Source.Path, process.Source.Hash, attribute.SpanStart, attribute.Span.Length, process.Key), ruleId: "M01-REJ-RESET"));
                }
                var worker = new BodyBinding(compilation, design, process, configuration, cancellationToken);
                var statements = worker.Build(semantic.GetOperation(body, cancellationToken));
                var locals = configuration.UsesM15Core ? worker.Locals : process.Locals.Where(l => l.HardwareType != null).Select(l => {
                    configuration.ProductionBudget?.Reserve(l.Source); return new IrLocal(process.Instance, l.Key, l.Source, l.HardwareType, l.Id);
                });
                configuration.ProductionBudget?.Reserve(process.Source);
                processes.Add(new IrProcess(process.Instance, process.Key, process.Source, process.Kind,
                    process.Kind == IrProcessKind.Clocked ? IrTrigger.ExactZeroToOne : IrTrigger.None, process.Clock,
                    locals, statements));
                expressions.AddRange(worker.Expressions); boundaries.AddRange(worker.Boundaries); findings.AddRange(worker.Findings);
                typeBindings.AddRange(worker.TypeBindings);
                if (configuration.UsesM15Core) processCatalogs.Add(worker.Catalog);
            }
            HardwareModel model = null;
            if (findings.Count == 0)
            {
                var resolutionMetadata = configuration.IsM31 ? ResolvedLogicSourceCatalog.Build(design, processes, expressions, boundaries, findings, cancellationToken) : null;
                var asyncResets = configuration.UsesAsyncRegisterReset ? BindAsyncResets(design, processes, findings, cancellationToken) : null;
                if (findings.Count != 0) return new ProcessLoweringResult(null, findings);
                model = new HardwareModel(design.Root, design.Sources, design.Instances, design.Storage, expressions, processes, design.Connections,
                    profile: configuration.UsesFixedPoint ? IrProfile.FixedPoint : configuration.UsesAsyncRegisterReset ? IrProfile.AsyncRegisterReset : configuration.IsM31 ? IrProfile.M31 : configuration.IsM30 ? IrProfile.M30 : configuration.IsM17 ? IrProfile.M17 : configuration.UsesM15Core ? IrProfile.M15 : IrProfile.Current, id: null, metadata: null, memoryMetadata: null, registerMetadata: null, clockMetadata: design.ClockMetadata, resolutionMetadata: resolutionMetadata, asyncResets: asyncResets);
                var sites = Elements(model).ToDictionary(e => e.Id, e => e.Source, StringComparer.Ordinal);
                // M15 drafts are not executable models: the bridge audits their selected-profile core,
                // attaches actual catalogs and then requires the full public verifier. Legacy stays exact.
                var verification = configuration.UsesM15Core ? Array.Empty<IrFinding>() :
                    IrVerifier.Verify(model, design.Sources.ToDictionary(f => f.Path, StringComparer.Ordinal), cancellationToken);
                foreach (var finding in verification)
                {
                    var related = finding.Related != null && sites.TryGetValue(finding.Related, out var site) ? new[] { site } : Array.Empty<IrSource>();
                    if (finding.Code == "MultipleOwners")
                    {
                        var currentWrite = processes.SelectMany(p => Statements(p.Body)).FirstOrDefault(s => s.Id == finding.Element);
                        var previousWrite = processes.Where(p => p.Id == finding.Related).SelectMany(p => Statements(p.Body)).FirstOrDefault(s => s.Target == currentWrite?.Target);
                        if (previousWrite != null) related = new[] { previousWrite.Source };
                    }
                    findings.Add(new FrontendFinding(finding.Code, finding.Message, finding.Source, ruleId: Rule(finding.Code), additionalSources: related));
                }
                if (findings.Count == 0 && configuration.UsesM15Core)
                {
                    try
                    {
                        var root = model.Instances.Single(i => i.Instance == model.Root);
                        var constants = design.Constants.Select(c => {
                            configuration.ProductionBudget.Reserve(c.Source);
                            return new StructuredBinding(StructuredIdentity.Binding(model.Root, c.DeclarationKey), root.Id, c.DeclarationKey, c.Name,
                                c.Kind, c.Value, c.Source, typeId: c.TypeId, dependencies: c.DependencyDeclarations
                                    .Select(key => StructuredIdentity.Binding(model.Root, key)).OrderBy(id => id, StringComparer.Ordinal));
                        }).ToArray();
                        var catalog = configuration.IsM17 ? NativeProfileBuilder.Merge(new[] { design.Catalog }.Concat(processCatalogs), cancellationToken) : StructuredDeclaredCatalog.Merge(new[] { design.Catalog }.Concat(processCatalogs).ToArray());
                        var moduleCatalog = StructuredModuleMetadata.Read(compilation, design, catalog, configuration, findings, cancellationToken);
                        catalog = configuration.IsM17 ? NativeProfileBuilder.Merge(new[] { catalog, moduleCatalog }, cancellationToken) : StructuredDeclaredCatalog.Merge(catalog, moduleCatalog);
                        if (findings.Count == 0 && configuration.IsM17)
                        {
                            // Keep the existing canonical configuration for models that fit its
                            // original bounds. Larger models declare their actual hierarchy needs.
                            int maxInstances = Math.Min(configuration.MaxInstances, Math.Max(256, model.Instances.Count));
                            int depth = model.Instances.Max(i => i.Instance.Count(c => c == '/') + 1);
                            int maxDepth = Math.Min(configuration.MaxDepth, Math.Max(32, depth));
                            int arrayElements = catalog.Evaluations.Sum(e => e.Indices.Count);
                            var memory = design.MemoryMetadata ?? new MemoryModelMetadata();
                            model = NativeProfiles.CatalogDeclaredModel(model,
                                NativeProfileBuilder.WidthBindings(design),
                                new StructuredLimits(maxInstances: maxInstances, maxHierarchyDepth: maxDepth,
                                    maxArrayLength: Math.Max(256, arrayElements), maxExpansionWork: 1000000,
                                    maxCanonicalCharacters: 67108864, maxRuntimeWork: 1000000000,
                                    maxStoredBits: memory.Limits.UsesLargeNativeAggregate ? MemoryLimits.MaximumNativeStoredBits : 4194304),
                                typeBindings, cancellationToken, constants, catalog, memory);
                            model = NativeProfileBuilder.Complete(model, design, configuration.RegisterPlan, configuration, cancellationToken);
                        }
                        if (findings.Count == 0 && !configuration.IsM17)
                        {
                            var widths = design.Widths.Select(w => new StructuredWidthBinding(w.Instance, w.ParameterKey, w.Width, w.ArgumentDeclaration, w.Source,
                                w.DependencyDeclarations.Select(key => StructuredIdentity.Binding(model.Root, key)).OrderBy(id => id, StringComparer.Ordinal)));
                            int maxInstances = configuration.UsesClockDomains
                                ? Math.Min(configuration.MaxInstances, configuration.IsM31 ? Math.Max(64, model.Instances.Count) : 64)
                                : configuration.MaxInstances;
                            var limits = new StructuredLimits(maxInstances: maxInstances,
                                maxHierarchyDepth: configuration.MaxDepth, maxExpansionWork: configuration.UsesClockDomains ? 1000000 : 100000,
                                maxRuntimeWork: configuration.UsesClockDomains ? 1000000000 : 10000000);
                            model = configuration.IsM31
                                ? StructuredProfiles.CatalogResolvedComposition(model, widths, limits, typeBindings, cancellationToken, constants, catalog)
                                : StructuredProfiles.UpgradeDeclaredModel(model, widths, limits, typeBindings, cancellationToken, constants, catalog);
                        }
                        if (findings.Count == 0 && configuration.IsM16) model = MemoryProfileBuilder.Build(model, design, configuration, cancellationToken);
                    }
                    catch (InvalidIrException error)
                    {
                        findings.AddRange(error.Findings.Select(f => new FrontendFinding(f.Code, f.Message, f.Source,
                            ruleId: Rule(f.Code), additionalSources: f.Related != null && sites.ContainsKey(f.Related) ? new[] { sites[f.Related] } : null)));
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new ProcessLoweringResult(model, findings);
        }

        private static IEnumerable<IrElement> Elements(HardwareModel model) => model.Instances.Cast<IrElement>().Concat(model.Storage).Concat(model.Expressions).Concat(model.Processes).Concat(model.Connections);
        private static IEnumerable<IrStatement> Statements(IEnumerable<IrStatement> body) => body.SelectMany(s => new[] { s }.Concat(Statements(s.WhenTrue)).Concat(Statements(s.WhenFalse)));

        private static AsyncResetMetadata BindAsyncResets(ElaboratedDesign design, IEnumerable<IrProcess> processes,
            List<FrontendFinding> findings, CancellationToken token)
        {
            var bindings = design.Processes.Where(p => p.ResetBinding != null).ToDictionary(p => p.Id, p => p.ResetBinding, StringComparer.Ordinal);
            var values = design.ResetValues.ToDictionary(v => v.RegisterId, StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<AsyncResetProcess>();
            foreach (var process in processes)
            {
                token.ThrowIfCancellationRequested();
                if (!bindings.TryGetValue(process.Id, out var binding)) continue;
                if (binding.ResetId == null)
                {
                    result.Add(binding);
                    continue;
                }
                var resetValues = new List<AsyncRegisterValue>();
                foreach (var target in Statements(process.Body).Where(s => s.Kind == IrStatementKind.Next).Select(s => s.Target).Distinct(StringComparer.Ordinal))
                {
                    if (!values.TryGetValue(target, out var value)) continue;
                    resetValues.Add(value);
                    used.Add(target);
                }
                result.Add(new AsyncResetProcess(process.Id, binding.Domain, binding.ClockId, binding.Source, binding.ResetId, binding.ActiveLow, resetValues));
            }
            foreach (var value in values.Values.Where(v => !used.Contains(v.RegisterId)))
                findings.Add(new FrontendFinding("InvalidAsyncResetOwner", "A register reset value requires an owning asynchronous process.", value.Source));
            return new AsyncResetMetadata(result);
        }

        private static IReadOnlyList<FrontendFinding> DirectCalls(CSharpCompilation compilation, ElaborationOptions options, CancellationToken token)
        {
            var findings = new List<FrontendFinding>(); var api = ApiSymbols.Create(compilation, options.Profile);
            var sourceFiles = new Dictionary<SyntaxTree, IrSourceFile>();
            IrSource Source(SyntaxNode syntax, string key)
            {
                var path = ExpressionBinding.Path(syntax.SyntaxTree.FilePath, options.SourceRoot);
                try { path = IrIdentity.RelativePath(path); } catch (ArgumentException) { path = "outside-source-root"; }
                if (options.UsesM15Core)
                {
                    IrSourceFile file;
                    if (!sourceFiles.TryGetValue(syntax.SyntaxTree, out file))
                    {
                        if (options.IsM17)
                            file = options.ProductionBudget.NativeSources.Read(syntax.SyntaxTree, options.SourceRoot, token);
                        else
                        {
                            options.ProductionBudget.SourceText(syntax.SyntaxTree, syntax.SyntaxTree.GetText(token).Length);
                            file = IrSourceFile.FromText(path, syntax.SyntaxTree.GetText(token).ToString());
                        }
                        options.ProductionBudget.Reserve(null);
                        sourceFiles.Add(syntax.SyntaxTree, file);
                    }
                    var source = new IrSource(path, file.Hash, syntax.SpanStart, syntax.Span.Length, key);
                    options.ProductionBudget.Reserve(source);
                    options.ProductionBudget.Text(source, path, file.Hash, key);
                    return source;
                }
                return new IrSource(path, IrIdentity.Hash(syntax.SyntaxTree.GetText(token).ToString()), syntax.SpanStart, syntax.Span.Length, key);
            }
            foreach (var tree in compilation.SyntaxTrees)
            {
                var semantic = compilation.GetSemanticModel(tree);
                foreach (var call in tree.GetRoot(token).DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    token.ThrowIfCancellationRequested();
                    if (!(semantic.GetSymbolInfo(call, token).Symbol is IMethodSymbol method) || api.Attribute(method, "ClockedAttribute") == null && api.Attribute(method, "CombinationalAttribute") == null) continue;
                    var declaration = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token);
                    var key = ApiSymbols.DeclarationKey(method);
                    findings.Add(new FrontendFinding("DescriptionCall", "A hardware description method cannot be invoked as CLR process execution.", Source(call, key), ruleId: "M01-REJ-HOST",
                        additionalSources: declaration == null ? null : new[] { Source(declaration, key) }));
                }
                foreach (var expression in tree.GetRoot(token).DescendantNodes().OfType<ExpressionSyntax>().Where(e => e is MemberAccessExpressionSyntax || e is IdentifierNameSyntax && !(e.Parent is MemberAccessExpressionSyntax)))
                {
                    token.ThrowIfCancellationRequested();
                    if (!(semantic.GetOperation(expression, token) is IMethodReferenceOperation reference) || api.Attribute(reference.Method, "ClockedAttribute") == null && api.Attribute(reference.Method, "CombinationalAttribute") == null) continue;
                    if (expression.Ancestors().OfType<InvocationExpressionSyntax>().Any(i => semantic.GetOperation(i, token) is INameOfOperation)) continue;
                    var declaration = reference.Method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token);
                    var key = ApiSymbols.DeclarationKey(reference.Method);
                    findings.Add(new FrontendFinding("DescriptionCall", "A hardware description method cannot be captured for CLR delegate dispatch.", Source(expression, key), ruleId: "M01-REJ-HOST",
                        additionalSources: declaration == null ? null : new[] { Source(declaration, key) }));
                }
            }
            return findings;
        }
        private static string Rule(string code)
        {
            switch (code)
            {
                case "MultipleOwners": return "M01-STATE-OWNER";
                case "IncompleteAssignment": return "M01-STATE-COMB";
                case "InvalidLocal": return "M01-STATE-LOCAL";
                case "InvalidWrite": return "M01-STATE-WRITE";
                case "InvalidTrigger": return "M01-STATE-CLOCK";
                case "UnsupportedClockDomain": return "M01-REJ-CLOCK";
                default: return "M01-VEC-TYPE";
            }
        }
    }

    internal sealed partial class BodyBinding
    {
        private readonly ElaboratedDesign design;
        private readonly ElaboratedProcess process;
        private readonly CancellationToken token;
        private readonly ApiSymbols api;
        private readonly ExpressionBinding values;
        private readonly ElaborationOptions options;
        private readonly List<FrontendFinding> findings = new List<FrontendFinding>();
        private int count;
        internal IEnumerable<IrExpression> Expressions => values.Nodes;
        internal IReadOnlyList<ResolvedLogicBoundary> Boundaries => values.Boundaries;
        internal IEnumerable<StructuredDeclaredTypeBinding> TypeBindings => values.TypeBindings;
        internal IEnumerable<FrontendFinding> Findings => findings.Concat(values.Findings);
        internal BodyBinding(CSharpCompilation compilation, ElaboratedDesign design, ElaboratedProcess process, ElaborationOptions options, CancellationToken token)
        {
            this.design = design; this.process = process; this.token = token; this.options = options; api = ApiSymbols.Create(compilation, options.Profile); values = new ExpressionBinding(compilation, design, process, options, token);
        }

        internal IReadOnlyList<IrStatement> Build(IOperation body)
        {
            if (options.IsM17 && process.Locals.Count != 0) values.RecordConstantReferences(body);
            return Sequence(Snapshot(Flatten(body)), "body", 0);
        }
        private IReadOnlyList<IOperation> Snapshot(IEnumerable<IOperation> operations)
        {
            if (!options.UsesM15Core) return operations.ToArray();
            var result = new List<IOperation>();
            foreach (var operation in operations) { token.ThrowIfCancellationRequested(); options.ProductionBudget.Reserve(process.Source); result.Add(operation); }
            return result;
        }
        private IEnumerable<IOperation> Flatten(IOperation operation)
        {
            var work = new Stack<IOperation>(); work.Push(operation);
            while (work.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                var current = work.Pop();
                if (current is IBlockOperation block)
                {
                    options.ProductionBudget?.Reserve(process.Source, block.Operations.Length);
                    foreach (var child in block.Operations.Reverse()) work.Push(child);
                }
                else if (!(current is IEmptyOperation)) yield return current;
            }
        }
        private IReadOnlyList<IrStatement> Sequence(IReadOnlyList<IOperation> operations, string role, int depth)
        {
            var result = new List<IrStatement>();
            if (depth > 128) { Error("ResourceLimit", "Normalized process nesting exceeds the prototype budget.", operations.FirstOrDefault(), "M01-STATE-LOCAL"); return result; }
            for (int i = 0; i < operations.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (++count > 100000) { Error("ResourceLimit", "Normalized process exceeds the prototype statement budget.", operations[i], "M01-STATE-LOCAL"); break; }
                var operation = operations[i]; var key = role + "/" + (options.UsesM15Core ? i : result.Count).ToString(CultureInfo.InvariantCulture);
                if (options.UsesM15Core && operation is IForLoopOperation loop)
                { result.AddRange(ExpandLoop(loop, key + "/loop", depth + 1)); continue; }
                if (operation is IReturnOperation returned)
                { if (returned.ReturnedValue != null) Error("UnsupportedProcess", "Hardware processes return no CLR value.", operation, "M01-REJ-HOST"); break; }
                if (operation is IConditionalOperation conditional && conditional.Type == null)
                {
                    // Continuation passing normalizes guard returns and explicit if/else into one finite decision tree.
                    var rest = operations.Skip(i + 1);
                    var yes = Snapshot(Flatten(conditional.WhenTrue).Concat(rest));
                    var no = Snapshot((conditional.WhenFalse == null ? Enumerable.Empty<IOperation>() : Flatten(conditional.WhenFalse)).Concat(rest));
                    result.AddRange(Condition(conditional.Condition, yes, no, key, depth + 1)); return result;
                }
                if (operation is IVariableDeclarationGroupOperation group)
                {
                    foreach (var declaration in group.Declarations) foreach (var declarator in declaration.Declarators)
                    {
                        if (declarator.Symbol.IsConst) continue;
                        if (options.UsesM15Core)
                        {
                            var groupLocal = PrepareLocal(declarator.Symbol, declarator);
                            var groupInitializer = declarator.Initializer?.Value ?? declaration.Initializer?.Value;
                            if (groupLocal != null && groupInitializer != null) result.AddRange(AssignValue(declarator, key + "/local/" + values.SourceRole(declarator.Syntax), groupLocal, groupInitializer));
                            continue;
                        }
                        var local = Local(declarator.Symbol);
                        if (local?.HardwareType == null) { Error("UnsupportedLocal", "Process locals require explicit hardware values or exact predicates.", declarator, "M01-STATE-LOCAL"); continue; }
                        var initializer = declarator.Initializer?.Value ?? declaration.Initializer?.Value;
                        if (initializer != null)
                        {
                            var value = Value(initializer, key + "/local/" + local.Id);
                            if (value != null) result.Add(Statement(declarator, key + "/local/" + local.Id, IrStatementKind.AssignLocal, value, local.Id));
                        }
                    }
                    continue;
                }
                if (operation is IExpressionStatementOperation expression) operation = expression.Operation;
                if (operation is ISimpleAssignmentOperation assignment && assignment.Target is ILocalReferenceOperation targetLocal)
                {
                    if (options.UsesM15Core)
                    {
                        if (values.IndexValues.ContainsKey(targetLocal.Local)) { Error("UnsupportedProcess", "Static-loop indices cannot be reassigned by their bodies.", assignment, "M15-LOOP"); continue; }
                        var groupLocal = values.LocalValues.TryGetValue(targetLocal.Local, out var found) ? found : PrepareLocal(targetLocal.Local, assignment);
                        if (groupLocal != null) result.AddRange(AssignValue(assignment, key, groupLocal, assignment.Value));
                        continue;
                    }
                    var local = Local(targetLocal.Local);
                    if (local?.HardwareType == null) { Error("UnsupportedLocal", "Assignment target must be an admitted evaluation local.", assignment, "M01-STATE-LOCAL"); continue; }
                    var value = Value(assignment.Value, key + "/value");
                    if (value != null) result.Add(Statement(assignment, key, IrStatementKind.AssignLocal, value, local.Id));
                    continue;
                }
                if (operation is IInvocationOperation call && api.IsIntrinsic(call.TargetMethod) && (call.TargetMethod.Name == "Next" || call.TargetMethod.Name == "Drive" || options.IsM31 && call.TargetMethod.Name == "Release"))
                {
                    if (options.UsesM15Core) { result.AddRange(WriteValue(call, key)); continue; }
                    var args = call.Arguments.OrderBy(a => a.Parameter.Ordinal).Select(a => a.Value).ToArray();
                    var field = args[0] as IFieldReferenceOperation;
                    var target = field == null ? null : design.Storage.FirstOrDefault(s => s.Instance == process.Instance && s.Key == ApiSymbols.DeclarationKey(field.Field));
                    var value = Value(args[1], key + "/value");
                    if (target == null) Error("InvalidHandle", "Write requires the current instance's bound destination.", call, "M01-STATE-WRITE");
                    else if (value != null) result.Add(Statement(call, key, call.TargetMethod.Name == "Next" ? IrStatementKind.Next : IrStatementKind.Drive, value, target.Id));
                    continue;
                }
                Error("UnsupportedProcess", "Statement is outside the finite hardware process grammar.", operation, "M01-REJ-HOST");
            }
            return result;
        }
        private IReadOnlyList<IrStatement> Condition(IOperation condition, IReadOnlyList<IOperation> yes, IReadOnlyList<IOperation> no, string role, int depth)
        {
            int inversions = 0;
            while (condition is IUnaryOperation unary && unary.OperatorKind == UnaryOperatorKind.Not && unary.Type.SpecialType == SpecialType.System_Boolean)
            {
                token.ThrowIfCancellationRequested();
                if (++inversions > 128) { Error("ResourceLimit", "Predicate nesting exceeds the prototype depth budget.", condition, "M01-LOGIC-CONTROL"); return Array.Empty<IrStatement>(); }
                condition = unary.Operand; var temporary = yes; yes = no; no = temporary;
            }
            var value = Value(condition, role + "/condition");
            if (value == null) return Array.Empty<IrStatement>();
            options.ProductionBudget?.Reserve(values.Source(condition.Syntax));
            var statement = new IrStatement(process.Instance, process.Key + "/" + role, values.Source(condition.Syntax), IrStatementKind.If, value.Id,
                whenTrue: Sequence(yes, role + "/true", depth), whenFalse: Sequence(no, role + "/false", depth));
            values.RecordLoopOrigin(statement); return new[] { statement };
        }
        private IrExpression Value(IOperation operation, string role)
        { values.BeginValue(operation, role); return values.Lower(operation, 0); }
        private ElaboratedLocal Local(ILocalSymbol symbol)
        { var syntax = symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token); return syntax == null ? null : process.Locals.FirstOrDefault(l => l.Source.Start == syntax.SpanStart); }
        private IrStatement Statement(IOperation source, string role, IrStatementKind kind, IrExpression value, string target)
        {
            var location = values.Source(source.Syntax);
            options.ProductionBudget?.Reserve(location);
            var statement = new IrStatement(process.Instance, process.Key + "/" + role, location, kind, value.Id, target);
            values.RecordLoopOrigin(statement); return statement;
        }
        private void Error(string code, string message, IOperation operation, string rule)
            => findings.Add(new FrontendFinding(code, message, operation == null ? process.Source : values.Source(operation.Syntax), ruleId: rule));
    }
}
