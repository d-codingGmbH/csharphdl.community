Reference this package from a `net10.0` simulation host.

```xml
<PackageReference Include="CSharpHDL.Runtime" Version="[{version}]" />
```

Use `RuntimeLoader.Load` to load a generated model descriptor with its matching source files and runtime limits. Create a session, schedule inputs at explicit times, advance the simulation, and read settled samples. The `CSharpHDL.Compiler.Sdk` package generates the descriptors at build time.
