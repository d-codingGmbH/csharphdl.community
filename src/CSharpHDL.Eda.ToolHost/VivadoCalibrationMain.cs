using System.Text.Json;
using CSharpHDL.Eda;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda.ToolHost;

internal static class VivadoCalibrationMain
{
    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["vivado-calibration-plan"]:
                    Console.WriteLine(CanonicalJson.Canonical(VivadoCalibrationJob.Describe()));
                    return 0;
                case ["vivado-calibration-plan", "staged-failure"]:
                    Console.WriteLine(CanonicalJson.Canonical(VivadoCalibrationJob.Describe(stagedFailure: true)));
                    return 0;
                case ["vivado-calibration-status", var root]:
                    Write(VivadoCalibrationJob.Status(root));
                    return 0;
                case ["vivado-calibration-cancel", var root, var value] when Guid.TryParseExact(value, "D", out var attempt):
                    VivadoCalibrationJob.Cancel(root, attempt);
                    return 0;
                case ["vivado-calibration-start", var root, var launcher, var executable]:
                    return await StartAsync(root, launcher, executable, false).ConfigureAwait(false);
                case ["vivado-calibration-start", var root, var launcher, var executable, "staged-failure"]:
                    return await StartAsync(root, launcher, executable, true).ConfigureAwait(false);
                default:
                    return 2;
            }
        }
        catch (EdaJobException failure)
        {
            Console.Error.WriteLine($"REJECT {failure.Code}");
            return 42;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Console.Error.WriteLine("REJECT VivadoJobInputOutput");
            return 42;
        }
    }

    private static async Task<int> StartAsync(string root, string launcher, string executable, bool stagedFailure)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, signal) => { signal.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            var result = await VivadoCalibrationJob.StartAsync(root, launcher, executable, stagedFailure, cancellation.Token).ConfigureAwait(false);
            Write(result);
            return result.State switch { "Completed" => 0, "Cancelled" => 130, _ => 42 };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return 130; }
        finally { Console.CancelKeyPress -= handler; }
    }

    private static void Write(VivadoCalibrationStatus result) =>
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
}
