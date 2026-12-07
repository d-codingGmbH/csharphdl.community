using System.Text.Json;
using CSharpHDL.ReferenceWorkflows;
using CSharpHDL.Runner.Native;
using HardwareDemo;

try
{
    var words=args.ToList();string sourceRoot;
    if(words.Count>=2&&words[0]=="--source-root"){sourceRoot=words[1];words.RemoveRange(0,2);}
    else sourceRoot=HardwareApplication.FindSourceRoot();
    using var cancellation=new CancellationTokenSource();
    Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;cancellation.Cancel();};var token=cancellation.Token;
    if(words.Count==12&&words[0]=="board"&&words[1]=="register"&&words[2]=="--hdl-root"&&words[4]=="--oss-root"&&
        words[6]=="--oss-archive"&&words[8]=="--opensta-root"&&words[10]=="--output")
    {
        string text=BoardWorkflow.RegisterTools(words[3],words[5],words[7],words[9],token);
        using var output=new FileStream(words[11],FileMode.CreateNew,FileAccess.Write);output.Write(System.Text.Encoding.UTF8.GetBytes(text));
        Console.WriteLine(JsonSerializer.Serialize(new{status="ToolsVerified",executionAuthority="NotSerialized",deviceActions=0}));return 0;
    }
    if(words.Count==6&&words[0]=="board"&&words[1]=="qualify"&&words[2]=="--tool-registration"&&words[4]=="--output")
    {
        var inputs=HardwareApplication.BoardInputs(sourceRoot,token);
        var result=await BoardWorkflow.QualifyAsync(inputs.Goals,inputs.Board4,inputs.Board217,HardwareApplication.ReadText(words[3],65536),Path.GetFullPath(words[5]),token);
        Console.WriteLine(result.ReportJson);return 0;
    }
    if(words.Count==10&&words[0]=="board"&&words[1]=="build"&&words[2]=="--plan"&&words[4]=="--expected-plan-sha256"&&words[6]=="--tool-registration"&&words[8]=="--output")
    {
        var inputs=HardwareApplication.BoardInputs(sourceRoot,token);
        var result=await BoardWorkflow.BuildAsync(inputs.Goals,inputs.Board4,inputs.Board217,HardwareApplication.ReadText(words[3],65536),words[5],HardwareApplication.ReadText(words[7],65536),Path.GetFullPath(words[9]),token);
        bool current=CSharpHDL.Eda.BoardEdaJobs.ValidateOwnedResult(result.Eda,token);
        Console.WriteLine(current?result.ReportJson:JsonSerializer.Serialize(new{status="Rejected",code="R1OwnedResultNotCurrent",deviceActions=0}));return current?0:1;
    }
    var app=HardwareApplication.Open(sourceRoot);
    if(words.Count==0||words[0]=="run")
    {
        int edges=words.Count<=1?8192:words.Count==3&&words[1]=="--edges"?int.Parse(words[2],System.Globalization.CultureInfo.InvariantCulture):throw new ArgumentException("Use run [--edges1..8192].");
        var reply=app.Run(edges,token:token);Console.WriteLine(reply.Primary.Json);
        return reply.Primary.Data.GetProperty("nativeCompletion").GetString()=="Completed"?0:1;
    }
    if(words.SequenceEqual(new[]{"registers"})){Console.Write(app.RegisterDocumentation(token));return 0;}
    if(words.Count==5&&words[0]=="export"&&words[1]=="--backend"&&words[3]=="--output")
    {
        var output=HardwareApplication.WriteNewDirectory(words[4],app.Export(words[2],token));
        Console.WriteLine(JsonSerializer.Serialize(new{status="Exported",output,tool="NotEvaluated",comparison="NotEvaluated"}));return 0;
    }
    if(words.Count==6&&words[0]=="board"&&words[1]=="plan"&&words[2]=="--profile"&&words[4]=="--output")
    {
        var snapshot=app.Workspace.Read(token);var bundle=BoardWorkflow.CreatePlan(snapshot,HardwareApplication.ReadText(words[3],65536),token);
        var files=bundle.Files.ToDictionary(p=>p.Key,p=>p.Value,StringComparer.Ordinal);
        files.Add("plan.json",System.Text.Encoding.UTF8.GetBytes(bundle.PlanJson));
        HardwareApplication.EnsureCurrent(snapshot,app.Workspace.Read());
        var output=HardwareApplication.WriteNewDirectory(words[5],files);
        HardwareApplication.EnsureCurrent(snapshot,app.Workspace.Read());
        Console.WriteLine(JsonSerializer.Serialize(new{status="Planned",bundle.PlanSha256,output,edaInvocations=0,deviceActions=0}));return 0;
    }
    throw new ArgumentException("Commands: run [--edges N], registers, export --backend both --output NEWDIR, board plan --profile FILE --output NEWDIR, board register --hdl-root DIR --oss-root DIR --oss-archive FILE --opensta-root DIR --output NEWFILE, board qualify --tool-registration FILE --output NEWDIR, board build --plan FILE --expected-plan-sha256 HASH --tool-registration FILE --output NEWDIR.");
}
catch(BoardException error){Console.Error.WriteLine(JsonSerializer.Serialize(new{status="Rejected",code=error.Code,message=error.Message}));return 1;}
catch(FunctionalException error){Console.Error.WriteLine(JsonSerializer.Serialize(new{status="Rejected",code=error.Code,message=error.Message}));return 1;}
catch(CSharpHDL.Eda.BoardEdaException error){Console.Error.WriteLine(JsonSerializer.Serialize(new{status="Rejected",code=error.Code,message=error.Message}));return 1;}
catch(NativeContractException error){Console.Error.WriteLine(JsonSerializer.Serialize(new{status="Rejected",code=error.Code,outcome=error.Outcome.ToString(),message=error.Message}));return 1;}
catch(Exception error){Console.Error.WriteLine(JsonSerializer.Serialize(new{status="Rejected",code=error.GetType().Name,message=error.Message}));return 1;}
