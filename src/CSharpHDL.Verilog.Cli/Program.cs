using System.Text;
using CSharpHDL.Verilog.Cli;
Console.OutputEncoding=new UTF8Encoding(false,true);
using var stop=new CancellationTokenSource();
Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
using var input=new StreamReader(Console.OpenStandardInput(),new UTF8Encoding(false,true),false,4096,leaveOpen:true);
return VerilogCli.Run(args,input,Console.Out,stop.Token);
