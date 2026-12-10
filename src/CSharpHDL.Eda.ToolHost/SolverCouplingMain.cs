using System.Text.Json;
using CSharpHDL.Ams;
using CSharpHDL.Eda;
using CSharpHDL.Protocol;
using CSharpHDL.Traces;
using static CSharpHDL.Eda.ToolHost.SolverCouplingContract;

namespace CSharpHDL.Eda.ToolHost;

internal static class SolverCouplingMain
{
    internal static async Task<int> RunAsync(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            if (args.Length < 3 || args[1] != "--registration") return Refuse("Arguments");
            string operation = args[0]["solver-coupling-".Length..];
            var registration = Registration(args[2]);
            switch (operation)
            {
                case "catalog" when args.Length == 3:
                    return Print(Catalog(registration, cancel.Token));
                case "catalog-indexed" when args.Length == 3:
                    return Print(IndexedCatalog(registration, cancel.Token));
                case "plan" when Has(args, "--request"):
                    return Print(Plan(args[4], registration, cancel.Token).Receipt);
                case "start" when Has(args, "--request", "--expect-plan", "--store"):
                {
                    if (!SolverWorkerBindings.IsSha256(args[6])) return Refuse("SolverPlanIdentity");
                    var plan = Plan(args[4], registration, cancel.Token);
                    if (args[6] != plan.PlanSha256) return Refuse("SolverPlanStale");
                    var result = await new SolverRunStore(args[8], registration, args[6]).StartAsync(plan, cancel.Token);
                    int exit = result.Lifecycle == "Cancelled" ? 130 : result.Verification == "Verified" ? 0 : 42;
                    return Print(Encode(result), exit);
                }
                case "status" or "cancel" when Has(args, "--store", "--plan"):
                {
                    var store = new SolverRunStore(args[4], registration, args[6]);
                    return Print(Encode(operation == "status" ? store.Status() : store.Cancel()));
                }
                case "query" when Has(args, "--store", "--plan", "--request"):
                {
                    var reply = new SolverRunStore(args[4], registration, args[6]).Query(args[8], cancel.Token);
                    return Print(reply, reply.GetProperty("result").GetProperty("status").GetString() == "Succeeded" ? 0 : 42);
                }
                default:
                    return Refuse("Arguments");
            }
        }
        catch (ConnectionContractException e) { return Refuse(e.Code, e.Location); }
        catch (SolverCoupling.CouplingFailure e) { return Refuse(e.Message, "/circuit"); }
        catch (EdaJobException e) { return Refuse(e.Code); }
        catch (TraceContractException e) { return Refuse(e.Code, "/trace"); }
        catch (ProtocolContractException e) { return Refuse(e.Code); }
        catch (OperationCanceledException) { return Refuse("Cancelled", "/", 130); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { return Refuse("SolverRunIO"); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        { return Refuse("SolverRunData"); }
        finally { Console.CancelKeyPress -= handler; }
    }

    private static bool Has(string[] args, params string[] labels)
    {
        if (args.Length != 3 + 2 * labels.Length) return false;
        for (int i = 0; i < labels.Length; ++i)
            if (args[3 + i * 2] != labels[i] || string.IsNullOrWhiteSpace(args[4 + i * 2])) return false;
        return true;
    }

    private static int Print(JsonElement result, int exit = 0)
    {
        Console.WriteLine(CanonicalJson.Canonical(result));
        return exit;
    }

    private static int Refuse(string code, string location = "/", int exit = 42) =>
        Print(Encode(new { schema = "chdl.ams.solver-run.refusal.v1", status = "Refused", code, location }), exit);
}
