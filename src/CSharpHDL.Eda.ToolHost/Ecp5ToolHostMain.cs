using System.Text;
using CSharpHDL.Eda;

namespace CSharpHDL.Eda.ToolHost;

/// <summary>Explicit bounded file adapter. It launches no process and receives every input path as an argument.</summary>
public static class Ecp5ToolHostMain
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    public static Task<int> RunAsync(string[] args,CancellationToken token=default)
    {
        try
        {
            if(args.Length is <1 or >31)return Task.FromResult(2);
            var values=new Dictionary<string,string>(StringComparer.Ordinal);
            for(int n=1;n<args.Length;n+=2)if(n+1>=args.Length||!args[n].StartsWith("--",StringComparison.Ordinal)||!values.TryAdd(args[n],args[n+1]))return Task.FromResult(2);
            string Read(string key,int cap)=>ReadFile(values[key],cap);
            token.ThrowIfCancellationRequested();
            if(args[0]=="ecp5-board-profile")
            {
                Keys(values,"--profile","--declaration","--top-ports","--database","--expected");
                var ids=CSharpHDL.Protocol.CanonicalJson.Parse(Read("--expected",1024),1024);
                if(ids.EnumerateObject().Select(field=>field.Name).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(["declarationHash","topPortsHash","databaseHash"]) is false)
                    throw new Ecp5BoardException("BoardExpectedShape","/expected","Exact independently retained board input hashes required.");
                var expected=new Ecp5BoardExpected(ids.GetProperty("declarationHash").GetString()!,
                    ids.GetProperty("topPortsHash").GetString()!,ids.GetProperty("databaseHash").GetString()!);
                var input=new Ecp5BoardInput(Read("--declaration",32768),Read("--top-ports",16384),
                    Read("--database",Ecp5BoardBinding.MaxDatabaseBytes));
                var profile=Ecp5BoardBinding.Parse(Read("--profile",65536));
                Ecp5BoardBinding.ValidateForInputs(profile,input,expected);
                Console.WriteLine(CSharpHDL.Protocol.CanonicalJson.Canonical(profile.Data));
                return Task.FromResult(0);
            }
            if(args[0]=="ecp5-routed-prepare")
            {
                Keys(values,"--netlist","--sdf","--database","--source","--requirements","--binding","--context","--out");
                if(values["--out"]!="timing")throw new Ecp5ManagedException("HostOutput","/out","Exact declared preparation directory required.");
                var input=new Ecp5ManagedPrepareInput(Read("--netlist",Ecp5TimingWire.MaxNativeBytes),Read("--sdf",Ecp5TimingWire.MaxNativeBytes),Read("--database",Ecp5TimingWire.MaxNativeBytes),Read("--source",16384),Read("--requirements",65536),Read("--binding",32768),Read("--context",32768));
                var result=Ecp5ManagedStages.Prepare(input,token);string dir=OwnedDirectory("timing");
                if(Directory.EnumerateFileSystemEntries(dir).Any())throw new Ecp5ManagedException("HostOutputExists","/out","Preparation never overwrites existing artifacts.");
                foreach(var file in result.Files){token.ThrowIfCancellationRequested();WriteNew(Path.Combine(dir,file.Name),file.Content,file.Bytes);}
                Console.WriteLine("PREPARED "+result.Model.Identity);return Task.FromResult(0);
            }
            if(args[0]=="ecp5-routed-verify")
            {
                Keys(values,"--model","--coverage-input","--stdout","--stderr","--requirements","--process-evidence","--out");
                if(values["--out"]!="reports/timing-certificate.json")throw new Ecp5ManagedException("HostOutput","/out","Exact declared verification artifact required.");
                var result=Ecp5ManagedStages.Verify(Read("--model",Ecp5TimingWire.MaxModelBytes),Read("--coverage-input",Ecp5ManagedStages.MaxBundleBytes),Read("--stdout",Ecp5ManagedStages.MaxLogBytes),Read("--stderr",Ecp5ManagedStages.MaxLogBytes),Read("--requirements",65536),Read("--process-evidence",32768),token);
                token.ThrowIfCancellationRequested();string path=Path.Combine(OwnedDirectory("reports"),"timing-certificate.json");string json=result.Report.Data.GetRawText();WriteNew(path,json,Utf8.GetByteCount(json));
                Console.WriteLine("VERIFIED "+result.Report.Data.GetProperty("verification").GetProperty("outcome").GetString()+" "+result.Report.Identity);return Task.FromResult(result.ExitCode);
            }
            return Task.FromResult(2);
        }
        catch(OperationCanceledException){Console.WriteLine("REJECT ManagedCancelled");return Task.FromResult(130);}
        catch(Ecp5ManagedException e){Console.WriteLine("REJECT "+e.Code+" "+e.Location);return Task.FromResult(42);}
        catch(Ecp5TimingException e){Console.WriteLine("REJECT "+e.Code+" "+e.Location);return Task.FromResult(42);}
        catch(Ecp5BoardException e){Console.WriteLine("REJECT "+e.Code+" "+e.Location);return Task.FromResult(42);}
        catch(Ecp5CoverageException e){Console.WriteLine("REJECT "+e.Code+" "+e.Location);return Task.FromResult(42);}
        catch(EdaJobException e){Console.WriteLine("REJECT "+e.Code+" /");return Task.FromResult(42);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or KeyNotFoundException or System.Text.Json.JsonException or CSharpHDL.Protocol.ProtocolContractException)
        {Console.WriteLine("REJECT HostInputOutput /");return Task.FromResult(42);}
    }
    private static void Keys(Dictionary<string,string> values,params string[] expected)
    {if(!values.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expected))throw new Ecp5ManagedException("HostArguments","/","Exact explicit input/output arguments required.");}
    private static string ReadFile(string path,int cap)
    {
        if(string.IsNullOrEmpty(path)||path.StartsWith("resource:",StringComparison.Ordinal))throw new Ecp5ManagedException("HostResource","/","Owning controller must resolve exact registered resources before launch.");
        return Ecp5ManagedStageFiles.ReadUtf8(path,cap);
    }
    private static string OwnedDirectory(string name)
    {
        string root=Directory.GetCurrentDirectory();Ecp5ManagedStageFiles.RejectRedirect(root);if((File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0)throw new Ecp5ManagedException("HostOutputLink","/","Owned root cannot be a link.");
        string path=Path.Combine(root,name);if(File.Exists(path))throw new Ecp5ManagedException("HostOutputExists","/","Output directory is a file.");
        Directory.CreateDirectory(path);if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new Ecp5ManagedException("HostOutputLink","/","Output directory cannot be a link.");return path;
    }
    private static void WriteNew(string path,string text,int expectedBytes)
    {
        byte[] data=Utf8.GetBytes(text);if(data.Length!=expectedBytes||data.Length>Ecp5ManagedStages.MaxBundleBytes)throw new Ecp5ManagedException("HostOutputLimit","/","Bounded exact output payload required.");
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);stream.Write(data);stream.Flush(true);
    }
}
