using System.Text.Json;

namespace CSharpHDL.ReferenceWorkflows;

public static partial class Functional
{
    /// <summary>Authenticate original source/independent goals before any
    /// descriptor, generator, native execution or export is read.</summary>
    public static FunctionalGoals BindGoals(IReadOnlyDictionary<string,string> board4Originals,
        IReadOnlyDictionary<string,string> board217Originals,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(board4Originals);ArgumentNullException.ThrowIfNull(board217Originals);
        var cases=ReadGoals(cancellationToken);
        Authenticate(cases[0],board4Originals,cancellationToken);Authenticate(cases[1],board217Originals,cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(Hash("chdl.r1.functional.bound-goals.v1\n"+AssetHash+"\n"+ProjectionHash),cases);
    }
    internal static void Authenticate(FunctionalCase goal,IReadOnlyDictionary<string,string> originals,CancellationToken token)
    {
        Require(originals.Count==10,"FunctionalSources","The fixed Board case requires exactly ten original sources.");
        var expected=goal.Sources.ToDictionary(s=>s.Path,StringComparer.Ordinal);var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var pair in originals)
        {
            token.ThrowIfCancellationRequested();
            Require(seen.Count<10&&seen.Add(pair.Key)&&expected.TryGetValue(pair.Key,out _),"FunctionalSources","The original source inventory differs from the independently authored goal.");
            var row=expected[pair.Key];
            Require(pair.Value is not null&&pair.Value.Length<=row.Bytes&&Utf8.GetByteCount(pair.Value)==row.Bytes,
                "FunctionalSourceBytes","Original source bytes differ from the pre-DUT source selection.");
            Require(Hash(pair.Value!)==row.Hash,"FunctionalSourceHash","Original source differs from the authenticated independent Board goal.");
        }
        Require(seen.Count==10,"FunctionalSources","The actual original source enumeration is incomplete.");
    }
    private static IReadOnlyList<FunctionalCase> ReadGoals(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream=typeof(Functional).Assembly.GetManifestResourceStream("Board.FunctionalGoals.v1.json")
            ??throw Error("FunctionalGoalResource","The installed independent goal resource is missing.");
        Require(stream.Length==35508,"FunctionalGoalResource","The fixed independent resource byte count differs.");
        var bytes=new byte[35508];stream.ReadExactly(bytes);token.ThrowIfCancellationRequested();
        Require(Hash(bytes)==AssetHash,"FunctionalGoalResource","The authenticated compact independent goal bytes differ.");
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=12});var data=document.RootElement;
        Fields(data,"schema","sourceCorpusSha256","sourceCorpusBytes","sourceScenarios","oracleSha256","projectionSha256","edges","goalPhases","roles","cases");
        Require(data.GetProperty("schema").GetString()=="chdl.r1.fixed-functional-goals.v1"&&data.GetProperty("sourceCorpusSha256").GetString()==CorpusHash&&
            data.GetProperty("sourceCorpusBytes").GetInt32()==4296778&&data.GetProperty("sourceScenarios").GetInt32()==65&&
            data.GetProperty("oracleSha256").GetString()=="db6611a28bdad5fe06dba36ba18f53c95fc13c1968b52d40f1a447c517240e83"&&
            data.GetProperty("projectionSha256").GetString()==ProjectionHash&&data.GetProperty("edges").GetInt32()==8192,
            "FunctionalGoalIdentity","Independent reference/projection/geometry identities differ.");
        Require(data.GetProperty("goalPhases").EnumerateArray().Select(v=>v.GetString()).SequenceEqual(new[]{"A","F"})&&
            data.GetProperty("roles").EnumerateArray().Select(v=>v.GetString()).SequenceEqual(new[]{"pwmOut","uartTx"}),"FunctionalGoalRoles","The fixed independent role/phase ledger differs.");
        var rows=data.GetProperty("cases");Require(rows.GetArrayLength()==2,"FunctionalGoalCases","Exactly CPB4 and CPB217 are required.");
        var cases=new List<FunctionalCase>(2);
        foreach(var row in rows.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();Fields(row,"cyclesPerBit","scenarioId","sources","uartTx","pwmOut");
            int cpb=row.GetProperty("cyclesPerBit").GetInt32();Require(cpb==(cases.Count==0?4:217),"FunctionalGoalCases","The fixed source configuration order differs.");
            string tx=row.GetProperty("uartTx").GetString()!,pwm=row.GetProperty("pwmOut").GetString()!;
            Require(tx.Length==8192&&pwm.Length==8192&&tx.All(c=>c is '0' or '1')&&pwm.All(c=>c is '0' or '1'),"FunctionalGoalBits","Complete independently defined8192-edge binary observations are required.");
            var sourceRows=row.GetProperty("sources");Require(sourceRows.GetArrayLength()==10,"FunctionalGoalSources","Exactly ten original source rows are required.");
            var sources=new List<FunctionalSource>(10);var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var source in sourceRows.EnumerateArray())
            {
                Fields(source,"path","sha256","bytes");string path=source.GetProperty("path").GetString()!,hash=source.GetProperty("sha256").GetString()!;
                int count=source.GetProperty("bytes").GetInt32();
                Require(path.Length==6&&path.StartsWith("h/",StringComparison.Ordinal)&&path.EndsWith(".cs",StringComparison.Ordinal)&&names.Add(path)&&
                    hash.Length==64&&hash.All(c=>c is>='0'and<='9'or>='a'and<='f')&&count is>0 and<=1048576,"FunctionalGoalSources","Malformed fixed source facts.");
                sources.Add(new(path,hash,count));
            }
            cases.Add(new(cpb,row.GetProperty("scenarioId").GetString()!,sources.AsReadOnly(),tx,pwm));
        }
        return cases.AsReadOnly();
    }
    private static void Fields(JsonElement value,params string[] names)
    {
        Require(value.ValueKind==JsonValueKind.Object,"FunctionalGoalShape","Closed goal objects are required.");
        var actual=value.EnumerateObject().Select(p=>p.Name).ToArray();
        Require(actual.Length==names.Length&&actual.ToHashSet(StringComparer.Ordinal).SetEquals(names),"FunctionalGoalShape","Unknown or duplicated independent goal fields.");
    }
}
