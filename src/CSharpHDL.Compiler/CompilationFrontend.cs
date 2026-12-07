using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CSharpHDL.Compiler
{
    public sealed class NamedHardwareModel
    {
        public NamedHardwareModel(string name, HardwareModel model) { Name = name; Model = model; }
        public string Name { get; }
        public HardwareModel Model { get; }
    }
    public sealed class FrontendCompilation
    {
        public FrontendCompilation(IEnumerable<NamedHardwareModel> models, IEnumerable<FrontendFinding> findings, bool compilerErrors)
            : this(models, findings, compilerErrors, null) { }
        public FrontendCompilation(IEnumerable<NamedHardwareModel> models, IEnumerable<FrontendFinding> findings, bool compilerErrors, IEnumerable<NativeGeneratedSource> generatedSources)
        { Findings = Array.AsReadOnly(findings.ToArray()); HasCompilerErrors = compilerErrors; Models = Array.AsReadOnly(Findings.Count == 0 && !compilerErrors ? models.ToArray() : Array.Empty<NamedHardwareModel>()); GeneratedSources = Findings.Count == 0 && !compilerErrors ? NativeGeneratedSource.Copy(generatedSources) : Array.Empty<NativeGeneratedSource>(); }
        public IReadOnlyList<NativeGeneratedSource> GeneratedSources { get; }
        public IReadOnlyList<NamedHardwareModel> Models { get; }
        public IReadOnlyList<FrontendFinding> Findings { get; }
        public bool HasCompilerErrors { get; }
        public bool Success => !HasCompilerErrors && Findings.Count == 0;
    }
    public static class CompilationFrontend
    {
        public static FrontendCompilation Analyze(CSharpCompilation compilation, ElaborationOptions options = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            try { return AnalyzeCore(compilation, (options ?? new ElaborationOptions()).ForAnalysis(), cancellationToken); }
            catch (StructuredProductionLimitException error)
            { return new FrontendCompilation(Array.Empty<NamedHardwareModel>(), new[] { error.Finding }, false); }
            catch (InvalidIrException error)
            { return new FrontendCompilation(Array.Empty<NamedHardwareModel>(), error.Findings.Select(f => new FrontendFinding(f.Code, f.Message, f.Source, ruleId: "M01-BND-HOST")), false); }
        }
        private static FrontendCompilation AnalyzeCore(CSharpCompilation compilation, ElaborationOptions configuration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!configuration.IsSupportedProfile)
                return new FrontendCompilation(Array.Empty<NamedHardwareModel>(), new[] {
                    new FrontendFinding("UnsupportedProfile", "Requested hardware profile is not supported.", null, ruleId: "M01-BND-HOST") }, false);
            var initialApi = ApiSymbols.Create(compilation, configuration.Profile);
            var forbiddenRegister = initialApi == null ? null : NativeProfileGate.Find(compilation, initialApi, configuration, cancellationToken);
            if (forbiddenRegister != null) return new FrontendCompilation(Array.Empty<NamedHardwareModel>(), new[] { forbiddenRegister }, false);
            if (configuration.IsM17)
            {
                var prepared = NativeGenerationPlanner.Prepare(compilation, configuration, cancellationToken);
                if (prepared.Plan.Findings.Count != 0) return new FrontendCompilation(Array.Empty<NamedHardwareModel>(), prepared.Plan.Findings, false);
                compilation = prepared.AnalysisCompilation; configuration = configuration.WithRegisterPlan(prepared.Plan);
            }
            if (compilation.GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error))
                return new FrontendCompilation(Array.Empty<NamedHardwareModel>(), Array.Empty<FrontendFinding>(), true);
            var api = ApiSymbols.Create(compilation, configuration.Profile);
            if (api == null) return new FrontendCompilation(Array.Empty<NamedHardwareModel>(), configuration.UsesM15Core || configuration.UsesAsyncRegisterReset || configuration.UsesFixedPoint ? new[] {
                new FrontendFinding("UnsupportedApi", "The selected abstraction assembly/reference contract is required.", null, ruleId: "M01-BND-HOST") } : Array.Empty<FrontendFinding>(), false);
            var resolutionUse = ResolvedLogicProfileGate.Find(compilation, api, configuration, cancellationToken);
            if (resolutionUse != null) return new FrontendCompilation(Array.Empty<NamedHardwareModel>(), new[] { resolutionUse }, false);
            var profileUse = MemoryProfileGate.Find(compilation, api, configuration, cancellationToken);
            if (profileUse != null) return new FrontendCompilation(Array.Empty<NamedHardwareModel>(), new[] { profileUse }, false);
            var models = new List<NamedHardwareModel>(); var findings = new List<FrontendFinding>();
            var roots = configuration.IsM17 ? NativeGenerationPlanner.Roots(compilation, api, cancellationToken) : Types(compilation.Assembly.GlobalNamespace).Where(t => t.Arity == 0 && t.ContainingType == null && api.Attribute(t, "ModuleAttribute") != null);
            if (configuration.UsesM15Core) roots = roots.Select(t => { configuration.ProductionBudget.Reserve(null); return t; });
            foreach (var type in roots.OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = type.ToDisplayString();
                try
                {
                    var result = ProcessLowerer.LowerInAnalysis(compilation, name, configuration, cancellationToken);
                    if (result.Success) models.Add(new NamedHardwareModel(name, result.Model)); else findings.AddRange(result.Findings);
                    if (configuration.UsesM15Core && result.Findings.Any(f => f.Code == "ResourceLimit")) break;
                }
                catch (OperationCanceledException) { throw; }
                catch (StructuredProductionLimitException) { throw; }
                catch (Exception error)
                {
                    findings.Add(new FrontendFinding("InternalFailure", "Frontend failed (" + error.GetType().Name + "); no descriptor is available.", null, ruleId: "M01-BND-HOST"));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new FrontendCompilation(models, configuration.IsM17 ? NativeFailureSources.Map(findings, configuration.RegisterPlan, cancellationToken) : findings, false, configuration.RegisterPlan?.Sources);
        }
        private static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol space)
            => space.GetTypeMembers().Concat(space.GetNamespaceMembers().SelectMany(Types));
    }
}
