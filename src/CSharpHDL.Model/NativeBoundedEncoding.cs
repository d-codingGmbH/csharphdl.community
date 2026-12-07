using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace CSharpHDL.Model
{
    // Schema4 only. The closed earlier writers retain their exact byte paths.
    internal static class NativeBoundedEncoding
    {
        internal static string Write(XElement root, int maximum, CancellationToken token)
        {
            using (var output = new BoundedText(maximum, token))
            {
                using (var writer = XmlWriter.Create(output, new XmlWriterSettings
                {
                    OmitXmlDeclaration = true, Indent = false,
                    NewLineHandling = NewLineHandling.None,
                    ConformanceLevel = ConformanceLevel.Fragment,
                    CloseOutput = false
                })) root.WriteTo(writer);
                return output.Complete();
            }
        }

        private sealed class BoundedText : TextWriter
        {
            private readonly StringBuilder text = new StringBuilder();
            private readonly int maximum;
            private readonly CancellationToken token;
            internal BoundedText(int maximum, CancellationToken token) : base(CultureInfo.InvariantCulture)
            {
                if (maximum < 1 || maximum > 67108864) throw new ArgumentOutOfRangeException(nameof(maximum));
                this.maximum = maximum; this.token = token;
            }
            public override Encoding Encoding => Encoding.Unicode;
            private void Reserve(int count)
            {
                token.ThrowIfCancellationRequested();
                if (count < 0 || count > maximum - text.Length)
                    throw new InvalidIrException(new[] { new IrFinding("ResourceLimit",
                        "Canonical M17 encoding exceeds its composed character budget before copying.", "", null) });
            }
            public override void Write(char value) { Reserve(1); text.Append(value); }
            public override void Write(string value)
            { if (value != null) { Reserve(value.Length); text.Append(value); } }
            public override void Write(char[] buffer, int index, int count)
            {
                if (buffer == null) throw new ArgumentNullException(nameof(buffer));
                if (index < 0 || count < 0 || index > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(index));
                Reserve(count); text.Append(buffer, index, count);
            }
            internal string Complete()
            {
                // The immutable final copy has the already verified finite size.
                Reserve(0); var result = text.ToString(); token.ThrowIfCancellationRequested(); return result;
            }
        }
    }
}
