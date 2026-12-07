using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    // Failure diagnostics are reported against the caller's original compilation.
    // Successful catalogs retain their actual generated-tree locations unchanged.
    internal static class NativeFailureSources
    {
        internal static IEnumerable<FrontendFinding> Map(IEnumerable<FrontendFinding> findings,
            NativeRegisterGenerationPlan plan, CancellationToken token)
        {
            if (plan == null) return findings;
            var sources = plan.Sources.ToDictionary(s => s.RelativePath, StringComparer.Ordinal);
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            var declarations = new Dictionary<string, IrSource>(StringComparer.Ordinal);
            foreach (var bank in plan.Banks)
            {
                token.ThrowIfCancellationRequested(); declarations[bank.DeclarationKey] = bank.Source;
                foreach (var word in bank.Words) declarations[word.DeclarationKey] = word.Source;
            }
            IrSource Original(IrSource source)
            {
                token.ThrowIfCancellationRequested();
                if (source == null || !sources.TryGetValue(source.Path, out var generated)) return source;
                if (!hashes.TryGetValue(source.Path, out var hash)) { hash = IrIdentity.Hash(generated.Text); hashes.Add(source.Path, hash); }
                if (source.Hash != hash || source.Start < 0 || source.Length < 0 || (long)source.Start + source.Length > generated.Text.Length) return source;
                NativeGeneratedSpanMap chosen = null;
                foreach (var candidate in generated.SpanMap)
                {
                    token.ThrowIfCancellationRequested();
                    if (candidate.Start <= source.Start && (long)candidate.Start + candidate.Length >= (long)source.Start + source.Length &&
                        (chosen == null || candidate.Length < chosen.Length)) chosen = candidate;
                }
                return chosen != null && declarations.TryGetValue(chosen.OriginalDeclarationKey, out var original) ? original : source;
            }
            var result = new List<FrontendFinding>();
            foreach (var finding in findings)
            {
                token.ThrowIfCancellationRequested();
                result.Add(new FrontendFinding(finding.Code, finding.Message, Original(finding.Source), finding.CompilerDiagnostic,
                    finding.RuleId, finding.AdditionalSources.Select(Original)));
            }
            return result;
        }
    }
}
