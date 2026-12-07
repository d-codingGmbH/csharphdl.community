using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HardwareDemo;

// Independently authored fixture goals. This code receives original source only,
// never compiler plans, catalog rows, generated artifacts or DUT contract bytes.
// Roslyn supplies syntax spans; the profile fields, values and roles below are
// handwritten expectations for these two fixed ordinary-source fixtures.
public sealed record ExpectedContract(string Json,string Sha256,IReadOnlyList<uint> Words);
public static class ReferenceProjection
{
    private sealed record Word(string Name,int Offset,string Access,uint Mask,uint Maximum,IReadOnlyDictionary<string,string> Endpoints);
    public static ExpectedContract Create(string source,string path,string instance)
        =>Build(source,path,"Bank","global::R.Bank",instance,[
            new("CONTROL",32,"ReadWrite",3,uint.MaxValue,Roles(("Value","CV"))),
            new("STATUS",36,"WriteOneToClear",7,uint.MaxValue,Roles(("Value","SV"),("HardwareSet","HardwareSet"))),
            new("DATA",40,"FifoData",255,uint.MaxValue,Roles(("ReadData","Head"),("ReadValid","HeadValid"),("ReadPop","Pop"),("WriteReady","CanPush"),("WritePush","Push"),("WriteData","PushData"))),
            new("LEVEL",44,"ReadOnly",0,uint.MaxValue,Roles(("Value","Level"))),
            new("PWM_SHADOW",48,"ReadWrite",511,256,Roles(("Value","PV"))),
            new("PWM_ACTIVE",52,"ReadOnly",0,uint.MaxValue,Roles(("Value","Active"))),
            new("ACQ_COUNT",56,"ReadOnly",0,uint.MaxValue,Roles(("Value","Acq"))),
            new("TX_COUNT",60,"ReadOnly",0,uint.MaxValue,Roles(("Value","Tx")))
        ],[]);
    private static Dictionary<string,string> Roles(params(string Role,string Name)[] values)
        =>values.ToDictionary(p=>p.Role,p=>p.Name,StringComparer.Ordinal);
    private static ExpectedContract Build(string source,string path,string className,string bankKey,string instance,IReadOnlyList<Word> words,string[] dependencies)
    {
        // This is a closed independent ledger for the byte-exact previously
        // qualified declaration, not a general attribute binder. Authenticate
        // that input before claiming these handwritten attribute/type facts.
        if(path!="h/b.cs"||Digest(source)!="1a57fcc8d16b98bc159a4ab4c6015d22abc0bcd7f9199fcb812782f68463831a")
            throw new InvalidOperationException("Independent R1 declaration proof requires the exact original bank source.");
        string hash=Digest(source);var syntax=CSharpSyntaxTree.ParseText(source,new CSharpParseOptions(LanguageVersion.CSharp14)).GetRoot();
        var bank=syntax.DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c=>c.Identifier.ValueText==className);
        object Site(int start,int length,string declaration)=>new {path,hash,start,length,declaration};
        object Argument(string name,string kind,string value)=>new {name,kind,value};
        string Key(string name)=>bankKey+"."+name;
        string Decimal(uint value)=>value.ToString(CultureInfo.InvariantCulture);
        var sourceRows=new List<object>();
        var bus=Roles(("Clock","K"),("Reset","Rst"),("RequestValid","V"),("RequestReady","Ready"),("RequestWrite","W"),("Address","A"),
            ("WriteData","D"),("WriteStrobes","S"),("ResponseValid","Valid"),("ResponseReady","Take"),("ReadData","Q"),("Error","Error"));
        var bankArgs=new Dictionary<string,object>(StringComparer.Ordinal){{"BusProfile",Argument("BusProfile","String","r1-reg32-v1")}};
        foreach(var role in bus)bankArgs.Add(role.Key,Argument(role.Key,"Endpoint",Key(role.Value)));
        sourceRows.Add(new {declarationKey=bankKey,source=Site(bank.Span.Start,bank.Span.Length,bankKey),
            boundArguments=bankArgs.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>p.Value).ToArray(),dependencies});
        var projectedWords=new List<object>();
        foreach(var word in words)
        {
            string declaration=Key(word.Name);
            var variable=bank.Members.OfType<FieldDeclarationSyntax>().SelectMany(f=>f.Declaration.Variables).Single(v=>v.Identifier.ValueText==word.Name);
            var args=new Dictionary<string,object>(StringComparer.Ordinal)
            {
                ["ByteOffset"]=Argument("ByteOffset","Integer",word.Offset.ToString(CultureInfo.InvariantCulture)),
                ["Width"]=Argument("Width","Integer","32"),["Access"]=Argument("Access","Enum",word.Access),["Reset"]=Argument("Reset","Integer","0"),
                ["WriteMask"]=Argument("WriteMask","Integer",Decimal(word.Mask)),["Maximum"]=Argument("Maximum","Integer",Decimal(word.Maximum))
            };
            foreach(var role in word.Endpoints)args.Add(role.Key,Argument(role.Key,"Endpoint",Key(role.Value)));
            sourceRows.Add(new {declarationKey=declaration,source=Site(variable.Span.Start,variable.Span.Length,declaration),
                boundArguments=args.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>p.Value).ToArray(),dependencies});
            projectedWords.Add(new {declarationKey=declaration,byteOffset=word.Offset,width=32,access=word.Access,resetBits="00000000000000000000000000000000",
                writeMask=word.Mask,maximum=word.Maximum,endpoints=word.Endpoints.ToDictionary(p=>p.Key,p=>Key(p.Value),StringComparer.Ordinal)});
        }
        string json=Canonical(new
        {
            schema="chdl.native.register-contract-projection.v1",nativeProfile="m17-v1",
            profileContractHash="1e79d5665a0f05dc1e3fe64d5cce7239405dca4cf43121828c3b32bf617b5298",busProfile="r1-reg32-v1",closedBankDeclarationKey=bankKey,instancePath=instance,
            originalSourceDeclarations=sourceRows.OrderBy(row=>JsonSerializer.SerializeToElement(row).GetProperty("declarationKey").GetString(),StringComparer.Ordinal).ToArray(),
            resolvedParameters=dependencies.Select(key=>new {declarationKey=key,kind="Width",value="32"}).ToArray(),words=projectedWords,
            contractIdPlacement=new {firstOffset=0,words=8,wordBits=32,encoding="Digest-address-ascending bytes grouped as little-endian UInt32"}
        });
        string digest=Digest(json);byte[] bytes=Convert.FromHexString(digest);
        return new(json,digest,Enumerable.Range(0,8).Select(i=>BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4*i,4))).ToArray());
    }
    private static string Digest(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Canonical(object value)
    {
        using var output=new MemoryStream();
        using(var writer=new Utf8JsonWriter(output,new JsonWriterOptions{Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))
            Write(writer,JsonSerializer.SerializeToElement(value));
        return Encoding.UTF8.GetString(output.ToArray());
    }
    private static void Write(Utf8JsonWriter writer,JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object)
        {writer.WriteStartObject();foreach(var field in value.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal)){writer.WritePropertyName(field.Name);Write(writer,field.Value);}writer.WriteEndObject();}
        else if(value.ValueKind==JsonValueKind.Array)
        {writer.WriteStartArray();foreach(var item in value.EnumerateArray())Write(writer,item);writer.WriteEndArray();}
        else value.WriteTo(writer);
    }
}
