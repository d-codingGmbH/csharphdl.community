Use the .NET 10 SDK and target `net10.0` with C# 14. Add this reference to the project containing your hardware declarations.

```xml
<PackageReference Include="CSharpHDL.Compiler.Sdk" Version="[{version}]" PrivateAssets="all" />
```

The package brings in the hardware declaration types, runs the generator during the build, and emits the compiled model descriptors. Reference `CSharpHDL.Runtime` when the project also runs a simulation. The `CSharpHDL.Templates.Hardware` package gives you a configured design, simulation host, and tests.

Use the typed value operators `&`, `|`, `^` and `~` for operations admitted by the selected profile. Use `+` on matching signed or unsigned bit vectors. Keep port reads, drivers and register updates explicit with the `Hw` methods.
