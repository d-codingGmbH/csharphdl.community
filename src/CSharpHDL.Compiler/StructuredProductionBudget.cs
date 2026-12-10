using System;
using System.Collections.Generic;
using CSharpHDL.Model;

namespace CSharpHDL.Compiler
{
    // One private compilation/lowering invocation owns this budget. Public options never retain it.
    internal sealed class StructuredProductionBudget
    {
        private readonly int MaxItems, MaxCharacters;
        internal StructuredProductionBudget(bool expanded = false, bool m17 = false)
        {
            MaxItems = expanded ? 1000000 : 100000;
            MaxCharacters = expanded ? 67108864 : 16777216;
            if (m17) NativeSources = new NativeSourceCatalog();
        }
        internal NativeSourceCatalog NativeSources { get; }
        private int items, sourceCharacters, metadataCharacters;
        private readonly HashSet<object> sources = new HashSet<object>();
        private IrSource location;
        internal void Reserve(IrSource source, int count = 1)
        {
            if (source != null) location = source;
            if (count < 0 || count > MaxItems - items) throw Limit(source ?? location, "M15 cumulative producer work/element allocation exceeds its finite budget.");
            items += count;
        }
        internal void SourceText(object sourceIdentity, int length)
        {
            if (sources.Contains(sourceIdentity)) return;
            if (length < 0 || length > MaxCharacters - sourceCharacters)
                throw Limit(location, "M15 source catalog exceeds its finite total character budget.");
            sourceCharacters += length;
            sources.Add(sourceIdentity);
        }
        internal void TextLength(IrSource source, int length)
        {
            if (source != null) location = source;
            if (length < 0 || length > MaxCharacters - metadataCharacters) throw Limit(source ?? location, "Producer metadata text exceeds its finite character budget.");
            metadataCharacters += length;
        }
        internal void Text(IrSource source, params string[] values)
        {
            if (source != null) location = source;
            foreach (var value in values)
            {
                if (value == null) continue;
                if (value.Length > MaxCharacters - metadataCharacters)
                    throw Limit(source ?? location, "M15 producer metadata text exceeds its finite character budget.");
                metadataCharacters += value.Length;
            }
        }
        private static StructuredProductionLimitException Limit(IrSource source, string message)
            => new StructuredProductionLimitException(new FrontendFinding("ResourceLimit", message, source, ruleId: "M01-BND-HOST"));
    }
    internal sealed class StructuredProductionLimitException : Exception
    {
        internal StructuredProductionLimitException(FrontendFinding finding) : base(finding.Message) { Finding = finding; }
        internal FrontendFinding Finding { get; }
    }
}
