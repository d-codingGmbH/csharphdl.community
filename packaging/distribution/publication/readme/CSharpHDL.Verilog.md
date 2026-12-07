Use this package from a `net10.0` export host. It emits Verilog from supported C# HDL models. Use `CSharpHDL.Verilog.Application` for the application workflow that writes export artifacts and can run a comparison with an explicitly configured simulator.

The project created by `CSharpHDL.Templates.Hardware` includes a working entry point. After building, run this command from the generated solution directory.

```sh
dotnet run --project HardwareDemo/HardwareDemo.csproj --no-build -- export --backend verilog --output out/verilog
```
