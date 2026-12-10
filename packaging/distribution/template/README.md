# C# HDL hardware application

This solution contains an editable hardware design, a runnable .NET simulation
host, and xUnit tests. It uses .NET SDK 10.0.403, C# 14, and C# HDL 1.0.2.
Restore using a NuGet configuration that resolves the Community and upstream
packages.

```sh
dotnet restore HardwareDemo.slnx --use-lock-file
dotnet build HardwareDemo.slnx --no-restore
dotnet test HardwareDemo.Tests/HardwareDemo.Tests.csproj --no-build --no-restore
dotnet run --project HardwareDemo/HardwareDemo.csproj --no-build -- run --edges 8192
dotnet run --project HardwareDemo/HardwareDemo.csproj --no-build -- export --backend both --output out/hdl
```

The design sources are in `HardwareDemo/h`. The installed template includes
the release lockfiles. The `examples/Toggle.cs.txt` snippet shows `~Hw.Q(State)`
inside a clocked state update. The default tests cover simulation
and export. The separate `IntentionalFault` case demonstrates a failed
assertion. Export writes HDL and source maps.

The application and template are distributed under the Apache License, Version
2.0. See LICENSE.txt and NOTICE.txt.
