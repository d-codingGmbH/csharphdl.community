using System;

namespace CSharpHDL.Model
{
    /// <summary>Scaffold load evidence only; this is not a hardware model or process IR.</summary>
    public sealed class CompilationSummary
    {
        public CompilationSummary(int sourceFileCount, string descriptionGuardType)
        {
            if (sourceFileCount < 0) throw new ArgumentOutOfRangeException(nameof(sourceFileCount));
            SourceFileCount = sourceFileCount;
            DescriptionGuardType = descriptionGuardType ?? throw new ArgumentNullException(nameof(descriptionGuardType));
        }

        public int SourceFileCount { get; }
        public string DescriptionGuardType { get; }
    }
}
