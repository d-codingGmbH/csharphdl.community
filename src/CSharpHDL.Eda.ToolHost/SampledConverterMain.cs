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

    private static int Refuse(string code, string location)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { status = "Refused", code, location }));
        return 42;
    }
}
