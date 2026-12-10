using System.Text.Json;
using CSharpHDL.Ams;
using CSharpHDL.Eda;

namespace CSharpHDL.Eda.ToolHost;

internal static class SampledConverterMain
{
    internal static int Run(string[] args)
    {
        bool comparison = args[0] == "sampled-adc-compare";
        if (args.Length != (comparison ? 5 : 3) || args[1] != "--request" || string.IsNullOrWhiteSpace(args[2]) ||
            comparison && (args[3] != "--capture" || string.IsNullOrWhiteSpace(args[4])))
            return Refuse("Arguments", "/");
        try
        {
            string request = Ecp5ManagedStageFiles.ReadUtf8(args[2], SampledConverters.MaximumRequestBytes);
            if (args[0] == "sampled-pwm-rc")
            {
                Console.WriteLine(CSharpHDL.Protocol.CanonicalJson.Canonical(SampledPwmRc.Run(request)));
                return 0;
            }
            var result = SampledConverters.Run(request);
            using var output = Console.OpenStandardOutput();
            if (comparison)
            {
                string capture = Ecp5ManagedStageFiles.ReadUtf8(args[4], AdcControlComparison.MaximumCaptureBytes);
                AdcControlComparison.WriteResult(AdcControlComparison.Compare(result, capture), output);
            }
            else SampledConverters.WriteResult(result, output);
            output.WriteByte((byte)'\n');
            return 0;
        }
        catch (SampledConverterException error) { return Refuse(error.Code, error.Location); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EdaJobException or Ecp5ManagedException or ArgumentException)
        { return Refuse("RequestFile", "/"); }
    }

    internal static int RunStream(string[] args)
    {
        if (args.Length is not (5 or 7) || args[1] != "--request" || args[3] != "--output" ||
            args.Length == 7 && args[5] != "--capture")
            return Refuse("Arguments", "/");
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            string request = FullPath(args[2]);
            string result = FullPath(args[4]);
            string? observed = args.Length == 7 ? FullPath(args[6]) : null;
            using var source = File.OpenRead(request);
            using var capture = observed == null ? null : File.OpenRead(observed);
            using var output = new FileStream(result, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 1);
            var receipt = SampledConverters.RunStream(source, output, capture, cancel.Token);
            if ((ulong)output.Length > receipt.CommittedBytes) output.SetLength(checked((long)receipt.CommittedBytes));
            Console.WriteLine(JsonSerializer.Serialize(receipt, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return receipt.Status == "Completed" ? 0 : receipt.Code == "Canceled" ? 130 : 42;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EdaJobException or Ecp5ManagedException or ArgumentException)
        { return Refuse("StreamFile", "/"); }
        finally { Console.CancelKeyPress -= handler; }

        static string FullPath(string value)
        {
            string path = Path.GetFullPath(value);
            Ecp5ManagedStageFiles.RejectRedirect(path);
            return path;
        }
    }

    private static int Refuse(string code, string location)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { status = "Refused", code, location }));
        return 42;
    }
}
