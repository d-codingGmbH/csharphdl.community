# Build the C# HDL Community extensions

The Visual Studio and VS Code extensions use the same local UART project service.
The source and build files for both extensions are in this directory.

## Visual Studio VSIX

Use the x64 Developer PowerShell from Visual Studio 2026 18.12 or later with the Visual
Studio extension development workload installed. Select .NET SDK 10.0.403.
Run the following from the repository root.

```powershell
dotnet --version
$project = 'ide/tools/visual-studio-chdl/CSharpHDL.VisualStudio.csproj'
msbuild $project -restore -t:Rebuild -p:RestoreLockedMode=true -p:Configuration=Release -p:DeployExtension=false
```

The output is `ide/tools/visual-studio-chdl/bin/Release/CSharpHDL.VisualStudio.vsix`.

## VS Code VSIX

With Node.js 24 and npm, run the following from the repository root.

```sh
cd ide
npx --yes --package @vscode/vsce@4.1.1 vsce package --allow-missing-repository --no-dependencies --out ../artifacts/csharphdl-1.0.3.vsix
```

Create the repository's `artifacts` directory first if it does not exist.
Install the file with **Extensions → Install from VSIX** in VS Code Desktop.
VS Code installs the Microsoft C# extension as a dependency.

## SDK projects and native debugging in VS Code

Use the 1.0.3 compiler SDK and rebuild the local project service from this
checkout. For an SDK hardware library, enable `CSharpHdlCaptureProjectInputs`
and set the C# HDL source root to `$(MSBuildProjectDirectory)`. Register the
built `ProjectInputs` directory with the service and set `sdkProject` to `true`.
Enable waveform storage to use indexed native test recordings.

For sustained native debugging, update the local `.chdl-m26-debug.json`
registration so `adapterPath` points to `ide/tools/services/m26/dap-adapter.js`
from this checkout. Use absolute paths to the adapter and Node executable. The
adapter registration must select the matching project service and its sustained
live configuration. Both registrations remain workspace-local.

The Visual Studio UART walkthrough uses the frozen project-service
registration documented below.

## Start the UART example

From a clean checkout, build the local project service using .NET SDK
10.0.403. Its project references build the UART model and produce the matching
compiler snapshot. The initial restore uses the package source in the
repository's NuGet configuration.

```sh
dotnet restore src/CSharpHDL.Services.Projects.Cli/CSharpHDL.Services.Projects.Cli.csproj --locked-mode
dotnet build src/CSharpHDL.Services.Projects.Cli/CSharpHDL.Services.Projects.Cli.csproj -c Release --no-restore
python ide/prepare-uart-workspace.py
```

Use `--dotnet` if SDK 10.0.403 is installed outside `PATH`. Visual Studio
Waveforms also needs Node.js 24 on `PATH` or supplied using `--node`.
The preparation command checks project discovery before writing the workspace
registration. Close the IDE windows before running it again. The generated
registrations and service work files stay local to the checkout.

### VS Code

1. Open the repository folder in VS Code Desktop and trust the checkout.
2. Run **C# HDL: Open Registered Hardware Project**. The project is
   **Current** with eight hardware instances.
3. Run both C# HDL tests in **Testing**. The witness passes and the test for the
   core UART intentionally fails. Open the failed occurrence in the waveform
   and use its source action to select `Tx` at the original UART declaration.

### Visual Studio

In the Developer PowerShell, from the repository root, start a new instance
with the local registrations. Select **Release** after the solution opens.

```powershell
$uart = (Resolve-Path 'artifacts/ide-uart').Path
$env:CHDL_M27_REGISTRATION = Join-Path $uart 'vs-project/registration.json'
$env:CHDL_M28_WAVE_REGISTRATION = Join-Path $uart 'vs-wave-registration.json'
devenv (Join-Path $uart 'CSharpHDL.Uart.slnx')
```

1. Open **Tools → C# HDL → Registered Hardware Project** and select **Refresh**. The project is
   **Current** with eight hardware instances.
2. Open **Tools → C# HDL → Waveforms**, select **Connect or refresh project**,
   then **Run tests and inspect result**. The witness passes and the core UART test
   intentionally fails.
3. Open the latest native capture and its failed occurrence. The settled
   waveform sample is at 3 fs. The source action selects `Tx` in the
   original UART file.

If the service reports `StaleCompiler`, close the IDE and rebuild the service
and UART model together from this checkout. Repeat workspace preparation against
that build.
