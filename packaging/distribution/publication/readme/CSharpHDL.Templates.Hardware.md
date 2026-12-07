Use the .NET 10 SDK and a NuGet configuration that resolves the C# HDL Community packages and their upstream dependencies. Install the downloaded template package and create a project.

```sh
dotnet new install ./CSharpHDL.Templates.Hardware.{version}.nupkg
dotnet new chdl-hardware --name HardwareDemo --output HardwareDemo
cd HardwareDemo
dotnet restore HardwareDemo.slnx --locked-mode --configfile /path/to/NuGet.Config
dotnet test HardwareDemo.slnx --no-restore
```

The generated project includes HDL declarations, a simulation host, test cases, and commands for exporting Verilog and VHDL. See the generated project's README for the workflow and optional tool prerequisites.
