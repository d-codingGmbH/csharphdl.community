using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

internal static class EdaJobFiles
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy=JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow };
    internal static EdaJobException Error(string code) => new(code,"Owned local EDA job boundary: "+code+".");
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static void RejectLinks(string path)
    {
        for (string? p=Path.GetFullPath(path);p is not null;p=Path.GetDirectoryName(p))
        {
            FileSystemInfo info=Directory.Exists(p)?new DirectoryInfo(p):new FileInfo(p);
            if(info.LinkTarget is not null || info.Exists && (info.Attributes & FileAttributes.ReparsePoint)!=0) throw Error("Redirect");
        }
    }
    // This first process/storage backend is deliberately macOS-only, matching its
    // actual qualification. Darwin lstat: dev_t(4), mode_t(2), nlink_t(2).
    [DllImport("libc",EntryPoint="lstat",SetLastError=true)] private static extern int Stat(string path,IntPtr data);
    internal static void Regular(string path)
    {
        RejectLinks(path);if(!OperatingSystem.IsMacOS())throw Error("HostUnqualified");
        IntPtr data=Marshal.AllocHGlobal(512);
        try
        {
            if(Stat(path,data)!=0)throw Error("MissingFile");
            int mode=unchecked((ushort)Marshal.ReadInt16(data,4)),links=unchecked((ushort)Marshal.ReadInt16(data,6));
            if((mode & 0xf000)!=0x8000 || links!=1)throw Error("UnownedFile");
        }
        finally{Marshal.FreeHGlobal(data);}
    }
    internal static byte[] Read(string path,long max)
    {
        Regular(path);using var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(f.Length>max)throw Error("FileLimit");using var bytes=new MemoryStream();var buffer=new byte[8192];int n;
        while((n=f.Read(buffer))>0){if(bytes.Length+n>max)throw Error("FileLimit");bytes.Write(buffer,0,n);}Regular(path);return bytes.ToArray();
    }
    internal static FileStream OpenBounded(string path, long maximum)
    {
        Regular(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768);
        if (stream.Length <= maximum) return stream;
        stream.Dispose();
        throw Error("FileLimit");
    }

    internal static string Hash(Stream stream, long maximum, CancellationToken token = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[32768];
        long length = 0;
        int read;
        while ((read = stream.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            length += read;
            if (length > maximum) throw Error("FileLimit");
            hash.AppendData(buffer.AsSpan(0, read));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static string HashFile(string path, long maximum)
    {
        using var stream = OpenBounded(path, maximum);
        string hash = Hash(stream, maximum);
        Regular(path);
        return hash;
    }
    internal static JsonElement Payload(string path,int max=262144)
    {
        var d=CanonicalJson.Parse(Read(path,max),max);CanonicalJson.VerifyIntegrity(d);
        if(d.EnumerateObject().Count()!=3 || d.GetProperty("schema").GetString()!="chdl.eda.local-job-control.v1")throw Error("ControlVersion");
        return d.GetProperty("payload").Clone();
    }
    internal static T ReadWrapped<T>(string path,int max=262144)
    {
        try{return JsonSerializer.Deserialize<T>(Payload(path,max),Json)??throw Error("ControlData");}
        catch(Exception e)when(e is JsonException or ProtocolContractException or InvalidOperationException){throw Error("ControlData");}
    }
    internal static byte[] Wrap(object payload) => Encoding.UTF8.GetBytes(CanonicalJson.Canonical(CanonicalJson.Seal(CanonicalJson.Parse(JsonSerializer.Serialize(new {schema="chdl.eda.local-job-control.v1",payload},Json)))));
    internal static void Atomic(string path,byte[] bytes,int max=262144)
    {
        RejectLinks(path);if(File.Exists(path))Regular(path);if(bytes.Length>max)throw Error("ControlLimit");
        string temporary=path+".tmp."+Guid.NewGuid().ToString("N");
        try{using(var f=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){f.Write(bytes);f.Flush(true);}File.Move(temporary,path,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    internal static IReadOnlyList<EdaJobArtifact> Scan(string root,IReadOnlySet<string> allowed,long maxBytes,bool requireAll)
    {
        RejectLinks(root);var found=new List<EdaJobArtifact>();long bytes=0;int entries=0;
        void Walk(string directory,int depth)
        {
            if(depth>16)throw Error("TreeLimit");
            foreach(string p in Directory.EnumerateFileSystemEntries(directory))
            {
                if(++entries>256)throw Error("TreeLimit");RejectLinks(p);string rel=Path.GetRelativePath(root,p).Replace('\\','/');
                if(Directory.Exists(p)){if(!allowed.Any(x=>x.StartsWith(rel+"/",StringComparison.Ordinal)))throw Error("UnownedArtifact");Walk(p,depth+1);}
                else
                {
                    Regular(p);if(!allowed.Contains(rel))throw Error("UnownedArtifact");long length=new FileInfo(p).Length;
                    if((bytes+=length)>maxBytes)throw Error("StorageLimit");
                    // No hashing mutable outputs during process execution.
                    found.Add(new(rel,requireAll?HashFile(p,maxBytes):"",length));
                }
            }
        }
        Walk(root,0);if(requireAll&&!found.Select(x=>x.LogicalPath).ToHashSet(StringComparer.Ordinal).SetEquals(allowed))throw Error("MissingArtifact");
        return found.OrderBy(x=>x.LogicalPath,StringComparer.Ordinal).ToArray();
    }
}
