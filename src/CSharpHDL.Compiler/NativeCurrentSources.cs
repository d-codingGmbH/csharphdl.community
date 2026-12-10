using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis.CSharp;

namespace CSharpHDL.Compiler
{
    /// <summary>Explicit current-original source revalidation. Embedded artifact
    /// text alone never establishes that the current generator produced it.</summary>
    public sealed class NativeCurrentSources
    {
        private NativeCurrentSources(HardwareModel model, string contentHash,
            IEnumerable<NativeGeneratedSource> generatedSources, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Model = model; ContentHash = contentHash;
            ConfigurationHash = model.RegisterMetadata.ConfigurationHash(model.Metadata.Configuration, model.MemoryMetadata, token);
            var sources = new Dictionary<string, IrSourceFile>(StringComparer.Ordinal);
            foreach (var source in model.Sources)
            { token.ThrowIfCancellationRequested(); sources.Add(source.Path, source); }
            Sources = new ReadOnlyDictionary<string, IrSourceFile>(sources);
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var artifact in model.RegisterMetadata.Artifacts)
            { token.ThrowIfCancellationRequested(); paths.Add(artifact.RelativePath); }
            IEnumerable<NativeGeneratedSource> CurrentGenerated()
            {
                foreach (var source in generatedSources)
                { token.ThrowIfCancellationRequested(); if (paths.Contains(source.RelativePath)) yield return source; }
            }
            GeneratedSources = NativeGeneratedSource.Copy(CurrentGenerated());
            token.ThrowIfCancellationRequested();
        }
        public HardwareModel Model { get; }
        public string ContentHash { get; }
        public string ConfigurationHash { get; }
        public IReadOnlyDictionary<string, IrSourceFile> Sources { get; }
        public IReadOnlyList<NativeGeneratedSource> GeneratedSources { get; }

        /// <summary>Analyze original trees with the current implementation and
        /// require the exact descriptor before returning current source data.
        /// The caller supplies original model source trees and references; this
        /// operation performs no discovery, filesystem access or execution.</summary>
        public static NativeCurrentSources Revalidate(CSharpCompilation originals, ModelDescriptor descriptor,
            ElaborationOptions options = null, CancellationToken token = default(CancellationToken))
        {
            if (originals == null) throw new ArgumentNullException(nameof(originals));
            if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
            token.ThrowIfCancellationRequested();
            if (descriptor.CanonicalIr.Length > 67108864)
                throw Failure("ResourceLimit", "M17 current-source descriptor exceeds its finite canonical bound.");
            if (descriptor.Name.Length < 1 || descriptor.Name.Length > 4096 ||
                descriptor.FrontendVersion != "m17-frontend-v1" || !Hash(descriptor.ContentHash))
                throw Failure("StaleSource", "The descriptor envelope is not the exact current M17 source profile.");
            var selected = options ?? ElaborationOptions.ForProject(null, IrProfile.M17.Id);
            if (!selected.IsM17)
                throw Failure("UnsupportedProfile", "Current M17 source revalidation requires the exact M17 selection.");
            return FromCatalog(CompilationFrontend.Analyze(originals, selected, token), descriptor.Name, descriptor.ContentHash, descriptor.CanonicalIr, token);
        }

        /// <summary>Bind the selected current model to a hash read from a compiled catalog.</summary>
        public static NativeCurrentSources FromCatalog(FrontendCompilation result, string name, string hash, CancellationToken token = default(CancellationToken))
            => FromCatalog(result, name, hash, null, token);

        private static NativeCurrentSources FromCatalog(FrontendCompilation result, string name, string hash, string canonicalIr, CancellationToken token)
        {
            if (!result.Success)
            {
                if (result.Findings.Count > 256)
                    throw Failure("ResourceLimit", "Complete current-source findings exceed the finite diagnostic bound.");
                if (result.Findings.Count != 0)
                    throw new InvalidIrException(result.Findings.Select(f => new IrFinding(f.Code, f.Message, "", f.Source)).ToArray());
                throw Failure("StaleSource", "Current original C# did not produce a valid complete M17 model.");
            }
            var candidates = result.Models.Where(m => m.Name == name).ToArray();
            if (candidates.Length != 1 || !IrProfile.IsM17(candidates[0].Model.Profile))
                throw Failure("StaleSource", "The descriptor root is absent from the current original compilation.");
            var model = candidates[0].Model;
            var canonical = CanonicalIr.Serialize(model, token);
            token.ThrowIfCancellationRequested();
            var contentHash = IrIdentity.Hash(canonical);
            token.ThrowIfCancellationRequested();
            if ((canonicalIr != null && !string.Equals(canonical, canonicalIr, StringComparison.Ordinal)) ||
                !string.Equals(contentHash, hash, StringComparison.Ordinal))
                throw Failure("StaleSource", "Current original declarations, configuration or generated artifacts differ from the descriptor.",
                    model.Instances.FirstOrDefault(i => i.Instance == model.Root)?.Source);
            return new NativeCurrentSources(model, contentHash, result.GeneratedSources, token);
        }
        private static bool Hash(string value)
        {
            if (value.Length != 64) return false;
            foreach (char c in value) if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) return false;
            return true;
        }
        private static InvalidIrException Failure(string code, string message, IrSource source = null)
            => new InvalidIrException(new[] { new IrFinding(code, message, "", source) });
    }
}
