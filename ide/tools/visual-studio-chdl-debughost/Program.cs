using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: AssemblyInformationalVersion("1.0.0")]
namespace Chdl.VisualStudio.DebugHost
{
    // Byte-preserving stdio transport. Only the explicitly launched child is owned.
    internal static class Program
    {
        private static string Physical(string value, bool directory)
        {
            if (!Path.IsPathRooted(value) || value.IndexOf('"') >= 0 || value.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) throw new InvalidDataException("Absolute operator path required.");
            value = Path.GetFullPath(value);
            for (string item = value; !string.IsNullOrEmpty(item); item = Path.GetDirectoryName(item))
                if ((File.Exists(item) || Directory.Exists(item)) && (File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked paths are unavailable.");
            if (directory ? !Directory.Exists(value) : !File.Exists(value)) throw new FileNotFoundException("Registered input unavailable.");
            return value;
        }
        private static async Task Copy(Stream source, Stream target, Stream record, long limit)
        {
            byte[] buffer = new byte[8192]; long total = 0; int count;
            while ((count = await source.ReadAsync(buffer, 0, buffer.Length)) != 0)
            {
                total += count; if (total > limit) throw new InvalidDataException("Adapter transport budget exceeded.");
                await record.WriteAsync(buffer, 0, count); await record.FlushAsync();
                await target.WriteAsync(buffer, 0, count); await target.FlushAsync();
            }
        }
        private static int Main(string[] args)
        {
            try { return Run(args).GetAwaiter().GetResult(); }
            catch { Console.Error.WriteLine("C# HDL installed debug transport unavailable; inspect the private session receipt."); return 2; }
        }
        private static async Task<int> Run(string[] args)
        {
            if ((args.Length != 6 && args.Length != 8) || args[0] != "--node" || args[2] != "--registration" || args[4] != "--record" ||
                args.Length == 8 && (args[6] != "--profile" || args[7] != "m32")) throw new InvalidDataException("Closed launch arguments required.");
            string node = Physical(args[1], false), registration = Physical(args[3], false), work = Physical(args[5], true);
            string adapter = Physical(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, args.Length == 8 ? "debug/tools/services/composition/dap-adapter.js" : "debug/tools/services/live-debug/dap-adapter.js"), false);
            using (var input = new FileStream(Path.Combine(work, "host-input.dap"), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var output = new FileStream(Path.Combine(work, "host-output.dap"), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var errors = new FileStream(Path.Combine(work, "adapter-stderr.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var child = new Process { StartInfo = new ProcessStartInfo(node, "\"" + adapter + "\" --registration \"" + registration + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true } })
            {
                child.Start(); var handle = child.Handle;
                File.WriteAllText(Path.Combine(work, "adapter-process.txt"), child.Id + "\n" + child.StartTime.ToUniversalTime().ToString("O") + "\n", new UTF8Encoding(false));
                Task fromHost = Task.Run(async () => { try { await Copy(Console.OpenStandardInput(), child.StandardInput.BaseStream, input, 8388608); } finally { child.StandardInput.Close(); } });
                Task toHost = Copy(child.StandardOutput.BaseStream, Console.OpenStandardOutput(), output, 8388608);
                Task stderr = Copy(child.StandardError.BaseStream, Stream.Null, errors, 1048576);
                Task exit = Task.Run(() => child.WaitForExit());
                Task fault = Task.WhenAny(toHost, stderr, fromHost).ContinueWith(async task => { await await task; }, TaskScheduler.Default).Unwrap();
                Task winner = await Task.WhenAny(exit, Task.Delay(900000), fault);
                // A clean input EOF needs a bounded adapter/backend teardown.
                if (winner == fault)
                {
                    try { child.StandardInput.Close(); } catch (IOException) { }
                    winner = await Task.WhenAny(exit, Task.Delay(10000));
                }
                bool forced = winner != exit;
                if (forced && !child.HasExited) child.Kill();
                if (!child.WaitForExit(5000)) throw new IOException("Owned adapter exit unconfirmed.");
                bool transportFailure = false;
                try { await Task.WhenAll(toHost, stderr); }
                catch (IOException) { transportFailure = true; }
                int code = forced || transportFailure ? 2 : child.ExitCode;
                File.WriteAllText(Path.Combine(work, "adapter-child-exit.txt"), child.ExitCode + "\ntransportFailure=" + transportFailure + "\n", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(work, "adapter-exit.txt"), code + "\nforced=" + forced + "\n", new UTF8Encoding(false));
                return code;
            }
        }
    }
}
