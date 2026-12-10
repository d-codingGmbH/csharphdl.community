using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace CSharpHDL.Model
{
    // Only the additive schema4 constructor selects this ledger. Old constructors
    // keep their exact legacy/schema3 branches and limits.
    internal sealed class NativeTopCopyBudget
    {
        private long records, characters, elements, sourceCharacters;
        private int files;
        private IrSource source;
        private string element = "";
        private readonly NativeLimits limits;
        private readonly int maxSourceFiles, maxSourceFileBytes;
        private readonly long maxSourceCharacters;
        internal NativeTopCopyBudget(string root, string id, IrProfile profile, StructuredModelMetadata scalar,
            MemoryModelMetadata memory, NativeModelMetadata registers)
        {
            limits = registers?.Limits ?? new NativeLimits();
            maxSourceFiles = Math.Min(NativeLimits.MaximumSourceFiles, registers?.Limits.MaxSourceFiles ?? NativeLimits.MaximumSourceFiles);
            maxSourceFileBytes = Math.Min(NativeLimits.MaximumSourceFileBytes, registers?.Limits.MaxSourceFileBytes ?? NativeLimits.MaximumSourceFileBytes);
            maxSourceCharacters = Math.Min(NativeLimits.MaximumSourceCatalogCharacters, registers?.Limits.MaxSourceCatalogCharacters ?? NativeLimits.MaximumSourceCatalogCharacters);
            Charge((scalar?.ItemCount ?? 0) + (memory?.ItemCount ?? 0) + (registers?.ItemCount ?? 0),
                (scalar?.WorkCount ?? 0) + (memory?.WorkCount ?? 0) + (registers?.WorkCount ?? 0));
            Text(root, id, profile.Id, profile.Semantics, profile.ContractHash, profile.NativeRules);
        }
        private void Charge(long count, long text)
        {
            if (count < 0 || text < 0 || count > Math.Min(1000000, Math.Min(limits.MaxCatalogItems, limits.MaxProducerWork)) - records ||
                text > Math.Min(67108864, Math.Min(limits.MaxDecodedWork, limits.MaxTextCharacters)) - characters)
                throw new InvalidIrException(new[] { new IrFinding("ResourceLimit", "M17 model construction exceeds its shared finite record/text budget.", element, source) });
            records += count; characters += text;
        }
        internal void Text(params string[] values) { foreach (var value in values) if (value != null) Charge(0, value.Length); }
        internal void File(IrSourceFile file)
        {
            // Neutral data exposes decoded UTF16 length only. Frontend admission
            // later proves the separate original UTF8 file-byte bound.
            if (files >= maxSourceFiles || file.Utf16Length > maxSourceFileBytes ||
                file.Utf16Length > 0 && file.Utf16Length > maxSourceCharacters - sourceCharacters)
                throw M17DataError();
            files++; if (file.Utf16Length > 0) sourceCharacters += file.Utf16Length;
            Charge(1, 0); Text(file.Path, file.Hash);
        }
        internal void Element(IrElement value)
        {
            element = value.Id; source = value.Source;
            if (elements >= 100000) throw M17DataError(); elements++;
            Charge(1, 0); Text(value.Id, value.Instance, value.Key);
            if (source != null) { Charge(1, 0); Text(source.Path, source.Hash, source.Declaration); }
        }
        internal void References(IEnumerable<string> values) { foreach (var value in values) { Charge(1, 0); Text(value); } }
        internal void Process(IrProcess value)
        {
            Element(value); Text(value.Clock);
            foreach (var local in value.Locals) { Element(local); Text(local.TypeId); }
            Statements(value.Body, 0);
        }
        private void Statements(IReadOnlyList<IrStatement> statements, int depth)
        {
            if (statements.Count == 0) return;
            if (depth > 128) throw M17DataError();
            foreach (var statement in statements)
            { Element(statement); Text(statement.Value, statement.Target); Statements(statement.WhenTrue, depth + 1); Statements(statement.WhenFalse, depth + 1); }
        }
        private InvalidIrException M17DataError() => new InvalidIrException(new[] { new IrFinding("ResourceLimit", "M17 scalar/source construction exceeds its finite limit.", element, source) });
        internal ReadOnlyCollection<T> Copy<T>(IEnumerable<T> values, Action<T> charge) where T : class
        {
            var result = new List<T>();
            foreach (var value in values ?? Enumerable.Empty<T>())
            {
                if (ReferenceEquals(value, null)) throw new ArgumentException("Null M17 model entries are not permitted.", nameof(values));
                charge(value); result.Add(value);
            }
            return result.AsReadOnly();
        }
    }
}
