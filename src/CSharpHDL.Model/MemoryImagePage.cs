using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace CSharpHDL.Model
{
    /// <summary>A bounded, checksummed page with four states packed two bits per symbol.</summary>
    public sealed class MemoryImagePage
    {
        public const int WordsPerPage = 256;
        public const string Prefix = "paged-v1:";
        public const string Encoding = "AddressAscendingMsbPaged2Bit01XZ";
        private const string States = "01XZ";
        private readonly byte[] data;

        private MemoryImagePage(int width, int count, string text, byte[] data, IrSource source)
        { Width = width; Count = count; Text = text; this.data = data; Source = source; }

        public int Width { get; }
        public int Count { get; }
        public string Text { get; }
        public IrSource Source { get; }

        public static MemoryImagePage Parse(string text, IrSource source)
        {
            if (text == null || text.Length > 22_000 || !text.StartsWith(Prefix, StringComparison.Ordinal))
                throw Invalid(source);
            var fields = text.Split(':');
            if (fields.Length != 5 || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int width) ||
                !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
                fields[1] != width.ToString(CultureInfo.InvariantCulture) || fields[2] != count.ToString(CultureInfo.InvariantCulture) ||
                width < 1 || width > MemoryLimits.MaximumWordWidth || count < 1 || count > WordsPerPage)
                throw Invalid(source);
            string payload = fields[4];
            if (fields[3] != IrIdentity.Hash(Prefix + fields[1] + ":" + fields[2] + ":" + payload)) throw Invalid(source);
            byte[] data;
            try { data = Convert.FromBase64String(payload); }
            catch (FormatException) { throw Invalid(source); }
            int states = width * count;
            if (data.Length != (states + 3) / 4 || Convert.ToBase64String(data) != payload ||
                (states % 4 != 0 && (data[data.Length - 1] & ((1 << (2 * (4 - states % 4))) - 1)) != 0))
                throw Invalid(source);
            return new MemoryImagePage(width, count, text, data, source);
        }

        public string ReadWord(int index)
        {
            if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
            var bits = new char[Width];
            ReadStates(index * Width, bits);
            return new string(bits);
        }

        /// <summary>Returns bounded address-ascending 01XZ characters for a backend page literal.</summary>
        public string ReadStates()
        {
            var bits = new char[Count * Width];
            ReadStates(0, bits);
            return new string(bits);
        }

        private void ReadStates(int start, char[] target)
        {
            for (int i = 0; i < target.Length; ++i)
            {
                int position = start + i;
                target[i] = States[(data[position / 4] >> (6 - 2 * (position % 4))) & 3];
            }
        }

        private static InvalidIrException Invalid(IrSource source) =>
            new InvalidIrException(new[] { new IrFinding("InvalidMemoryImage", "Memory image page geometry, encoding or checksum differs.", "", source) });
    }

    internal sealed class PagedMemoryWords : IReadOnlyList<string>
    {
        private readonly IReadOnlyList<MemoryImagePage> pages;
        internal PagedMemoryWords(IReadOnlyList<MemoryImagePage> pages, int count)
        { this.pages = pages; Count = count; }
        public int Count { get; }
        public string this[int index] => index < 0 || index >= Count ? throw new ArgumentOutOfRangeException(nameof(index))
            : pages[index / MemoryImagePage.WordsPerPage].ReadWord(index % MemoryImagePage.WordsPerPage);
        public IEnumerator<string> GetEnumerator()
        { for (int i = 0; i < Count; ++i) yield return this[i]; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
