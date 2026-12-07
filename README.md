# C# HDL Community

C# HDL provides hardware declarations in C#, a compiler and native simulation
runtime, Verilog and VHDL exporters, and project and trace services.

## Build

Install .NET SDK 10.0.403. The solution uses C# 14 for the application libraries.
The compiler and generator use .NET Standard 2.0 so they can be loaded by Roslyn.

```sh
dotnet restore Community.slnx --locked-mode
dotnet build Community.slnx -c Release --no-restore
```

The compiler SDK assets and editable hardware project template are under
`packaging/distribution`. External simulators and FPGA tools are acquired from
their providers for workflows that use them.

## IDE extensions

The [IDE build and UART guide](ide/BUILD.md) covers building the Visual Studio
and VS Code extensions and connecting them to the local project service.

## Typed hardware values

Use `&`, `|`, `^` and `~` on matching hardware values where the corresponding
`Hw` operation is available. `+` wraps at the declared width for equal-width,
equal-signedness `Bits<W>` or `SignedBits<W>` operands. Port reads, register
reads and updates still use `Hw.Read`, `Hw.Q`, `Hw.Drive` and `Hw.Next`. The
[template toggle](packaging/distribution/template/examples/Toggle.cs.txt) shows
a clocked update.

The project is licensed under Apache-2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE).

[d-coding GmbH](https://www.d-coding.de)
