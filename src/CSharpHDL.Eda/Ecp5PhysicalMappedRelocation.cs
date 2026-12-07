using System.Text;
using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record Ecp5PhysicalRelocationLibrary(string RelativePath,string OriginalContent,string CurrentContent);
public sealed record Ecp5PhysicalRelocationLibraryBinding(string RelativePath,string Sha256,int Bytes);
public sealed record Ecp5PhysicalMappedRelocationInput(string ParentMappedJson,string FreshMappedJson,string OriginalOssRoot,
    string CurrentOssRoot,IReadOnlyList<Ecp5PhysicalRelocationLibrary> Libraries);
public sealed class Ecp5PhysicalMappedRelocationException(string code):Exception(code){public string Code{get;}=code;}

/// <summary>Pure exact relocation of qualified library source positions. This is not native-producer or functional qualification.</summary>
public static class Ecp5PhysicalMappedRelocation
{
    public const string Version="chdl.eda.ecp5-mapped-source-relocation.v1";
    private const string RootSuffix="/artifacts/toolchains/eda-m12/oss-cad-suite-20261101/oss-cad-suite";
    private const string SourceSuffix="/libexec/../share/yosys/";
    private static readonly UTF8Encoding Utf8=new(false,true);
    public static IReadOnlyList<Ecp5PhysicalRelocationLibraryBinding> QualifiedLibraries{get;}=Array.AsReadOnly(new[]{
        new Ecp5PhysicalRelocationLibraryBinding("abc9_model.v","abb7c5f89ef4f775ffc1a34ffe17762e69249f020ccb6e860a3b12b715109bf3",764),
        new("lattice/arith_map_ccu2c.v","46f63e58251d21088783e817c609aed5ecdf075b938d038de1b310c4ee89bbe6",2592),
        new("lattice/ccu2c_sim.vh","178b1310b2e70768114e1c795118529055799df1ad650a09d0613b3856a81ccc",1624),
        new("lattice/cells_bb_ecp5.v","7bae1bac3c17da25d2a17eff7747ed924bf1ffd8787871eddc145e52319207e2",62108),
        new("lattice/cells_ff.vh","9d3c49d7a470d87a8888ffef5312334f5a4b9567d71bffb33782f88a59c296f4",6129),
        new("lattice/cells_io.vh","bbc7bb1406ed0d249ac588f1216c3c3964eb98a802816a4a21b14703d8dae62b",2055),
        new("lattice/cells_map_trellis.v","ea608cada6e640bf555afb9a5328dfddf23e03137bf1e67ba80d195c113d2126",15010),
        new("lattice/cells_sim_ecp5.v","26a9e84042ec9f5ecbbe1dcacc34e610c0cadfe9a83d52193a6d2be83191f11d",11868),
        new("lattice/common_sim.vh","3d55fcb1b659f9a99e081d0e8cd3e0a74fb8d659644103db9ad10b04a64ce75d",9490)});

    public static EdaDocument Verify(Ecp5PhysicalMappedRelocationInput input,CancellationToken token=default)
        =>VerifyCore(input,true,token);

    internal static EdaDocument VerifyCore(Ecp5PhysicalMappedRelocationInput input,bool qualifiedParent,CancellationToken token=default)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(input);token.ThrowIfCancellationRequested();
            Need(Utf8.GetByteCount(input.ParentMappedJson)<=4194304&&Utf8.GetByteCount(input.FreshMappedJson)<=4194304,"RelocationLimit");
            string parentHash=Hash(input.ParentMappedJson),freshHash=Hash(input.FreshMappedJson);
            if(qualifiedParent)Need(parentHash is "6581b81cc8865a7e8f57dc28cf3638e15f31fdca478c371fbfda6b02dcc2fd7f" or
                "3db00d11be1d6e32b11a47e289a6b8a23e8500fd79170374629aedee49464b9e","RelocationParent");
            Root(input.OriginalOssRoot);Root(input.CurrentOssRoot);Need(input.OriginalOssRoot!=input.CurrentOssRoot,"RelocationRoots");
            Need(input.Libraries is not null&&input.Libraries.Count==9&&input.Libraries.Select(l=>l.RelativePath).SequenceEqual(QualifiedLibraries.Select(l=>l.RelativePath)),"RelocationLibraries");
            for(int i=0;i<9;i++)
            {
                token.ThrowIfCancellationRequested();var row=input.Libraries[i];var pin=QualifiedLibraries[i];
                Need(Utf8.GetByteCount(row.OriginalContent)==pin.Bytes&&Utf8.GetByteCount(row.CurrentContent)==pin.Bytes&&
                    Hash(row.OriginalContent)==pin.Sha256&&Hash(row.CurrentContent)==pin.Sha256,"RelocationLibraryBytes");
            }
            return Compare(input,parentHash,freshHash,token);
        }
        catch(Ecp5PhysicalMappedRelocationException){throw;}catch(OperationCanceledException){throw;}
        catch(Exception e)when(e is JsonException or ProtocolContractException or InvalidOperationException or ArgumentException or NullReferenceException or OverflowException)
        {throw new Ecp5PhysicalMappedRelocationException("RelocationShape");}
    }

    // The synthetic unit boundary exercises the exact graph/raw operation only;
    // the public entry additionally binds both real parent and all nine library pins.
    internal static EdaDocument Compare(Ecp5PhysicalMappedRelocationInput input,string parentHash,string freshHash,CancellationToken token)
    {
        var parent=CanonicalJson.Parse(input.ParentMappedJson,4194304);var fresh=CanonicalJson.Parse(input.FreshMappedJson,4194304);
        var replacements=new Dictionary<string,string>(StringComparer.Ordinal);int changedLeaves=0,references=0;
        var used=new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonElement a,JsonElement b,bool attributes=false,string? name=null)
        {
            token.ThrowIfCancellationRequested();Need(a.ValueKind==b.ValueKind,"RelocationStructure");
            if(a.ValueKind==JsonValueKind.Object)
            {
                var aa=a.EnumerateObject().ToArray();var bb=b.EnumerateObject().ToArray();
                Need(aa.Select(p=>p.Name).SequenceEqual(bb.Select(p=>p.Name)),"RelocationStructure");
                for(int i=0;i<aa.Length;i++)Walk(aa[i].Value,bb[i].Value,name=="attributes",aa[i].Name);
            }
            else if(a.ValueKind==JsonValueKind.Array)
            {
                Need(a.GetArrayLength()==b.GetArrayLength(),"RelocationStructure");for(int i=0;i<a.GetArrayLength();i++)Walk(a[i],b[i]);
            }
            else if(attributes&&name=="src"&&a.ValueKind==JsonValueKind.String)
            {
                string before=a.GetString()!,after=b.GetString()!,expected=before;int count=0;
                foreach(var pin in QualifiedLibraries)
                {
                    string original=input.OriginalOssRoot+SourceSuffix+pin.RelativePath+":";
                    string current=input.CurrentOssRoot+SourceSuffix+pin.RelativePath+":";
                    int index=0;while((index=before.IndexOf(original,index,StringComparison.Ordinal))>=0)
                    {
                        Need(index==0||before[index-1]=='|',"RelocationRoots");int start=index+original.Length,end=start;
                        while(end<before.Length&&before[end]!='|')end++;
                        string coordinate=before[start..end];Need(Coordinate(coordinate),"RelocationSourcePosition");
                        count++;index=start;used.Add(pin.RelativePath);
                    }
                    expected=expected.Replace(original,current,StringComparison.Ordinal);
                }
                Need(expected==after,"RelocationSourcePosition");
                if(count==0)Need(a.GetRawText()==b.GetRawText(),"RelocationStructure");
                else
                {
                    Need(a.GetRawText()!=b.GetRawText(),"RelocationSourcePosition");changedLeaves++;references+=count;
                    if(replacements.TryGetValue(b.GetRawText(),out string? previous))Need(previous==a.GetRawText(),"RelocationRawInverse");
                    else replacements.Add(b.GetRawText(),a.GetRawText());
                }
            }
            else Need(a.GetRawText()==b.GetRawText(),"RelocationStructure");
        }
        Walk(parent,fresh);Need(changedLeaves>0&&references>0,"RelocationNoChanges");
        string inverse=input.FreshMappedJson;
        foreach(var pair in replacements.OrderByDescending(p=>p.Key.Length))
        {token.ThrowIfCancellationRequested();inverse=inverse.Replace(pair.Key,pair.Value,StringComparison.Ordinal);}
        Need(inverse==input.ParentMappedJson,"RelocationRawInverse");
        var value=CanonicalJson.Parse(JsonSerializer.Serialize(new{schema=Version,parentMappedJsonHash=parentHash,freshMappedJsonHash=freshHash,
            originalOssRoot=input.OriginalOssRoot,currentOssRoot=input.CurrentOssRoot,libraryBindings=QualifiedLibraries,
            changedSourceLeaves=changedLeaves,relocatedSourceReferences=references,referencedLibraries=used.Order(StringComparer.Ordinal).ToArray(),
            inverseRawSha256=Hash(inverse),allOtherJsonValuesAndTypesUnchanged=true,sourceCoordinateTextUnchanged=true,
            originalRawBytesRecovered=true,rawInputsRewritten=false,structuralOnly=true,nativeProducerVerified=false,
            functionalQualified=false,physicalQualified=false,programmingAuthority=false},new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase}));
        return new(CanonicalJson.Seal(value));
    }
    internal static Ecp5PhysicalMappedRelocationInput Snapshot(Ecp5PhysicalMappedRelocationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);Need(input.Libraries is not null&&input.Libraries.Count==9,"RelocationLibraries");
        return input with{Libraries=Array.AsReadOnly(input.Libraries.Take(10).ToArray())};
    }
    private static bool Coordinate(string value)
    {
        if(value.Length is <1 or >128)return false;
        return value.All(c=>char.IsAsciiDigit(c)||c is '.' or '-')&&char.IsAsciiDigit(value[0])&&char.IsAsciiDigit(value[^1]);
    }
    private static void Root(string root)=>Need(root is{Length:>0 and <4096}&&Path.IsPathFullyQualified(root)&&
        Path.GetFullPath(root)==root&&root.EndsWith(RootSuffix,StringComparison.Ordinal)&&!root.Any(char.IsControl)&&!root.Contains('\\'),"RelocationRoots");
    private static string Hash(string value)=>Ecp5PhysicalTimingWire.HashText(value);
    private static void Need([DoesNotReturnIf(false)] bool value,string code){if(!value)throw new Ecp5PhysicalMappedRelocationException(code);}
}
