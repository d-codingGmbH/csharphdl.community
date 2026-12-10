using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using CSharpHDL.Model;
using Microsoft.CodeAnalysis;

namespace CSharpHDL.Compiler
{
    // One analysis owns the immutable Roslyn trees, normalized paths and their UTF-8 identities.
    internal sealed class NativeSourceCatalog
    {
        private readonly Dictionary<SyntaxTree, IrSourceFile> files = new Dictionary<SyntaxTree, IrSourceFile>();
        private readonly Dictionary<string, SyntaxTree> paths = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        private const int ChunkCharacters = 4096;
        private static readonly UTF8Encoding Encoding = new UTF8Encoding(false, true);
        private readonly char[] characters = new char[ChunkCharacters];
        private readonly byte[] bytes = new byte[Encoding.GetMaxByteCount(ChunkCharacters)];
        private long totalCharacters, totalBytes;

        internal bool Contains(string path) => paths.ContainsKey(path);
        internal SyntaxTree Tree(string path) => paths[path];

        internal IrSourceFile Read(SyntaxTree tree, string root, CancellationToken token, bool requirePath = true)
        {
            token.ThrowIfCancellationRequested();
            if (files.TryGetValue(tree, out var existing))
            {
                if (requirePath && existing.Path.Length == 0) throw InvalidPath();
                return existing;
            }
            string path;
            try { path = SourcePaths.Relative(tree.FilePath, root); }
            catch (ArgumentException)
            {
                if (requirePath) throw InvalidPath();
                path = "";
            }
            if (paths.ContainsKey(path))
                throw Finding("DuplicateSource", "M17 source identity is repeated: " + path + ".", files[paths[path]]);
            var source = tree.GetText(token);
            if (files.Count >= NativeLimits.MaximumSourceFiles)
                throw Limit(path, "source files", files.Count + 1, NativeLimits.MaximumSourceFiles);
            if (source.Length > NativeLimits.MaximumSourceFileBytes)
                throw Limit(path, "source UTF-16 units", source.Length, NativeLimits.MaximumSourceFileBytes);
            if (source.Length > NativeLimits.MaximumSourceCatalogCharacters - totalCharacters)
                throw Limit(path, "catalog UTF-16 units", totalCharacters + source.Length, NativeLimits.MaximumSourceCatalogCharacters);
            var encoder = Encoding.GetEncoder();
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                int utf8 = 0;
                try
                {
                    for (int offset = 0; offset < source.Length;)
                    {
                        token.ThrowIfCancellationRequested();
                        int size = Math.Min(characters.Length, source.Length - offset);
                        source.CopyTo(offset, characters, 0, size);
                        offset += size;
                        int length = encoder.GetBytes(characters, 0, size, bytes, 0, offset == source.Length);
                        utf8 += length;
                        if (utf8 > NativeLimits.MaximumSourceFileBytes)
                            throw Limit(path, "source UTF-8 bytes", utf8, NativeLimits.MaximumSourceFileBytes);
                        if (utf8 > NativeLimits.MaximumSourceCatalogBytes - totalBytes)
                            throw Limit(path, "catalog UTF-8 bytes", totalBytes + utf8, NativeLimits.MaximumSourceCatalogBytes);
                        hash.AppendData(bytes, 0, length);
                    }
                }
                catch (EncoderFallbackException) { throw Finding("InvalidSource", "M17 source is not valid Unicode: " + path + ".", null); }
                string digest = string.Concat(hash.GetHashAndReset().Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
                var file = new IrSourceFile(path, digest, source.Length);
                files.Add(tree, file);
                if (path.Length != 0) paths.Add(path, tree);
                totalCharacters += file.Utf16Length;
                totalBytes += utf8;
                return file;
            }
        }

        private static StructuredProductionLimitException InvalidPath()
            => Finding("InvalidSourcePath", "M17 hardware source requires a normalized path under the declared root.", null);

        private static StructuredProductionLimitException Limit(string path, string name, long used, long limit)
            => Finding("ResourceLimit", FormattableString.Invariant($"M17 {name} reaches {used}, above {limit}, while reading {path}."), null);

        private static StructuredProductionLimitException Finding(string code, string message, IrSourceFile file)
            => new StructuredProductionLimitException(new FrontendFinding(code, message,
                file == null ? null : new IrSource(file.Path, file.Hash, 0, 0, file.Path), ruleId: "M01-BND-HOST"));
    }
}
