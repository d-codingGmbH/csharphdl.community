using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpHDL.Model;
using CSharpHDL.Protocol;
using static CSharpHDL.Eda.BoardEdaData;

namespace CSharpHDL.Eda;

public sealed record BoardEdaMappingResult(string ReportJson,IReadOnlyDictionary<string,int> CellCounts,
    IReadOnlyList<string> Registers,string Identity);
public sealed record BoardEdaPaddingResult(string MappedJson,string ProofJson,string Identity);

/// <summary>Pure complete raw graph/statistics and source-role reconciliation.
/// No parse operation grants process, functionality or physical authority.</summary>
public static class BoardEdaMapping
{
    private static readonly IReadOnlyDictionary<string,int> Caps=new ReadOnlyDictionary<string,int>(new Dictionary<string,int>(StringComparer.Ordinal)
        {{"LUT4",2048},{"TRELLIS_FF",1024},{"CCU2C",256},{"PFUMX",512},{"L6MUX21",256},{"VLO",1},{"VHI",1}});
    internal sealed record Cell(string Name,string Type,JsonElement Data);
    internal static string Text(JsonElement e,string n)=>e.GetProperty(n).GetString()??throw Error("R1MappedText");
    internal static string Bit(JsonElement e)=>e.ValueKind==JsonValueKind.Number&&e.TryGetInt32(out int n)&&n>=2?"n"+n.ToString(CultureInfo.InvariantCulture):
        e.ValueKind==JsonValueKind.String&&e.GetString() is "0" or "1"?e.GetString()!:throw Error("R1MappedBit");
    internal static string Pin(Cell c,string pin)
    {var value=c.Data.GetProperty("connections").GetProperty(pin);Require(value.ValueKind==JsonValueKind.Array&&value.GetArrayLength()==1,"R1MappedPin");return Bit(value[0]);}
    internal static string Parameter(Cell c,string key,string fallback="")=>c.Data.GetProperty("parameters").TryGetProperty(key,out var v)?v.GetString()!.TrimEnd(' '):fallback;
    internal static string[] Inputs(string kind)=>kind switch{
        "LUT4"=>["A","B","C","D"],"PFUMX"=>["ALUT","BLUT","C0"],"L6MUX21"=>["D0","D1","SD"],
        "CCU2C"=>["CIN","A0","B0","C0","D0","A1","B1","C1","D1"],"TRELLIS_FF"=>["CLK","DI","M","CE","LSR"],_=>[]};
    internal static string[] Outputs(string kind)=>kind switch{"CCU2C"=>["S0","S1","COUT"],"TRELLIS_FF"=>["Q"],_=>["Z"]};
    private static int Init(Cell c,string key)
    {string value=Parameter(c,key);Require(value.Length==16&&value.All(x=>x is '0' or '1'),"R1LutInit");return Convert.ToInt32(value,2);}
    private static bool Flag(JsonElement m,string name)=>m.TryGetProperty("attributes",out var a)&&a.TryGetProperty(name,out var f)&&
        (f.ValueKind==JsonValueKind.Number?f.GetInt32()!=0:f.ValueKind==JsonValueKind.String&&f.GetString()!.Contains('1'));
    internal static JsonElement Read(string json,long available)
    {
        Limit(json,134_217_728);long bytes=Utf8.GetByteCount(json);
        Require(available>0&&available<=OwnedBytes&&checked(bytes*6+6_291_456)<=available,"R1MappingWorkLimit");
        return Parse(json,134_217_728);
    }
    public static BoardEdaMappingResult Verify(BoardEdaPlan plan,string mappedJson,string statisticsJson,
        CancellationToken cancellationToken=default,long availableOwnedWorkBytes=536_870_912)
    {
        ArgumentNullException.ThrowIfNull(plan);cancellationToken.ThrowIfCancellationRequested();
        var root=Read(mappedJson,availableOwnedWorkBytes);Limit(statisticsJson,16_777_216);
        var top=root.GetProperty("modules").GetProperty(BoardEdaPlan.Top);Require(!Flag(top,"blackbox")&&!Flag(top,"whitebox"),"R1BlackboxTop");
        foreach(string group in new[]{"memories","processes"})Require(!top.TryGetProperty(group,out var v)||!v.EnumerateObject().Any(),"R1ResidualMemory");
        var ports=top.GetProperty("ports");Require(ports.EnumerateObject().Count()==3,"R1MappedPorts");
        string Root(string name,string direction)
        {var p=ports.GetProperty(name);Require(Text(p,"direction")==direction&&p.GetProperty("bits").GetArrayLength()==1,"R1MappedPorts");return Bit(p.GetProperty("bits")[0]);}
        string clock=Root("clk","input"),uart=Root("uart_tx","output"),pwm=Root("pwm","output");Require(new[]{clock,uart,pwm}.Distinct().Count()==3&&uart.StartsWith('n')&&pwm.StartsWith('n'),"R1ConstantOrAliasedOutputs");
        var cells=new Dictionary<string,Cell>(StringComparer.Ordinal);var drivers=new Dictionary<string,(Cell Cell,string Pin)>(StringComparer.Ordinal);var counts=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach(var row in top.GetProperty("cells").EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();Require(cells.Count<4096&&row.Name.Length is >0 and <=1024,"R1MappedCellLimit");
            string kind=Text(row.Value,"type");Require(Caps.ContainsKey(kind),"R1UnsupportedPrimitive");var c=new Cell(row.Name,kind,row.Value);cells.Add(row.Name,c);
            counts[kind]=counts.GetValueOrDefault(kind)+1;Require(counts[kind]<=Caps[kind],"R1ResourceBudget");ValidateCell(c,clock);
            var library=root.GetProperty("modules").GetProperty(kind);ValidateLibrary(library,kind);
            foreach(string pin in Outputs(kind)){string bit=Pin(c,pin);Require(bit.StartsWith('n')&&bit!=clock&&drivers.TryAdd(bit,(c,pin)),"R1MappedDriver");}
        }
        Require(cells.Count>0&&counts.GetValueOrDefault("TRELLIS_FF")>0,"R1EmptyMapping");
        foreach(var cell in cells.Values)foreach(var pin in cell.Data.GetProperty("connections").EnumerateObject())
        {string b=Bit(pin.Value[0]);Require(!b.StartsWith('n')||b==clock||drivers.ContainsKey(b),"R1UndrivenMappedNet");}
        VerifyStatistics(statisticsJson,counts,cells.Count);
        var dependency=new Dictionary<string,string[]>(StringComparer.Ordinal);
        foreach(var pair in drivers)
            dependency.Add(pair.Key,Support(pair.Value.Cell,pair.Value.Pin));
        // Sequential feedback is permitted; an all-combinational back-edge is not.
        var colors=new Dictionary<string,int>(StringComparer.Ordinal);
        void Acyclic(string bit,int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();Require(depth<=256,"R1CombinationalDepth");
            if(!drivers.TryGetValue(bit,out var driver)||driver.Cell.Type=="TRELLIS_FF")return;
            if(colors.TryGetValue(bit,out int color)){Require(color!=1,"R1CombinationalCycle");return;}
            colors.Add(bit,1);foreach(string previous in dependency[bit])if(previous.StartsWith('n'))Acyclic(previous,depth+1);colors[bit]=2;
        }
        foreach(string bit in dependency.Keys)Acyclic(bit,0);
        HashSet<string> Cone(string output)
        {
            var seen=new HashSet<string>(StringComparer.Ordinal);var todo=new Stack<string>();todo.Push(output);
            while(todo.Count>0){cancellationToken.ThrowIfCancellationRequested();string bit=todo.Pop();if(!seen.Add(bit))continue;Require(seen.Count<=65_536,"R1CausalGraphLimit");
                if(dependency.TryGetValue(bit,out var previous))foreach(string p in previous)if(p.StartsWith('n'))todo.Push(p);}
            return seen;
        }
        var uc=Cone(uart);var pc=Cone(pwm);var netnames=top.GetProperty("netnames");
        string[] NativeBits(string id)
        {
            string name=plan.Verified.Plan.Storage[id].CanonicalName;
            var matches=netnames.EnumerateObject().Where(p=>p.Name=="dut."+name||p.Name==name).ToArray();
            Require(matches.Length==1,"R1NativeNetAssociation");return matches[0].Value.GetProperty("bits").EnumerateArray().Select(Bit).ToArray();
        }
        object Role(string role,IEnumerable<string> ids,HashSet<string> target)
        {
            var rows=ids.Distinct(StringComparer.Ordinal).Select(id=>new{id,bits=NativeBits(id)}).ToArray();
            var live=rows.SelectMany(r=>r.bits).Where(b=>b.StartsWith('n')&&target.Contains(b)).Distinct(StringComparer.Ordinal).ToArray();
            Require(rows.Length>0&&live.Length>0,"R1CausalComponentMissing:"+role);return new{role,native=rows,actualLiveBits=live};
        }
        var model=plan.Input.CurrentModel;var bank=model.RegisterMetadata.Banks.Single();
        var control=model.RegisterMetadata.Words.Single(w=>w.ByteOffset==0x20);var shadow=model.RegisterMetadata.Words.Single(w=>w.ByteOffset==0x30);
        var roles=new List<object>{Role("CONTROL-to-UART",new[]{control.BackingStorageId},uc),Role("PWM-shadow-to-PWM",new[]{shadow.BackingStorageId},pc),
            Role("bus-handshake-to-output",new[]{bank.RequestValidId,bank.RequestReadyId,bank.ResponseValidId},uc.Union(pc).ToHashSet(StringComparer.Ordinal)),
            Role("UART-state",model.Storage.Where(s=>s.Kind==IrStorageKind.Register&&s.Source.Path.EndsWith("h/u.cs",StringComparison.Ordinal)).Select(s=>s.Id),uc),
            Role("PWM-state",model.Storage.Where(s=>s.Kind==IrStorageKind.Register&&s.Source.Path.EndsWith("h/p.cs",StringComparison.Ordinal)).Select(s=>s.Id),pc)};
        string memory=plan.Verified.Plan.Memories.Values.Single().Name;
        string WordName(int index)=>memory+"["+index.ToString(CultureInfo.InvariantCulture)+"]";
        var memoryNames=Enumerable.Range(0,4).SelectMany(i=>new[]{WordName(i),"dut."+WordName(i)}).ToHashSet(StringComparer.Ordinal);
        var memoryNets=netnames.EnumerateObject().Where(n=>memoryNames.Contains(n.Name)).ToArray();
        Require(memoryNets.Length==4&&memoryNets.All(n=>n.Value.GetProperty("bits").GetArrayLength()==8)&&
            Enumerable.Range(0,4).All(i=>memoryNets.Count(n=>n.Name==WordName(i)||n.Name=="dut."+WordName(i))==1),"R1FifoMemoryAssociation");
        var memoryBits=memoryNets.SelectMany(n=>n.Value.GetProperty("bits").EnumerateArray().Select(Bit)).ToArray();
        Require(memoryBits.Length==32&&memoryBits.All(b=>b.StartsWith('n')&&uc.Contains(b))&&memoryBits.Distinct().Count()==32,"R1FifoCausality");
        string report=Json(new{schema="chdl.r1.mapped-verification.v1",status="MappingVerified",planHash=plan.Identity,parentJsonHash=Hash(mappedJson),statisticsHash=Hash(statisticsJson),
            counts,totalCells=cells.Count,registers=cells.Values.Where(c=>c.Type=="TRELLIS_FF").Select(c=>c.Name).Order(StringComparer.Ordinal),
            causalRoles=roles,memory=new{memoryId=model.MemoryMetadata.Memories.Single().Id,wordNetnames=memoryNets.Select(n=>n.Name),bits=memoryBits},
            outputCones=new{uart=uc.Count,pwm=pc.Count},mappedBehavior="NotEvaluated",deviceActions=0});
        return new(report,new ReadOnlyDictionary<string,int>(counts),cells.Values.Where(c=>c.Type=="TRELLIS_FF").Select(c=>c.Name).Order(StringComparer.Ordinal).ToArray(),Hash(report));
    }
    private static void ValidateCell(Cell c,string clock)
    {
        var connections=c.Data.GetProperty("connections");var directions=c.Data.GetProperty("port_directions");var admitted=Inputs(c.Type).Concat(Outputs(c.Type)).ToHashSet(StringComparer.Ordinal);
        foreach(var p in connections.EnumerateObject())
        {Require(admitted.Contains(p.Name)&&p.Value.GetArrayLength()==1&&Text(directions,p.Name)==(Outputs(c.Type).Contains(p.Name)?"output":"input"),"R1PrimitivePorts");_=Bit(p.Value[0]);}
        foreach(string pin in Outputs(c.Type))_=Pin(c,pin);
        if(c.Type=="TRELLIS_FF")
        {
            Require(Pin(c,"CLK")==clock&&Parameter(c,"CLKMUX","CLK")=="CLK"&&Parameter(c,"LSRMODE","LSR")=="LSR"&&Parameter(c,"GSR","DISABLED")=="DISABLED"&&Parameter(c,"REGSET","RESET") is "RESET" or "SET"&&Parameter(c,"CEMUX","CE") is "CE" or "1" or "0" or "INV"&&Parameter(c,"LSRMUX","LSR") is "LSR" or "INV"&&Parameter(c,"SRMODE","LSR_OVER_CE")=="LSR_OVER_CE","R1RegisterMode");
            string enable=Parameter(c,"CEMUX","CE");
            if(enable is "CE" or "INV")
            {string controlCe=Pin(c,"CE");Require(!(enable=="CE"&&controlCe=="0"||enable=="INV"&&controlCe=="1"),"R1PermanentlyDisabledRegister");}
            else Require(enable!="0"&&(!connections.TryGetProperty("CE",out var ignoredCe)||Bit(ignoredCe[0]) is "0" or "1"),"R1PermanentlyDisabledRegister");
            string reset=Pin(c,"LSR"),resetMode=Parameter(c,"LSRMUX","LSR");
            Require(!(resetMode=="LSR"&&reset=="1"||resetMode=="INV"&&reset=="0"),"R1PermanentlyResetRegister");
            Require(!connections.TryGetProperty("M",out var m)||m.GetArrayLength()==0||Bit(m[0]) is "0" or "1","R1AlternateRegisterInput");_=Pin(c,"DI");
        }
        else foreach(string pin in Inputs(c.Type))_=Pin(c,pin);
        foreach(var p in c.Data.GetProperty("parameters").EnumerateObject())Require(p.Value.ValueKind==JsonValueKind.String&&(c.Type switch{
            "LUT4"=>p.Name=="INIT","CCU2C"=>p.Name is "INIT0" or "INIT1" or "INJECT1_0" or "INJECT1_1",
            "TRELLIS_FF"=>p.Name is "GSR" or "CEMUX" or "CLKMUX" or "LSRMUX" or "LSRMODE" or "REGSET" or "SRMODE",_=>false}),"R1PrimitiveParameter");
        if(c.Type=="LUT4")_=Init(c,"INIT");if(c.Type=="CCU2C"){_=Init(c,"INIT0");_=Init(c,"INIT1");Require(Parameter(c,"INJECT1_0","YES") is "YES" or "NO"&&Parameter(c,"INJECT1_1","YES") is "YES" or "NO","R1CarryMode");}
    }
    private static void ValidateLibrary(JsonElement library,string kind)
    {
        Require(Flag(library,"blackbox")&&!Flag(library,"whitebox"),"R1PrimitiveShadow");
        foreach(string group in new[]{"processes","memories"})Require(!library.TryGetProperty(group,out var r)||!r.EnumerateObject().Any(),"R1PrimitiveShadow");
        var outputs=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in library.GetProperty("ports").EnumerateObject())
            if(Text(p.Value,"direction")=="output")foreach(var bit in p.Value.GetProperty("bits").EnumerateArray())outputs.Add(Bit(bit));
        if(!library.TryGetProperty("cells",out var cells))return;var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var row in cells.EnumerateObject())
        {
            Require(Text(row.Value,"type")=="$buf","R1PrimitiveShadow");var con=row.Value.GetProperty("connections");
            Require(con.EnumerateObject().Count()==2&&con.GetProperty("A").GetArrayLength()==1&&con.GetProperty("A")[0].GetString()=="z"&&con.GetProperty("Y").GetArrayLength()==1,"R1PrimitiveShadow");
            string bit=Bit(con.GetProperty("Y")[0]);Require(outputs.Contains(bit)&&seen.Add(bit),"R1PrimitiveShadow");
            var p=row.Value.GetProperty("parameters");Require(p.EnumerateObject().Count()==1&&Convert.ToInt32(Text(p,"WIDTH"),2)==1,"R1PrimitiveShadow");
            var d=row.Value.GetProperty("port_directions");Require(d.EnumerateObject().Count()==2&&Text(d,"A")=="input"&&Text(d,"Y")=="output","R1PrimitiveShadow");
        }
        Require(seen.Count==0||seen.SetEquals(outputs),"R1PrimitiveShadow");
    }
    internal static void VerifyStatistics(string json,IReadOnlyDictionary<string,int> counts,int total)
    {
        var stats=Parse(json,16_777_216);var modules=stats.GetProperty("modules");var tops=modules.EnumerateObject().Where(p=>p.Name is BoardEdaPlan.Top or "\\chdl_r1_board").ToArray();Require(tops.Length==1,"R1StatisticsTop");
        foreach(var row in stats.TryGetProperty("design",out var design)?new[]{tops[0].Value,design}:new[]{tops[0].Value})
        {Require(row.GetProperty("num_cells").GetInt32()==total,"R1StatisticsMismatch");var kinds=row.GetProperty("num_cells_by_type");Require(kinds.EnumerateObject().Count()==counts.Count,"R1StatisticsMismatch");foreach(var p in counts)Require(kinds.GetProperty(p.Key).GetInt32()==p.Value,"R1StatisticsMismatch");}
    }
    private static string[] Support(Cell c,string output)
    {
        if(c.Type=="TRELLIS_FF")
        {var result=new List<string>();string ce=Parameter(c,"CEMUX","CE");if(ce!="0")result.Add(Pin(c,"DI"));foreach(string pin in new[]{"CE","LSR"})if(c.Data.GetProperty("connections").TryGetProperty(pin,out var r)&&r.GetArrayLength()==1&&(pin!="CE"||ce is "CE" or "INV"))result.Add(Bit(r[0]));return result.Distinct().ToArray();}
        if(c.Type is "VLO" or "VHI")return [];
        string[] pins=Inputs(c.Type),bits=pins.Select(p=>Pin(c,p)).ToArray(),variables=bits.Where(b=>b.StartsWith('n')).Distinct().ToArray();var support=new List<string>();
        int Value(int assignment,string pin){string bit=bits[Array.IndexOf(pins,pin)];return bit=="1"?1:bit=="0"?0:(assignment>>Array.IndexOf(variables,bit))&1;}
        int Function(int assignment)
        {
            int V(string pin)=>Value(assignment,pin);int Lut(string key,string suffix){int a=V("A"+suffix)|(V("B"+suffix)<<1)|(V("C"+suffix)<<2)|(V("D"+suffix)<<3);return (Init(c,key)>>a)&1;}
            if(c.Type=="LUT4"){int a=V("A")|(V("B")<<1)|(V("C")<<2)|(V("D")<<3);return(Init(c,"INIT")>>a)&1;}
            if(c.Type=="PFUMX")return V("C0")!=0?V("ALUT"):V("BLUT");if(c.Type=="L6MUX21")return V("SD")!=0?V("D1"):V("D0");
            int l0=Lut("INIT0","0"),l1=Lut("INIT1","1"),i0=Parameter(c,"INJECT1_0","YES")=="YES"?1:0,i1=Parameter(c,"INJECT1_1","YES")=="YES"?1:0;
            int low0=(Init(c,"INIT0")>>(V("A0")|(V("B0")<<1)))&1,low1=(Init(c,"INIT1")>>(V("A1")|(V("B1")<<1)))&1;
            int carry=((1-l0)&(i0!=0?0:low0))|(l0&V("CIN"));return output=="S0"?l0^(i0!=0?0:V("CIN")):output=="S1"?l1^(i1!=0?0:carry):((1-l1)&(i1!=0?0:low1))|(l1&carry);
        }
        for(int v=0;v<variables.Length;v++)for(int a=0;a<(1<<variables.Length);a++)if(Function(a)!=Function(a^(1<<v))){support.Add(variables[v]);break;}
        return support.ToArray();
    }
    public static BoardEdaPaddingResult Pad(BoardEdaPlan plan,string parentJson,BoardEdaMappingResult parent,
        CancellationToken cancellationToken=default,long availableOwnedWorkBytes=536_870_912)
    {
        cancellationToken.ThrowIfCancellationRequested();Require(parent.ReportJson is not null&&Parse(parent.ReportJson).GetProperty("parentJsonHash").GetString()==Hash(parentJson),"R1PaddingParent");
        string policy=BoardEdaPlan.Resource("Board.IdentityPadding.v1.json",65_536);Require(Hash(policy)==BoardEdaPlan.PaddingProfileHash,"R1PaddingPolicy");
        const string init="1010101010101010";for(int a=0;a<16;a++)Require((Convert.ToInt32(init,2)>>a&1)==(a&1),"R1PaddingIdentity");
        var original=Read(parentJson,availableOwnedWorkBytes);Require(checked(Utf8.GetByteCount(parentJson)*10L+8_388_608)<=availableOwnedWorkBytes,"R1PaddingWorkLimit");
        var root=JsonNode.Parse(original.GetRawText())!.AsObject();var top=root["modules"]![BoardEdaPlan.Top]!.AsObject();var cells=top["cells"]!.AsObject();var nets=top["netnames"]!.AsObject();
        var sinks=new List<(string Cell,string Pin,int Bit)>();int max=1;
        void Scan(JsonArray bits){foreach(var b in bits)if(b is not null&&b.AsValue().TryGetValue<int>(out int n)){Require(n>=2,"R1MappedBit");max=Math.Max(max,n);}}
        foreach(var p in top["ports"]!.AsObject())Scan(p.Value!["bits"]!.AsArray());foreach(var n in nets)Scan(n.Value!["bits"]!.AsArray());
        foreach(var row in cells.OrderBy(p=>p.Key,StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();foreach(var pin in row.Value!["connections"]!.AsObject())Scan(pin.Value!.AsArray());
            if(row.Value!["type"]!.GetValue<string>()!="TRELLIS_FF")continue;
            foreach(string pin in new[]{"CE","DI","LSR"})if(row.Value["connections"]![pin] is JsonArray con&&con.Count==1&&con[0]!.AsValue().TryGetValue<int>(out int bit))sinks.Add((row.Key,pin,bit));
        }
        Require(sinks.Count>0&&checked(cells.Count+sinks.Count*4)<=4096&&parent.CellCounts.GetValueOrDefault("LUT4")+checked(sinks.Count*4)<=2048,"R1PaddingResourceBudget");
        Require(max<=int.MaxValue-sinks.Count*4,"R1PaddingNetRange");int next=max+1;var proof=new List<object>();var added=new List<(string Cell,string Net)>();
        foreach(var sink in sinks)
        {
            int input=sink.Bit;var chain=new List<object>();
            for(int stage=0;stage<4;stage++)
            {
                string name="$chdl_r1_identity$"+proof.Count+"$"+stage,net=name+"$net";Require(!cells.ContainsKey(name)&&!cells.ContainsKey(net)&&!nets.ContainsKey(name)&&!nets.ContainsKey(net),"R1PaddingNameCollision");int output=next++;
                var attributes=new JsonObject{["keep"]="1",["chdl_r1_policy"]=BoardEdaPlan.PaddingProfileHash,["chdl_r1_sink"]=sink.Cell+"/"+sink.Pin};
                cells.Add(name,new JsonObject{["hide_name"]=1,["type"]="LUT4",["parameters"]=new JsonObject{["INIT"]=init},["attributes"]=attributes,
                    ["port_directions"]=new JsonObject{["A"]="input",["B"]="input",["C"]="input",["D"]="input",["Z"]="output"},
                    ["connections"]=new JsonObject{["A"]=new JsonArray(input),["B"]=new JsonArray("0"),["C"]=new JsonArray("0"),["D"]=new JsonArray("0"),["Z"]=new JsonArray(output)}});
                nets.Add(net,new JsonObject{["hide_name"]=1,["bits"]=new JsonArray(output),["attributes"]=new JsonObject{["keep"]="1"}});added.Add((name,net));chain.Add(new{cell=name,input,output,init});input=output;
            }
            cells[sink.Cell]!["connections"]![sink.Pin]![0]=JsonValue.Create(input);proof.Add(new{cell=sink.Cell,pin=sink.Pin,originalBit=sink.Bit,chain});
        }
        string padded=Json(root,134_217_728);
        foreach(var item in added){Require(cells.Remove(item.Cell)&&nets.Remove(item.Net),"R1PaddingContraction");}
        foreach(var sink in sinks)cells[sink.Cell]!["connections"]![sink.Pin]![0]=JsonValue.Create(sink.Bit);
        Require(Json(root,134_217_728)==CanonicalJson.Canonical(original),"R1PaddingContraction");
        string report=Json(new{schema="chdl.r1.identity-padding-proof.v1",planHash=plan.Identity,parentMappedHash=Hash(parentJson),parentMappingIdentity=parent.Identity,policyHash=BoardEdaPlan.PaddingProfileHash,paddedHash=Hash(padded),sinks=proof,
            sinkCount=sinks.Count,addedCells=sinks.Count*4,depth=4,truthTable="output=A for all16 binaryaddresses",completeGraphContraction=true,originalPortsStateClocksLatencyUnchanged=true,qualified=false});
        return new(padded,report,Hash(report));
    }
}
