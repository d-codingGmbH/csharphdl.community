using System.Collections.Immutable;
using CSharpHDL.Compiler;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace CSharpHDL.Generators
{
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class FoundationAnalyzer : DiagnosticAnalyzer
    {
        private static readonly DiagnosticDescriptor Loaded = new DiagnosticDescriptor(
            "CHDLF001", "Foundation adapter loaded", "Foundation analyzer inspected {0} source files",
            "CSharpHDL.Infrastructure", DiagnosticSeverity.Warning, true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Loaded);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(start =>
            {
                var summary = CompilationInspector.Inspect(start.Compilation, start.CancellationToken);
                start.RegisterSymbolAction(symbol =>
                {
                    if (symbol.Symbol.Name == "FoundationConsumer")
                        symbol.ReportDiagnostic(Diagnostic.Create(Loaded, symbol.Symbol.Locations[0], summary.SourceFileCount));
                }, SymbolKind.NamedType);
            });
        }
    }
}
