using System.Text;
using CSharpHDL.Vhdl.Cli;
Console.OutputEncoding=new UTF8Encoding(false,true);
using var stop=new CancellationTokenSource();
Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
using var input=new StreamReader(Console.OpenStandardInput(),new UTF8Encoding(false,true),false,4096,leaveOpen:true);
return VhdlCli.Run(args,input,Console.Out,stop.Token);
