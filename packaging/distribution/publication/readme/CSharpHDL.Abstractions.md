Use the declaration types in the `CSharpHDL` namespace to describe hardware. A clocked process reads register state with `Hw.Q` and schedules a next value with `Hw.Next` on its declared clock.

```csharp
using CSharpHDL;

[Module]
public sealed class Toggle
{
    public Input<Logic4> Clock;
    [Initial("0")] public Register<Logic4> State;

    [Clocked(nameof(Clock))]
    public void Tick()
    {
        Hw.Next(State, ~Hw.Q(State));
    }
}
```

In a .NET 10 design project, reference `CSharpHDL.Compiler.Sdk` to compile declarations and generate model descriptors. The SDK brings in this `netstandard2.0` library as a dependency.
