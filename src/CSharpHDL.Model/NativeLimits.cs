using System;
using System.Collections.Generic;

namespace CSharpHDL.Model
{
    /// <summary>Immutable requests for the selected schema4 catalog; only verification admits reduced limits.</summary>
    public sealed class NativeLimits
    {
        public const int MaximumBanks = 128;
        public const int MaximumRegisterArtifacts = 3 * MaximumBanks;
        public const long MaximumGeneratedRegisterBytes = 16L * 1024 * 1024;
        public const int MaximumSourceFiles = 4096;
        public const int MaximumSourceFileBytes = 8 * 1024 * 1024;
        public const long MaximumSourceCatalogCharacters = 64L * 1024 * 1024;
        public const long MaximumSourceCatalogBytes = 128L * 1024 * 1024;

        public NativeLimits(int maxCatalogItems = 1000000, int maxProducerWork = 1000000,
            long maxDecodedWork = 67108864, long maxTextCharacters = 67108864, int maxBanks = 4,
            int maxWordsPerBank = 32, int maxArtifacts = 32, int maxGeneratedFileBytes = 1048576,
            long maxGeneratedTotalBytes = 4194304, int maxSourceFiles = 64,
            int maxSourceFileBytes = 1048576, long maxSourceCatalogCharacters = 16777216)
        {
            MaxCatalogItems = maxCatalogItems; MaxProducerWork = maxProducerWork;
            MaxDecodedWork = maxDecodedWork; MaxTextCharacters = maxTextCharacters; MaxBanks = maxBanks;
            MaxWordsPerBank = maxWordsPerBank; MaxArtifacts = maxArtifacts;
            MaxGeneratedFileBytes = maxGeneratedFileBytes; MaxGeneratedTotalBytes = maxGeneratedTotalBytes;
            MaxSourceFiles = maxSourceFiles; MaxSourceFileBytes = maxSourceFileBytes;
            MaxSourceCatalogCharacters = maxSourceCatalogCharacters;
        }
        public int MaxCatalogItems { get; } public int MaxProducerWork { get; }
        public long MaxDecodedWork { get; } public long MaxTextCharacters { get; }
        public int MaxBanks { get; } public int MaxWordsPerBank { get; } public int MaxArtifacts { get; }
        public int MaxGeneratedFileBytes { get; } public long MaxGeneratedTotalBytes { get; }
        public int MaxSourceFiles { get; } public int MaxSourceFileBytes { get; }
        public long MaxSourceCatalogCharacters { get; }
        public static StructuredLimits CreateScalarLimits() => new StructuredLimits(maxExpansionWork: 1000000,
            maxCanonicalCharacters: 67108864, maxRuntimeWork: 1000000000);

        public static NativeLimits ForSources(IReadOnlyCollection<IrSourceFile> sources)
            => ForRegisterModel(sources, 0);

        public static NativeLimits ForRegisterModel(IReadOnlyCollection<IrSourceFile> sources, int bankCount)
            => ForRegisterModel(sources, bankCount, false);

        public static NativeLimits ForRegisterModel(IReadOnlyCollection<IrSourceFile> sources, int bankCount, bool wideRegisterMap)
        {
            var original = new NativeLimits();
            long characters = 0;
            bool expandedSources = sources.Count > original.MaxSourceFiles;
            if (!expandedSources)
            {
                foreach (var source in sources)
                {
                    characters += source.Utf16Length;
                    if (source.Utf16Length > original.MaxSourceFileBytes || characters > original.MaxSourceCatalogCharacters)
                    {
                        expandedSources = true;
                        break;
                    }
                }
            }
            bool expandedBanks = bankCount > original.MaxBanks;
            if (!expandedSources && !expandedBanks && !wideRegisterMap) return original;
            return new NativeLimits(
                maxBanks: expandedBanks ? MaximumBanks : original.MaxBanks,
                maxWordsPerBank: wideRegisterMap ? NativeRegisterBank.WideWords : original.MaxWordsPerBank,
                maxArtifacts: expandedBanks ? MaximumRegisterArtifacts : original.MaxArtifacts,
                maxGeneratedTotalBytes: expandedBanks ? MaximumGeneratedRegisterBytes : original.MaxGeneratedTotalBytes,
                maxSourceFiles: expandedSources ? MaximumSourceFiles : original.MaxSourceFiles,
                maxSourceFileBytes: expandedSources ? MaximumSourceFileBytes : original.MaxSourceFileBytes,
                maxSourceCatalogCharacters: expandedSources ? MaximumSourceCatalogCharacters : original.MaxSourceCatalogCharacters);
        }
        internal void CountInto(NativeCounter c)
        {
            c.Item(); c.Text(NativeCounter.N(MaxCatalogItems), NativeCounter.N(MaxProducerWork), NativeCounter.N(MaxDecodedWork),
                NativeCounter.N(MaxTextCharacters), NativeCounter.N(MaxBanks), NativeCounter.N(MaxWordsPerBank), NativeCounter.N(MaxArtifacts),
                NativeCounter.N(MaxGeneratedFileBytes), NativeCounter.N(MaxGeneratedTotalBytes), NativeCounter.N(MaxSourceFiles),
                NativeCounter.N(MaxSourceFileBytes), NativeCounter.N(MaxSourceCatalogCharacters));
        }
    }
}
