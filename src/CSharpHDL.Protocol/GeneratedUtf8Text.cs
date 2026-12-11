using System.Security.Cryptography;
using System.Text;

namespace CSharpHDL.Protocol;

/// <summary>Encodes already-budgeted generated text without flattening its UTF-16 buffer.</summary>
public static class GeneratedUtf8Text
{
    public static (byte[] Bytes, string Sha256) Encode(StringBuilder text, int byteLength, int maximumBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (byteLength is < 1 || byteLength > maximumBytes)
            throw new ProtocolContractException("PayloadLimit", "Generated text exceeds its selected byte budget.");
        var bytes = new byte[byteLength];
        var encoder = new UTF8Encoding(false, true).GetEncoder();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int offset = 0;
        foreach (var chunk in text.GetChunks())
        {
            ReadOnlySpan<char> remaining = chunk.Span;
            while (!remaining.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int characters = Math.Min(4096, remaining.Length);
                int written = encoder.GetBytes(remaining[..characters], bytes.AsSpan(offset), flush: false);
                hash.AppendData(bytes, offset, written);
                offset += written;
                remaining = remaining[characters..];
            }
        }
        int tail = encoder.GetBytes(ReadOnlySpan<char>.Empty, bytes.AsSpan(offset), flush: true);
        hash.AppendData(bytes, offset, tail);
        offset += tail;
        if (offset != byteLength || bytes.AsSpan().IndexOf((byte)0) >= 0)
            throw new ProtocolContractException("GeneratedEncoding", "Exact nonempty UTF-8 generated text is required.");
        return (bytes, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
