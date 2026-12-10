using System;
using System.IO;
using System.Threading;
using System.Xml;

namespace CSharpHDL.Model
{
    /// <summary>Bounded exact header recognition for choosing an input cap only.
    /// This does not verify a model, source catalog, hash or execution authority.</summary>
    public static class ResolvedLogicProfileEnvelope
    {
        public static bool IsSelected(string text, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using (var input = new HeaderReader(text, cancellationToken))
                using (var reader = XmlReader.Create(input, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = 33554432
                }))
                {
                    reader.MoveToContent(); cancellationToken.ThrowIfCancellationRequested();
                    var p = IrProfile.M31;
                    return reader.NodeType == XmlNodeType.Element && reader.Name == "model" && reader.NamespaceURI.Length == 0 &&
                        reader.AttributeCount == 7 && reader.GetAttribute("id") != null && reader.GetAttribute("root") != null &&
                        reader.GetAttribute("schema") == "6" && reader.GetAttribute("profile") == p.Id &&
                        reader.GetAttribute("semantics") == p.Semantics && reader.GetAttribute("contract") == p.ContractHash &&
                        reader.GetAttribute("native") == p.NativeRules;
                }
            }
            catch (XmlException) { return false; }
        }

        private sealed class HeaderReader : StringReader
        {
            private readonly CancellationToken token;
            internal HeaderReader(string text, CancellationToken token) : base(text) { this.token = token; }
            public override int Read(char[] buffer, int index, int count)
            { token.ThrowIfCancellationRequested(); return base.Read(buffer, index, count); }
            public override int Read() { token.ThrowIfCancellationRequested(); return base.Read(); }
            public override int Peek() { token.ThrowIfCancellationRequested(); return base.Peek(); }
        }
    }
}
