# C# HDL for Visual Studio Code

C# HDL lets you describe hardware in C#. The extension connects Visual Studio Code to
registered C# HDL projects for hierarchy inspection, source navigation,
hardware testing, simulation debugging and waveform viewing. HDL export and
board builds use the corresponding registered workflows and tools.

## Requirements

- Visual Studio Code Desktop 1.147.0 or later and the Microsoft C# extension.
- .NET 10 SDK for C# HDL projects and local services.
- A compatible project and the matching local C# HDL project service.

Build the project and register its local service before opening the project
view. Registration links the project, matching build outputs and service
configuration. The 1.0.3 Community NuGet packages provide the C# HDL libraries.
The project service and its registration are supplied separately from this
extension. Optional board builds require the registered toolchain for the board.

Open the trusted project workspace and run **C# HDL: Open Registered Hardware Project**.

The [C# HDL Community repository](https://github.com/d-codingGmbH/csharphdl.community)
contains the sources for the Community NuGet packages.

For project service setup and support, visit [d-coding GmbH](https://www.d-coding.de).
