using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using CSharpHDL.Compiler;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CSharpHDL.Generators
{
    public static class HardwareDiagnostics
    {
        private sealed class Entry
        {
            public Entry(string id, string title, string guidance) { Descriptor = new DiagnosticDescriptor(id, title, "{0} {1} [{2}]", "CSharpHDL", DiagnosticSeverity.Error, true); Guidance = guidance; }
            public DiagnosticDescriptor Descriptor { get; }
            public string Guidance { get; }
        }
        private static readonly Entry[] Entries = {
            new Entry("CHDL1001", "Explicit hardware type or width required", "Use a trusted positive constant width and matching signed hardware types."),
            new Entry("CHDL1002", "Invalid hardware literal or initialization", "Use a representable integer or exact-width MSB-first 01XZ pattern."),
            new Entry("CHDL1003", "Host execution in a hardware description", "Use bound hardware intrinsics; consume the generated model rather than calling a description method."),
            new Entry("CHDL1004", "Invalid static hardware structure", "Declare a finite closed hierarchy and one directed same-type connection per child input."),
            new Entry("CHDL1005", "Multiple hardware writers", "Give this destination one process or connection owner."),
            new Entry("CHDL1006", "Incomplete combinational assignment", "Drive every owned output on every path."),
            new Entry("CHDL1007", "Invalid process local", "Assign an explicitly typed evaluation local before each read."),
            new Entry("CHDL1008", "Unsupported clock or reset form", "Use one native rising clock and explicit synchronous active-high reset expressions."),
            new Entry("CHDL1009", "Unsupported hardware operation", "Use only the bounded M02 process/value operations."),
            new Entry("CHDL1010", "Invalid explicit conversion", "Check slice bounds, concat width and strict resize direction; do not use CLR default values."),
            new Entry("CHDL1011", "Hardware analysis resource limit", "Reduce the model or explicitly revise the prototype resource budget."),
            new Entry("CHDL1098", "Invalid hardware IR or source profile", "Rebuild from the current source and supported schema/profile."),
            new Entry("CHDL1099", "Hardware frontend failed", "No model was published; report a minimal reproducer.")
        };
        public static ImmutableArray<DiagnosticDescriptor> Supported => Entries.Select(e => e.Descriptor).ToImmutableArray();
        public static string Id(string code) => EntryFor(code).Descriptor.Id;
        private static Entry EntryFor(string code)
        {
            int index;
            switch (code)
            {
                case "InvalidWidth": case "UnsupportedType": case "TypeMismatch": case "ImplicitConversion": index = 0; break;
                case "InvalidLiteral": case "InvalidInitialization": case "UnsupportedNineState": index = 1; break;
                case "HostOperation": case "DynamicElaboration": case "DescriptionCall": index = 2; break;
                case "InvalidStructure": case "CyclicHierarchy": case "DuplicateInstance": case "DuplicateConnection": case "DanglingConnection": case "PortMismatch": case "NotHardwareModule": case "UnsupportedStructure": case "OpenSpecialization": case "InvalidSourcePath": case "DuplicateSource": index = 3; break;
                case "MultipleOwners": index = 4; break;
                case "IncompleteAssignment": index = 5; break;
                case "InvalidLocal": case "UnsupportedLocal": index = 6; break;
                case "InvalidTrigger": case "UnsupportedClockDomain": case "UnsupportedResetOrEdge": case "UnsupportedProcessAnnotation": index = 7; break;
                case "UnsupportedArithmetic": case "UnsupportedShift": case "UnsupportedProcess": case "UnsupportedDelay": case "UnsupportedExpression": case "UnsupportedMemory": index = 8; break;
                case "InvalidSlice": case "InvalidResize": case "InvalidConcat": case "DefaultHardwareValue": index = 9; break;
                case "ResourceLimit": index = 10; break;
                case "InternalFailure": index = 12; break;
                default: index = 11; break;
            }
            return Entries[index];
        }

        public static IReadOnlyList<Diagnostic> Create(Compilation compilation, IEnumerable<FrontendFinding> findings, string sourceRoot = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = findings.Where(f => f.CompilerDiagnostic == null && f.Code != "CSharpCompilation").ToArray();
            if (pending.Length == 0) return Array.Empty<Diagnostic>();
            var hashes = new Dictionary<SyntaxTree,string>();
            Location Locate(IrSource source)
            {
                if (source == null) return Location.None;
                foreach(var tree in compilation.SyntaxTrees.Where(t => Relative(t.FilePath,sourceRoot)==source.Path))
                {
                    var text=tree.GetText(cancellationToken);
                    if(source.Start<0||source.Length<0||(long)source.Start+source.Length>text.Length)continue;
                    if(!hashes.TryGetValue(tree,out var hash))
                    {
                        try { hash=IrIdentity.Hash(text.ToString()); }
                        catch(System.Text.EncoderFallbackException) { continue; }
                        hashes.Add(tree,hash);
                    }
                    if(hash==source.Hash)return Location.Create(tree,new TextSpan(source.Start,source.Length));
                }
                return Location.None;
            }
            Location Context()
            {
                // Some document-oriented IDE hosts drop Location.None diagnostics. Anchor project failures
                // in current syntax without claiming that a stale finding belongs to that source.
                var types=compilation.SyntaxTrees.SelectMany(t=>t.GetRoot(cancellationToken).DescendantNodes().OfType<TypeDeclarationSyntax>()).ToArray();
                var declaration=types.FirstOrDefault(t=>t is ClassDeclarationSyntax&&t.AttributeLists.Count>0)??types.FirstOrDefault();
                return declaration?.Identifier.GetLocation()??Location.None;
            }
            var result = new List<Diagnostic>(); var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var finding in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (finding.CompilerDiagnostic != null || finding.Code == "CSharpCompilation") continue;
                var entry = EntryFor(finding.Code); var location = finding.Source==null?Context():Locate(finding.Source);
                bool stale = finding.Source != null && location == Location.None;
                if (stale) entry = Entries[11];
                string key = entry.Descriptor.Id + ":" + finding.Code + ":" + finding.Source?.Path + ":" + finding.Source?.Start + ":" + finding.Source?.Length;
                if (!seen.Add(key)) continue;
                var properties = ImmutableDictionary<string, string>.Empty.Add("FindingCode", finding.Code).Add("M01Rule", finding.RuleId ?? "M01-BND-HOST");
                result.Add(Diagnostic.Create(entry.Descriptor, location, finding.AdditionalSources.Select(Locate).Where(l => l != Location.None), properties,
                    stale ? "Source provenance is stale; its span was not attached to current text." : finding.Message, entry.Guidance, finding.RuleId ?? "M01-BND-HOST"));
            }
            return result;
        }
        private static string Relative(string path, string root)
        {
            try { return SourcePaths.Relative(path, root); }
            catch (ArgumentException) { return null; }
        }
    }
}
