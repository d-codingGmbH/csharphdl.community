using CSharpHDL;

namespace CSharpHDL.Runtime.Specimens;

[Module]
public class AliasMiddle
{
    public Output<Logic4> Y;
    [Instance("source"), Connect("Y", nameof(Y))] public Constant Source;
}

[Module]
public class AliasRoot
{
    public Output<Logic4> Y;
    [Instance("middle"), Connect("Y", nameof(Y))] public AliasMiddle Middle;
}

[Module]
public class EmptyModel { }
