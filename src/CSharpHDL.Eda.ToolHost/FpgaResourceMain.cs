using System.Diagnostics;
using System.Security.Cryptography;

namespace CSharpHDL.Eda.ToolHost;

/// <summary>Dispatches the selected local FPGA resource adapter from an explicit qualification checkout.</summary>
internal static class FpgaResourceMain
{
    private const string PythonLaunchHash = "07919b0fbf82742c24420d7dcadbd459f61bc1feb638eca02b81dccab2daf4d5";
    private const string AdapterPath = "tools/eda/fpga-resource-jobs.py";
    private const string MemoryMappingPath = "tools/native/m16-independent-mapping.py";
    private const string MemoryMappingResource = "memory-independent-mapping.py";
    private static readonly string[] AdapterFiles =
    [
        AdapterPath,
        "tools/eda/verify-resource-contract.py",
        "tools/eda/verify-resource-ram.py",
        "tools/eda/verify-resource-dsp.py",
        "tools/eda/verify-resource-timing.py",
        "tools/eda/verify-routed-timing.py",
        "tools/eda/verify-opensta.py",
        MemoryMappingPath,
        "tools/migration/verilog/migration/process.py",
        "tools/migration/verilog/migration/_process_guardian.py",
        "specs/eda/m35/resource-jobs-v1.json"
    ];

    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length is < 5 or > 17 || args.Length % 2 == 0)
                return Refuse("Arguments");

            string operation = args[0]["fpga-resource-".Length..];
            if (operation is not ("catalog" or "plan" or "run" or "status" or "cancel" or "resume"))
                return Refuse("Arguments");

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int index = 1; index < args.Length; index += 2)
            {
                string name = args[index];
                string value = args[index + 1];
                if (name is not ("--repository" or "--python" or "--store" or "--request" or
                    "--plan-sha256" or "--key" or "--job" or "--previous") ||
                    value.Length is < 1 or > 4096 || value.Any(char.IsControl) || !fields.TryAdd(name, value))
                    return Refuse("Arguments");
            }

            if (!fields.Remove("--repository", out string? repository) ||
                !fields.Remove("--python", out string? python) ||
                !Path.IsPathFullyQualified(repository) || !Path.IsPathFullyQualified(python))
                return Refuse("Arguments");

            if (!OperatingSystem.IsMacOS() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                != System.Runtime.InteropServices.Architecture.Arm64)
                return Refuse("UnsupportedHost");

            var info = new FileInfo(python);
            if (!info.Exists || info.Length is < 1 or > 1048576)
                return Refuse("StaleTools");
            using (var stream = info.OpenRead())
            {
                string launcher = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
                if (launcher != PythonLaunchHash)
                    return Refuse("StaleTools");
            }

            foreach (string relative in AdapterFiles)
            {
                string file = Path.Combine(repository, relative);
                var input = new FileInfo(file);
                if (!input.Exists)
                    return Refuse("MissingRuntimeAdapter");
                if ((input.Attributes & FileAttributes.ReparsePoint) != 0 || input.Length > 1048576)
                    return Refuse("StaleOptions");
                string resourceName = relative == MemoryMappingPath ? MemoryMappingResource : input.Name;
                using var registered = typeof(FpgaResourceMain).Assembly.GetManifestResourceStream(
                    "FpgaResource." + resourceName);
                using var current = input.OpenRead();
                if (registered is null)
                    return Refuse("MissingRuntimeAdapter");
                byte[] currentHash = await SHA256.HashDataAsync(current);
                byte[] registeredHash = await SHA256.HashDataAsync(registered);
                if (!currentHash.AsSpan().SequenceEqual(registeredHash))
                    return Refuse("StaleOptions");
            }
            string adapter = Path.Combine(repository, AdapterPath);

            var start = new ProcessStartInfo(python) { UseShellExecute = false, WorkingDirectory = repository };
            start.Environment.Clear();
            start.Environment["PATH"] = "/usr/bin:/bin";
            start.Environment["LANG"] = "C.UTF-8";
            start.Environment["LC_ALL"] = "C.UTF-8";
            start.ArgumentList.Add("-EsB");
            start.ArgumentList.Add(adapter);
            start.ArgumentList.Add(operation);
            foreach (var field in fields)
            {
                start.ArgumentList.Add(field.Key);
                start.ArgumentList.Add(field.Value);
            }

            using var process = Process.Start(start);
            if (process is null)
                return Refuse("AdapterStart");
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                                      System.ComponentModel.Win32Exception)
        {
            return Refuse("AdapterStart");
        }
    }

    private static int Refuse(string code)
    {
        Console.WriteLine($$"""{"status":"Refused","code":"{{code}}","nativeWorkerLaunches":0}""");
        return 42;
    }
}
