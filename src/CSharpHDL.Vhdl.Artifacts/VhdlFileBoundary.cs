using System.Text;

namespace CSharpHDL.Vhdl.Artifacts;

internal static class VhdlFileBoundary
{
    internal static void RejectLinks(string path)
    {
        if(!Path.IsPathFullyQualified(path))throw new VhdlContractException("ResourcePath","An explicit absolute owned resource is required.");
        string? cursor=Path.GetFullPath(path);
        while(cursor is not null)
        {
            if(new FileInfo(cursor).LinkTarget is not null||((File.Exists(cursor)||Directory.Exists(cursor))&&(File.GetAttributes(cursor)&FileAttributes.ReparsePoint)!=0))
                throw new VhdlContractException("ResourceRedirected","Redirected resource ancestors/payloads are not admitted.",VhdlStatus.OwnershipMismatch);
            cursor=Path.GetDirectoryName(cursor);
        }
    }
    internal static byte[] Read(string path,int maximum,CancellationToken token)
    {
        RejectLinks(path);
        try
        {
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(stream.Length<1)throw new VhdlContractException("PayloadTruncated","Required owned payload is empty.",VhdlStatus.IntegrityMismatch);
            if(stream.Length>maximum)throw new VhdlContractException("PayloadBytes","Owned payload size exceeds its finite budget.",VhdlStatus.ResourceLimit);
            using var buffer=new MemoryStream();byte[] chunk=new byte[8192];
            while(true){token.ThrowIfCancellationRequested();int count=stream.Read(chunk);if(count==0)break;if(count>maximum-buffer.Length)throw new VhdlContractException("PayloadBytes","Owned payload grew beyond its finite budget.",VhdlStatus.ResourceLimit);buffer.Write(chunk,0,count);}
            RejectLinks(path);return buffer.ToArray();
        }
        catch(IOException){throw new VhdlContractException("PayloadUnavailable","A required owned payload is absent or unreadable.",VhdlStatus.IntegrityMismatch);}
    }
    internal static void WriteNew(string path,byte[] bytes)
    {RejectLinks(path);Directory.CreateDirectory(Path.GetDirectoryName(path)!);RejectLinks(path);using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);file.Write(bytes);file.Flush(true);}
    internal static byte[] Utf8(string text)=>new UTF8Encoding(false,true).GetBytes(text);
    internal static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
}
