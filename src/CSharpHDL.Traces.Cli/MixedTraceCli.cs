using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;
using CSharpHDL.Traces.Mixed;

internal static class MixedTraceCli
{
    internal static int Run(string[] args)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            if (args is ["mixed-capabilities"])
                return Print(MixedTraceWire.Capabilities());
            if (args.Length != 7 || args[0] is not ("mixed-publish" or "mixed-invoke") ||
                args[1] != "--traces" || args[3] != "--context" || args[5] != (args[0] == "mixed-publish" ? "--artifact" : "--request"))
                return Refuse("CliArguments", TraceOperationResult.InvalidRequest);
            string context = Path.GetFullPath(args[4]);
            var store = new MixedTraceStore(Path.GetFullPath(args[2]), () => MixedTraceWire.ParseOrigin(Read(context, 4096)));
            string input = Path.GetFullPath(args[6]);
            if (args[0] == "mixed-publish")
                return Print(MixedTraceWire.Encode(store.Publish(Read(input, MixedTraceWire.MaximumArtifactBytes), stop.Token)));
            var reply = new MixedTraceQuery(store).Invoke(Read(input, MixedTraceWire.MaximumRequestBytes), stop.Token);
            return Print(reply, reply.GetProperty("status").GetString() == "Succeeded" ? 0 : 42);
        }
        catch (TraceContractException error) { return Refuse(error.Code, error.Outcome); }
        catch (OperationCanceledException) { return Refuse("Canceled", TraceOperationResult.Canceled, 130); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { return Refuse("LocalInput", TraceOperationResult.Unavailable); }
        finally { Console.CancelKeyPress -= handler; }
    }

    private static byte[] Read(string path, int cap)
    {
        TraceFileBoundary.RejectLinks(path);
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 || stream.Length > cap)
            throw new TraceContractException("ResourceLimit", "Input exceeds its bounded envelope.", TraceOperationResult.ResourceLimit);
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new TraceContractException("Stale", "Input changed during its read.", TraceOperationResult.Stale);
        return bytes;
    }

    private static int Print(JsonElement reply, int status = 0)
    {
        Console.WriteLine(CanonicalJson.Canonical(reply));
        return status;
    }

    private static int Refuse(string code, TraceOperationResult status, int exit = 42) => Print(MixedTraceWire.Encode(new
    {
        schema = "chdl.trace.mixed.diagnostic.v1", status = status.ToString(), code, completeSelection = false
    }), exit);
}
