using System.Diagnostics;
using System.Globalization;

namespace CSharpHDL.Runner.Worker;

/// <summary>Only handles returned by our fixed Process.Start path can be stopped. Stored PIDs are read-only evidence.</summary>
internal sealed class OwnedWorkerProcess : IDisposable
{
    private readonly Process process;
    private OwnedWorkerProcess(Process process) { this.process = process; Id = process.Id; StartTicks = process.StartTime.ToUniversalTime().Ticks; }
    internal int Id { get; }
    internal long StartTicks { get; }
    internal bool HasExited => process.HasExited;
    internal int ExitCode => process.ExitCode;
    internal Stream Output => process.StandardOutput.BaseStream;
    internal Stream Error => process.StandardError.BaseStream;
    internal static OwnedWorkerProcess Launch(LocalRunnerOptions options, string mode, RunRecord record, (int Pid, long Ticks)? parent)
    {
        if (mode is not ("supervise" or "execute")) throw WorkerData.Error("Unsupported", "Only fixed owned worker modes may be launched.");
        var start = new ProcessStartInfo(options.DotnetPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(WorkerHost).Assembly.Location); start.ArgumentList.Add(mode); start.ArgumentList.Add(WorkerData.Encode(options));
        start.ArgumentList.Add(record.RunId.ToString("D")); start.ArgumentList.Add(record.Token.ToString("D"));
        if (parent is { } owner) { start.ArgumentList.Add(owner.Pid.ToString(CultureInfo.InvariantCulture)); start.ArgumentList.Add(owner.Ticks.ToString(CultureInfo.InvariantCulture)); }
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        var process = Process.Start(start) ?? throw WorkerData.Error("MissingPrerequisite", "Fixed worker process did not start.");
        process.StandardInput.Close(); return new(process);
    }
    internal bool StopAndConfirm(int waitMilliseconds)
    {
        if (process.HasExited) return true;
        if (process.Id != Id || process.StartTime.ToUniversalTime().Ticks != StartTicks) throw WorkerData.Error("OwnershipLost", "Owned live process handle no longer matches its launch identity.");
        // The fixed execute child creates no descendant processes. No persisted PID is reopened for termination.
        process.Kill(); return process.WaitForExit(waitMilliseconds);
    }
    internal bool Wait(int milliseconds) => process.WaitForExit(milliseconds);
    public void Dispose() => process.Dispose();
}
