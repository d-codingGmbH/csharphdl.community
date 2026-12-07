using System.Text;

namespace CSharpHDL.Verilog.Artifacts;

internal static class VerilogFileBoundary
{
    internal static void RejectLinks(string path)
    {
        if(!Path.IsPathFullyQualified(path))throw new VerilogContractException("ResourcePath","An explicit absolute owned resource is required.");
        string? cursor=Path.GetFullPath(path);
        while(cursor is not null)
        {
            if(new FileInfo(cursor).LinkTarget is not null||((File.Exists(cursor)||Directory.Exists(cursor))&&(File.GetAttributes(cursor)&FileAttributes.ReparsePoint)!=0))
                throw new VerilogContractException("ResourceRedirected","Redirected resource ancestors/payloads are not admitted.",VerilogStatus.OwnershipMismatch);
            cursor=Path.GetDirectoryName(cursor);
        }
    }
    internal static byte[] Read(string path,int maximum,CancellationToken token)
    {
        RejectLinks(path);
        try
        {
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(stream.Length<1)throw new VerilogContractException("PayloadTruncated","Required owned payload is empty.",VerilogStatus.IntegrityMismatch);
            if(stream.Length>maximum)throw new VerilogContractException("PayloadBytes","Owned payload size exceeds its finite budget.",VerilogStatus.ResourceLimit);
            using var buffer=new MemoryStream();byte[] chunk=new byte[8192];
            while(true){token.ThrowIfCancellationRequested();int count=stream.Read(chunk);if(count==0)break;if(count>maximum-buffer.Length)throw new VerilogContractException("PayloadBytes","Owned payload grew beyond its finite budget.",VerilogStatus.ResourceLimit);buffer.Write(chunk,0,count);}
            RejectLinks(path);return buffer.ToArray();
        }
        catch(IOException){throw new VerilogContractException("PayloadUnavailable","A required owned payload is absent or unreadable.",VerilogStatus.IntegrityMismatch);}
    }
    internal static void WriteNew(string path,byte[] bytes)
    {RejectLinks(path);Directory.CreateDirectory(Path.GetDirectoryName(path)!);RejectLinks(path);using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);file.Write(bytes);file.Flush(true);}
    internal static byte[] Utf8(string text)=>new UTF8Encoding(false,true).GetBytes(text);
    internal static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
}
