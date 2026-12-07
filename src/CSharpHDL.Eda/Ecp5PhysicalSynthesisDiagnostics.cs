using System.Text.Json;
using System.Text.RegularExpressions;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalUnusedPortWarning(string CellId,int Line,int PortNumber,string Port,string EffectiveMode,string Rationale,string Warning);
public sealed record Ecp5PhysicalDiagnosticResult(bool Success,string Code,string ReportJson,IReadOnlyList<Ecp5PhysicalUnusedPortWarning> ExpectedWarnings,int ActualWarningCount);

/// <summary>Pure exact reconciliation of the pinned compiler's unused-port diagnostics. Never changes RTL, models or compiler flags.</summary>
public static class Ecp5PhysicalSynthesisDiagnostics
{
    public const string Policy="chdl.ecp5-mapped-unused-port-diagnostics.v1";
    private const string Accepted="AcceptedUnusedPrimitivePortDiagnosticsOnly";
    private static readonly Regex Instances=new(@"\bTRELLIS_FF\s*(?:#\s*\((?<parameters>.*?)\)\s*)?(?<name>\\[^\s]+\s|[A-Za-z_][A-Za-z0-9_$]*)\s*\((?<ports>.*?)\)\s*;",RegexOptions.Singleline|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
    private static readonly Regex Parameters=new("\\.\\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\\s*\\(\\s*\"(?<value>[^\"\\r\\n]*)\"\\s*\\)",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
    private static readonly Regex Ports=new(@"\.\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\((?<value>[^()]*)\)",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));

    public static Ecp5PhysicalDiagnosticResult Evaluate(Ecp5PhysicalVerificationInput input,string actualMappedBench,string rawStderr,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();var mapping=Ecp5PhysicalSynthesisVerification.Verify(input,token);
        if(!mapping.Success)return Failure("UnverifiedCompilerDiagnosticContext",input.MappedJson,actualMappedBench,rawStderr);
        var bench=Ecp5PhysicalMappedBench.Generate(input,token);
        if(!bench.Success||bench.Files.Single(f=>f.Name=="scripts/mapped-bench.v").Content!=actualMappedBench)
            return Failure("CompilerDiagnosticBenchChanged",input.MappedJson,actualMappedBench,rawStderr);
        return Inspect(input.MappedJson,input.MappedVerilog,actualMappedBench,rawStderr,mapping.FlipFlops,token);
    }

    // Synthetic unit controls exercise this reconciliation only; they cannot
    // bypass the public entry's full mapping, mode and generated-bench proof.
    internal static Ecp5PhysicalDiagnosticResult Inspect(string mappedJson,string mappedVerilog,string bench,string stderr,
        IReadOnlyList<Ecp5PhysicalFlipFlop> verifiedFlipFlops,CancellationToken token=default)
    {
        try
        {
            token.ThrowIfCancellationRequested();PhysicalWire.Limit(mappedJson,16777216);PhysicalWire.Limit(mappedVerilog,8388608);PhysicalWire.Limit(bench,8388608);PhysicalWire.Limit(stderr,1048576);
            int offset=bench.IndexOf(mappedVerilog,StringComparison.Ordinal);
            PhysicalWire.Require(mappedVerilog.Length>0&&offset>=0&&bench.IndexOf(mappedVerilog,offset+mappedVerilog.Length,StringComparison.Ordinal)<0,"CompilerDiagnosticProducerBinding");
            var cells=PhysicalWire.Parse(mappedJson,16777216).GetProperty("modules").GetProperty("chdl_reference").GetProperty("cells");
            var ffCells=cells.EnumerateObject().Where(c=>PhysicalWire.Text(c.Value,"type")=="TRELLIS_FF").ToDictionary(c=>c.Name,c=>c.Value,StringComparer.Ordinal);
            PhysicalWire.Require(ffCells.Count is >0 and <=128&&verifiedFlipFlops.Select(f=>f.CellId).Distinct(StringComparer.Ordinal).Count()==verifiedFlipFlops.Count&&ffCells.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(verifiedFlipFlops.Select(f=>f.CellId)),"CompilerDiagnosticFlipFlopInventory");
            var bindings=new Dictionary<string,Match>(StringComparer.Ordinal);
            foreach(Match match in Instances.Matches(mappedVerilog))
            {
                string name=match.Groups["name"].Value.TrimEnd();if(name.StartsWith('\\'))name=name[1..];
                PhysicalWire.Require(bindings.TryAdd(name,match),"CompilerDiagnosticDuplicateInstance");
            }
            PhysicalWire.Require(bindings.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(ffCells.Keys),"CompilerDiagnosticInstanceInventory");
            var expected=new List<Ecp5PhysicalUnusedPortWarning>();
            foreach(var ff in verifiedFlipFlops.OrderBy(f=>f.CellId,StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();var cell=ffCells[ff.CellId];var match=bindings[ff.CellId];
                var parameters=NamedValues(match.Groups["parameters"].Value,Parameters,"CompilerDiagnosticRtlParameters",false);
                var jsonParameters=cell.GetProperty("parameters").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetString()!.TrimEnd(' '),StringComparer.Ordinal);
                PhysicalWire.Require(parameters.Count==jsonParameters.Count&&parameters.All(p=>jsonParameters.TryGetValue(p.Key,out var v)&&v==p.Value),"CompilerDiagnosticParameterMismatch");
                var ports=NamedValues(match.Groups["ports"].Value,Ports,"CompilerDiagnosticRtlPorts",true);
                var connections=cell.GetProperty("connections");
                PhysicalWire.Require(ports.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(connections.EnumerateObject().Select(p=>p.Name))&&ports.Values.All(v=>v.Length>0),"CompilerDiagnosticPortMismatch");
                int line=1;for(int n=0;n<offset+match.Groups["name"].Index;n++)if(bench[n]=='\n')line++;
                Check("CE",3,"CEMUX","1",["1","0"],"Pinned CEMUX constant selects muxce without reading CE");
                Check("M",5,"LSRMODE","LSR",["LSR"],"Pinned LSRMODE=LSR uses REGSET and does not read M");
                void Check(string pin,int number,string parameter,string fallback,string[] unusedModes,string rationale)
                {
                    string mode=PhysicalWire.Parameter(cell,parameter,fallback);string rtlMode=parameters.GetValueOrDefault(parameter,fallback);
                    PhysicalWire.Require(mode==rtlMode,"CompilerDiagnosticParameterMismatch");
                    if(connections.TryGetProperty(pin,out _))return;
                    var endpoint=ff.ControlEndpoints.SingleOrDefault(e=>e.Pin==pin);
                    PhysicalWire.Require(unusedModes.Contains(mode,StringComparer.Ordinal)&&endpoint is{Bit:null,Applicability:"DeclaredNotApplicable"},"CompilerDiagnosticActiveOrUnprovedPort");
                    string warning="scripts/mapped-bench.v:"+line.ToString(System.Globalization.CultureInfo.InvariantCulture)+": warning: Instantiating module TRELLIS_FF with dangling input port "+number.ToString(System.Globalization.CultureInfo.InvariantCulture)+" ("+pin+") floating.";
                    expected.Add(new(ff.CellId,line,number,pin,mode,rationale,warning));
                }
            }
            string[] actual=Lines(stderr);var wanted=Multiset(expected.Select(e=>e.Warning));var seen=Multiset(actual);
            string code=expected.Count==0&&actual.Length==0?"NoCompilerDiagnostics":Accepted;
            bool success=wanted.Count==seen.Count&&wanted.All(p=>seen.TryGetValue(p.Key,out int count)&&count==p.Value);
            if(!success)code=actual.Any(line=>!wanted.ContainsKey(line))?"UnexpectedCompilerDiagnostic":actual.Length<expected.Count?"MissingCompilerDiagnostic":"CompilerDiagnosticMultiplicity";
            return Result(success,code,mappedJson,bench,stderr,expected,actual.Length);
        }
        catch(Ecp5PhysicalVerificationException e){return Failure(e.Code,mappedJson,bench,stderr);}
        catch(Exception e)when(e is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException or OverflowException or NullReferenceException or RegexMatchTimeoutException)
        {return Failure("MalformedCompilerDiagnosticContext",mappedJson,bench,stderr);}
    }
    private static Dictionary<string,string> NamedValues(string text,Regex syntax,string code,bool trimUnquotedExpression)
    {
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(Match m in syntax.Matches(text))
        {
            string value=m.Groups["value"].Value;
            // Yosys JSON's trailing-space string sentinel is normalized only on
            // the JSON side. Spaces inside a quoted Verilog parameter are real
            // bytes and can select a different primitive-model case branch.
            PhysicalWire.Require(result.TryAdd(m.Groups["name"].Value,trimUnquotedExpression?value.Trim():value),code);
        }
        string rest=syntax.Replace(text,"");PhysicalWire.Require(rest.All(c=>char.IsWhiteSpace(c)||c==','),code);return result;
    }
    private static Dictionary<string,int> Multiset(IEnumerable<string> lines)
    {var counts=new Dictionary<string,int>(StringComparer.Ordinal);foreach(string line in lines)counts[line]=counts.GetValueOrDefault(line)+1;return counts;}
    private static string[] Lines(string value)
    {if(value.Length==0)return [];var lines=value.Split('\n');return value.EndsWith('\n')?lines[..^1]:lines;}
    private static Ecp5PhysicalDiagnosticResult Failure(string code,string mapped,string bench,string stderr)=>Result(false,code,mapped,bench,stderr,[],Lines(stderr).Length);
    private static Ecp5PhysicalDiagnosticResult Result(bool success,string code,string mapped,string bench,string stderr,IReadOnlyList<Ecp5PhysicalUnusedPortWarning> expected,int actual)
    {
        string report=PhysicalWire.Json(new{schema=Policy,success,outcome=code,mappedJsonHash=PhysicalWire.Hash(mapped),mappedBenchHash=PhysicalWire.Hash(bench),rawStderrHash=PhysicalWire.Hash(stderr),
            expectedWarningCount=expected.Count,actualWarningCount=actual,expectedWarnings=expected,expectedWarningMultisetHash=PhysicalWire.Hash(PhysicalWire.Json(expected.Select(e=>e.Warning).Order(StringComparer.Ordinal).ToArray())),
            flagsChanged=false,rtlChanged=false,primitiveModelsChanged=false,finalMappedFunctionalStillRequired=true,timingEvaluated=false,programmingAuthority=false});
        return new(success,code,report,Array.AsReadOnly(expected.ToArray()),actual);
    }
}
