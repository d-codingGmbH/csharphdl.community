using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CSharpHDL.Protocol;
using CSharpHDL.Model;
using CSharpHDL.Runtime;
using CSharpHDL.Traces;
using CSharpHDL.ManagedKernels;

namespace CSharpHDL.Runner.Native;

/// <summary>Explicit in-process native execution and owned, current-buffer trace operations.</summary>
public sealed partial class NativeLocalRunner
{
    private readonly INativeCurrentModel host;
    private readonly KernelExecutionSelection executionSelection;
    private readonly string ownerId = Guid.NewGuid().ToString("D");
    private readonly object storeGate = new();
    private readonly Dictionary<string, OwnedRun> runs = new(StringComparer.Ordinal);
    private long storeBytes;
    private int inFlight;

    public NativeLocalRunner(INativeCurrentModel host) : this(host, new KernelExecutionSelection()) { }

    public NativeLocalRunner(INativeCurrentModel host, KernelExecutionSelection executionSelection)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.executionSelection = executionSelection ?? throw new ArgumentNullException(nameof(executionSelection));
    }

    public NativeRunPlan Prepare(CancellationToken cancellationToken = default)
    {
        if(Interlocked.CompareExchange(ref inFlight,1,0)!=0)throw Error("OperationBusy","One local operation is already in flight.",TraceOperationResult.ResourceLimit);
        try
        {
            using var budget=new ConsumerBudget(cancellationToken);
            var plan=NativeWire.Prepare(ReadCurrent(budget),budget.Token);budget.Check();return plan;
        }
        finally{Volatile.Write(ref inFlight,0);}
    }

    public NativeReply Execute(string requestJson, CancellationToken cancellationToken = default)
    {
        // This local prototype admits one operation at a time, including queries,
        // navigation and cleanup; no serialized request can create parallel runs.
        if (Interlocked.CompareExchange(ref inFlight, 1, 0) != 0)
            return Failure("run", TraceOperationResult.ResourceLimit, "OperationBusy", "One local operation is already in flight.", null, null, null);
        try { return ExecuteCore(requestJson, cancellationToken); }
        finally { Volatile.Write(ref inFlight, 0); }
    }

    private NativeReply ExecuteCore(string requestJson, CancellationToken cancellationToken)
    {
        string operation = "run";
        string? context = null, receiptId = null, runId = null;
        using var budget = new ConsumerBudget(cancellationToken);
        try
        {
            budget.Check();
            var request = NativeWire.Parse(requestJson, budget.Token);
            if (request.Schema is not ("chdl.runner.request.v4" or "chdl.trace.request.v4"))
                throw Error("UnsupportedRequest", "Only explicit M17 v4 operation requests execute here.", TraceOperationResult.Unsupported);
            var data = request.Data;
            operation = Text(data, "operation"); context = Text(data, "contextIdentity");
            if (data.TryGetProperty("receipt", out var receipt))
            { receiptId = Text(receipt, "receiptId"); runId = Text(receipt, "runId"); }
            return operation switch
            {
                "run" => Run(data, budget),
                "fixedClock" => FixedClock(data,budget),
                "query" => Query(data, budget),
                "navigate" => Navigate(data, budget),
                "cleanup" => Cleanup(data, budget),
                _ => throw Error("UnsupportedOperation", "Unsupported local M17 operation.", TraceOperationResult.Unsupported)
            };
        }
        catch (NativeContractException error) { return Failure(operation, error.Outcome, error.Code, error.Message, context, receiptId, runId); }
        catch (TraceContractException error) { return Failure(operation, error.Outcome, error.Code, error.Message, context, receiptId, runId); }
        catch (ProtocolContractException error) { return Failure(operation, TraceOperationResult.InvalidRequest, error.Code, error.Message, context, receiptId, runId); }
        catch (OperationCanceledException)
        { return Failure(operation, cancellationToken.IsCancellationRequested ? TraceOperationResult.Canceled : TraceOperationResult.ResourceLimit,
            cancellationToken.IsCancellationRequested ? "Canceled" : "Deadline", "Local operation stopped before a successful response.", context, receiptId, runId); }
        catch (RuntimeException error)
        {
            var outcome = error.Failure switch
            {
                RuntimeFailure.Canceled => cancellationToken.IsCancellationRequested ? TraceOperationResult.Canceled : TraceOperationResult.ResourceLimit,
                RuntimeFailure.ResourceLimit => TraceOperationResult.ResourceLimit,
                _ when error.Diagnostic.Code.Contains("Stale", StringComparison.Ordinal) => TraceOperationResult.Stale,
                _ => TraceOperationResult.InvalidRequest
            };
            return Failure(operation, outcome, error.Diagnostic.Code, "Current native admission or execution rejected the operation.", context, receiptId, runId);
        }
        catch (Exception)
        { return Failure(operation, TraceOperationResult.Unavailable, "LocalOperationFailed", "The trusted local operation could not publish a validated response.", context, receiptId, runId); }
    }

    private NativeModelSnapshot ReadCurrent(ConsumerBudget budget)
    {
        budget.Check();
        try{return host.Read(budget.Token);}
        catch(InvalidIrException error)
        {
            var code=error.Findings.Any(f=>f.Code=="ResourceLimit")?"ResourceLimit":error.Findings.FirstOrDefault()?.Code??"StaleSource";
            throw Error(code,"Trusted current-source revalidation rejected the operation.",code=="ResourceLimit"?TraceOperationResult.ResourceLimit:code.Contains("Stale",StringComparison.Ordinal)?TraceOperationResult.Stale:TraceOperationResult.InvalidRequest);
        }
    }
    private NativeRunPlan Current(string expectedContext, ConsumerBudget budget)
    {
        budget.Check();
        var current = NativeWire.Prepare(ReadCurrent(budget), budget.Token);
        budget.Check();
        if (current.ContextIdentity != expectedContext)
            throw Error("StaleContext", "The independently current model, configuration or source catalog differs.", TraceOperationResult.Stale);
        return current;
    }

    private void Recheck(NativeRunPlan admitted, ConsumerBudget budget)
    {
        var current = Current(admitted.ContextIdentity, budget);
        var a = admitted.Snapshot; var b = current.Snapshot;
        if (a.Generation != b.Generation || a.Descriptor.Name != b.Descriptor.Name ||
            a.Descriptor.FrontendVersion != b.Descriptor.FrontendVersion || a.Descriptor.ContentHash != b.Descriptor.ContentHash ||
            a.Descriptor.CanonicalIr != b.Descriptor.CanonicalIr || a.SourceProducerFingerprint!=b.SourceProducerFingerprint || admitted.Map.Identity != current.Map.Identity ||
            a.Sources.Count != b.Sources.Count || a.Sources.Any(p => !b.Sources.TryGetValue(p.Key, out var file) ||
                p.Value.Hash != file.Hash || p.Value.Utf16Length != file.Utf16Length))
            throw Error("StaleContext", "The current descriptor or buffers changed during the operation.", TraceOperationResult.Stale);
    }

    private sealed record OwnedRun(NativeDocument Result, NativeDocument Map, NativeDocument Archive, NativeDocument Receipt, NativeBackendEvidence BackendEvidence,
        long Bytes, DateTimeOffset Expires, long PublishedTimestamp);

    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in runs.ToArray())
            if (now >= pair.Value.Expires || Stopwatch.GetElapsedTime(pair.Value.PublishedTimestamp) >= TimeSpan.FromHours(24))
            { storeBytes -= pair.Value.Bytes; runs.Remove(pair.Key); }
    }

    private void CheckCapacity()
    {
        lock (storeGate)
        {
            Prune();
            if (runs.Count >= NativeConsumerLimits.RetainedRuns)
                throw Error("StoreLimit", "The finite owned-run store is full; explicitly clean up an owned receipt.", TraceOperationResult.ResourceLimit);
        }
    }

    private OwnedRun Owned(JsonElement request, ConsumerBudget budget)
    {
        // ExecuteCore admits this whole parent through the public raw parser
        // first (at most64KiB), so this private receipt copy is bounded.
        budget.Check(); var received = NativeWire.Parse(request.GetProperty("receipt").GetRawText(), budget.Token);
        if (Text(received.Data, "ownerId") != ownerId)
            throw Error("ForeignReceipt", "This local runner did not mint the supplied receipt.", TraceOperationResult.ForeignContext);
        if (Text(received.Data, "contextIdentity") != Text(request, "contextIdentity"))
            throw Error("ForeignContext", "The receipt belongs to a different requested context.", TraceOperationResult.ForeignContext);
        lock (storeGate)
        {
            Prune();
            if (!runs.TryGetValue(Text(received.Data, "receiptId"), out var entry))
                throw Error("ReceiptNotFound", "The owned receipt is absent, expired or released.", TraceOperationResult.NotFound);
            if (received.Identity != entry.Receipt.Identity ||
                Text(received.Data, "resultIdentity") != entry.Result.Identity || Text(received.Data, "mapIdentity") != entry.Map.Identity ||
                Text(received.Data, "archiveIdentity") != entry.Archive.Identity)
                throw Error("ReceiptClosure", "The supplied receipt differs from the complete owned artifact closure.", TraceOperationResult.IntegrityMismatch);
            return entry;
        }
    }

    private NativeReply Cleanup(JsonElement request, ConsumerBudget budget)
    {
        var entry = Owned(request, budget); budget.Check();
        lock (storeGate)
        {
            if (!runs.Remove(Text(entry.Receipt.Data, "receiptId")))
                throw Error("ReceiptNotFound", "The owned receipt has already been released.", TraceOperationResult.NotFound);
            storeBytes -= entry.Bytes;
        }
        return new(Response("cleanup", TraceOperationResult.Succeeded, null, null,
            Text(request, "contextIdentity"), Text(entry.Receipt.Data, "receiptId"), Text(entry.Receipt.Data, "runId"), released: true));
    }

    private static NativeReply Failure(string operation, TraceOperationResult outcome, string code, string message,
        string? context, string? receiptId, string? runId) => new(Response(operation, outcome, code, message, context, receiptId, runId));

    private static NativeDocument Response(string operation, TraceOperationResult outcome, string? code, string? message,
        string? context, string? receiptId, string? runId, object? signals = null, object? records = null,
        object? coverage = null, object? capture = null, bool? released = null)
        => NativeWire.Create(new { schema = "chdl.trace.response.v4", operation, operationResult = outcome.ToString(), code, message,
            contextIdentity = context, receiptId, runId, signals = signals ?? Array.Empty<object>(), records = records ?? Array.Empty<object>(), coverage, capture, released });

    private static string Text(JsonElement data, string name) => data.GetProperty(name).GetString()!;
    private static int Bytes(NativeDocument document) => Encoding.UTF8.GetByteCount(document.Json);
    private static NativeContractException Error(string code, string message, TraceOperationResult outcome = TraceOperationResult.InvalidRequest) => new(code, message, outcome);

    private sealed class ConsumerBudget : IDisposable
    {
        private readonly CancellationToken caller;
        private readonly CancellationTokenSource deadline;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private long work;
        internal ConsumerBudget(CancellationToken caller)
        { this.caller = caller; deadline = CancellationTokenSource.CreateLinkedTokenSource(caller); deadline.CancelAfter(NativeConsumerLimits.OperationMilliseconds); }
        internal CancellationToken Token => deadline.Token;
        internal void Check(long charge = 0)
        {
            caller.ThrowIfCancellationRequested();
            if (clock.ElapsedMilliseconds >= NativeConsumerLimits.OperationMilliseconds || deadline.IsCancellationRequested)
                throw Error("Deadline", "The finite local operation deadline expired.", TraceOperationResult.ResourceLimit);
            if (charge < 0 || charge > NativeConsumerLimits.Work - work)
                throw Error("WorkLimit", "The finite local operation work budget was exhausted.", TraceOperationResult.ResourceLimit);
            work += charge;
        }
        public void Dispose() => deadline.Dispose();
    }
}
