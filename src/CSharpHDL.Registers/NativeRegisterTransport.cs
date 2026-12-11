using CSharpHDL.Model;
using CSharpHDL.Runtime;

namespace CSharpHDL.Registers;

public enum NativeRegisterStage { Startup, RequestAccepted, ResponseObserved, ResponseHeld, ResponseAccepted, ResetObserved, IdleCycle, Interrupted, Disposed }
public enum NativeRegisterTransportState { Ready, Interrupted, Disposed }

public sealed class NativeRegisterTransportOptions
{
    public const int MaximumTransactions=1_000_000;

    public NativeRegisterTransportOptions(int maxEdgesPerTransaction = 64, int maxTransactions = 4096, int responseStallEdges = 0)
    {
        if (maxEdgesPerTransaction is < 2 or > 64)
            throw new ArgumentOutOfRangeException(nameof(maxEdgesPerTransaction));
        if (maxTransactions is < 1 or > MaximumTransactions)
            throw new ArgumentOutOfRangeException(nameof(maxTransactions));
        if (responseStallEdges < 0 || responseStallEdges > maxEdgesPerTransaction - 2)
            throw new ArgumentOutOfRangeException(nameof(responseStallEdges), "Response stalls must fit the selected edge bound.");
        MaxEdgesPerTransaction = maxEdgesPerTransaction; MaxTransactions = maxTransactions; ResponseStallEdges = responseStallEdges;
    }
    public int MaxEdgesPerTransaction { get; }
    public int MaxTransactions { get; }
    public int ResponseStallEdges { get; }
}

public sealed class NativeRegisterSnapshot
{
    internal NativeRegisterSnapshot(string contextIdentity, NativeRegisterTransportState state, NativeRegisterStage stage, RuntimeTime time,
        int transactions, int accepted, int completed, int edges, RegisterRequest? request, bool requestAccepted, bool responseObserved,
        IReadOnlyList<RuntimeObservation> episode, string? failure, RuntimeDiagnostic? nativeFailure)
    { ContextIdentity = contextIdentity; State = state; Stage = stage; Time = time; TransactionsStarted = transactions; AcceptedRequests = accepted;
        CompletedResponses = completed; RisingEdges = edges; LastRequest = request; RequestAccepted = requestAccepted; ResponseObserved = responseObserved;
        LatestEpisode = episode; FailureCode = failure; NativeFailure = nativeFailure; }
    public string ContextIdentity { get; }
    public NativeRegisterTransportState State { get; }
    public NativeRegisterStage Stage { get; }
    public RuntimeTime Time { get; }
    public int TransactionsStarted { get; }
    public int AcceptedRequests { get; }
    public int CompletedResponses { get; }
    public int RisingEdges { get; }
    public RegisterRequest? LastRequest { get; }
    public bool RequestAccepted { get; }
    public bool ResponseObserved { get; }
    /// <summary>The latest complete native episode; terminal partial frames are never relabeled complete.</summary>
    public IReadOnlyList<RuntimeObservation> LatestEpisode { get; }
    public string? FailureCode { get; }
    public RuntimeDiagnostic? NativeFailure { get; }
}
public sealed class NativeRegisterProgress
{
    internal NativeRegisterProgress(RegisterRequest request, NativeRegisterSnapshot snapshot) { Request = request; Snapshot = snapshot; }
    public RegisterRequest Request { get; }
    public NativeRegisterSnapshot Snapshot { get; }
    public NativeRegisterStage Stage => Snapshot.Stage;
    public RuntimeTime Time => Snapshot.Time;
    public bool RequestAccepted => Snapshot.RequestAccepted;
    public bool ResponseObserved => Snapshot.ResponseObserved;
}
public sealed class NativeRegisterTransportException : InvalidOperationException
{
    internal NativeRegisterTransportException(string code, string message, NativeRegisterSnapshot snapshot, bool accepted, bool observed, RuntimeDiagnostic? nativeFailure = null)
        : base(message) { Code = code; Snapshot = snapshot; RequestAccepted = accepted; ResponseObserved = observed; NativeFailure = nativeFailure; }
    public string Code { get; }
    public NativeRegisterSnapshot Snapshot { get; }
    public bool RequestAccepted { get; }
    public bool ResponseObserved { get; }
    public RuntimeDiagnostic? NativeFailure { get; }
}
public sealed class NativeRegisterCanceledException : OperationCanceledException
{
    internal NativeRegisterCanceledException(NativeRegisterSnapshot snapshot, bool accepted, bool observed, CancellationToken token)
        : base(accepted ? "Request accepted; completion is unavailable. No retry or rollback is implied." : "Register exchange canceled before completed acceptance.", token)
    { Snapshot = snapshot; RequestAccepted = accepted; ResponseObserved = observed; }
    public string Code => RequestAccepted ? "AcceptedCompletionUnavailable" : "CanceledBeforeAcceptance";
    public NativeRegisterSnapshot Snapshot { get; }
    public bool RequestAccepted { get; }
    public bool ResponseObserved { get; }
}

/// <summary>Host adapter over an exclusively owned native session, never a software register bank.</summary>
public sealed class NativeRegisterTransport : IRegisterAddressTransport, IRegisterOperationTransport, IDisposable
{
    public const string ReservedEventPrefix = "chdl-register/";
    private readonly RuntimeSession session;
    private readonly Action<NativeRegisterProgress>? progress;
    private readonly HashSet<string> reservedTargets;
    private int gate, exchangeBusy, state, transactions, acceptedCount, completedCount, edges, scheduled;
    private long eventSequence;
    private bool accepted, observed;
    private RegisterRequest? lastRequest;
    private IReadOnlyList<RuntimeObservation> episode = Array.Empty<RuntimeObservation>();
    private NativeRegisterSnapshot snapshot = null!;
    private Operation? activeOperation;
    private string? failure;
    private RuntimeDiagnostic? nativeFailure;
    public NativeRegisterContext Context { get; }
    public int AddressBits => Context.Bank.AddressBits;
    public NativeRegisterTransportOptions Options { get; }
    private NativeRegisterTransport(NativeRegisterContext context, RuntimeSession session, NativeRegisterTransportOptions options, Action<NativeRegisterProgress>? progress)
    {
        Context = context; this.session = session; Options = options; this.progress = progress;
        reservedTargets = new HashSet<string>(new[] { context.ClockId, context.RequestValidId, context.RequestWriteId, context.AddressId, context.WriteDataId, context.WriteStrobesId, context.ResponseReadyId }, StringComparer.Ordinal);
    }
    public static NativeRegisterTransport Create(NativeRegisterContext context, IReadOnlyDictionary<string, RuntimeValue>? seeds = null,
        NativeRegisterTransportOptions? options = null, Action<NativeRegisterProgress>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(context); token.ThrowIfCancellationRequested(); options ??= new();
        var initial = new Dictionary<string, RuntimeValue>(StringComparer.Ordinal); long bits = 0;
        foreach (var pair in seeds ?? new Dictionary<string, RuntimeValue>())
        {
            token.ThrowIfCancellationRequested();
            if (initial.Count >= context.Model.Limits.MaxModelElements || pair.Value is null || pair.Value.Type.Width > context.Model.Limits.MaxQueuedBits - bits)
                throw new RuntimeException(RuntimeFailure.ResourceLimit, "Register input seeds exceed their finite count/bit envelope.");
            if (!context.Model.Bindings.TryGetValue(pair.Key, out var binding) || binding.OwnerKind != RuntimeOwnerKind.ExternalInput || !binding.Storage.Type.Equals(pair.Value.Type) || !initial.TryAdd(pair.Key, pair.Value))
                throw new RuntimeException(RuntimeFailure.InvalidValue, "Register seeds require distinct actual external inputs of exact type.");
            bits += pair.Value.Type.Width;
        }
        void Seed(string id, uint number)
        {
            var value = Value(context, id, number, token);
            if (initial.TryGetValue(id, out var provided) && !provided.Equals(value)) throw new RuntimeException(RuntimeFailure.InvalidValue, "Caller seed conflicts with the transport's explicit startup bus state.");
            initial[id] = value;
        }
        Seed(context.ClockId, 0); Seed(context.ResetId, 0); Seed(context.RequestValidId, 0); Seed(context.RequestWriteId, 0);
        Seed(context.AddressId, 0); Seed(context.WriteDataId, 0); Seed(context.WriteStrobesId, 0); Seed(context.ResponseReadyId, 1);
        RuntimeSession? owned = null;
        try
        {
            owned = new ReferenceSession(context.Model, [], initial, token, null, rollingEventPrefix: ReservedEventPrefix);
            var transport = new NativeRegisterTransport(context, owned, options, progress);
            transport.episode = owned.Start(token);
            transport.Publish(NativeRegisterStage.Startup);
            progress?.Invoke(new NativeRegisterProgress(default, transport.snapshot)); token.ThrowIfCancellationRequested();
            return transport;
        }
        catch { owned?.Dispose(); throw; }
    }
    private static RuntimeValue Value(NativeRegisterContext context, string id, uint number, CancellationToken token)
    {
        var type = context.Model.Bindings[id].Storage.Type;
        return new RuntimeValue(type, Convert.ToString(number, 2).PadLeft(type.Width, '0'), context.Model.Limits, token);
    }
    public NativeRegisterSnapshot ReadState() => Volatile.Read(ref snapshot);
    private NativeRegisterTransportException Protocol(string message, bool current = false)
        => new("RegisterProtocolViolation", message, ReadState(), current && accepted, current && observed);
    private void Ready()
    { if ((NativeRegisterTransportState)Volatile.Read(ref state) != NativeRegisterTransportState.Ready) throw Protocol("Register transport is terminal; no retry or reuse is allowed."); }
    private void Enter()
    {
        if (Interlocked.CompareExchange(ref gate, 1, 0) != 0) throw Protocol("Concurrent/reentrant register operations are not allowed.");
        try { Ready(); } catch { Volatile.Write(ref gate, 0); throw; }
    }
    private void Exit() => Volatile.Write(ref gate, 0);
    public IRegisterOperation BeginOperation()
    {
        if (Interlocked.CompareExchange(ref gate, 2, 0) != 0) throw Protocol("Concurrent/reentrant checked register operations are not allowed.");
        try { Ready(); var operation = new Operation(this); activeOperation = operation; return operation; }
        catch { Volatile.Write(ref gate, 0); throw; }
    }
    private sealed class Operation : IRegisterOperation
    {
        private readonly NativeRegisterTransport owner;
        private readonly object sync = new();
        private bool disposed;
        internal Operation(NativeRegisterTransport owner) => this.owner = owner;
        public async Task<RegisterResponse> TransactAsync(RegisterRequest request, CancellationToken token = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            lock (sync)
            {
                if (disposed || !ReferenceEquals(owner.activeOperation, this) || Volatile.Read(ref owner.gate) != 2) throw owner.Protocol("Register operation lease is absent, foreign or closed.");
                if (token.IsCancellationRequested) throw new NativeRegisterCanceledException(owner.ReadState(), false, false, token);
                owner.Ready();
                if (Interlocked.CompareExchange(ref owner.exchangeBusy, 1, 0) != 0) throw owner.Protocol("A register exchange cannot be reentered within its operation lease.");
            }
            try { return owner.Transact(request, token); }
            finally { lock (sync) Volatile.Write(ref owner.exchangeBusy, 0); }
        }
        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                if (!ReferenceEquals(owner.activeOperation, this) || Volatile.Read(ref owner.gate) != 2 || Volatile.Read(ref owner.exchangeBusy) != 0)
                    throw owner.Protocol("A running or foreign operation lease cannot be disposed.");
                disposed = true; owner.activeOperation = null; Volatile.Write(ref owner.gate, 0);
            }
        }
    }
    public async Task<RegisterResponse> TransactAsync(RegisterRequest request, CancellationToken token = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        if (token.IsCancellationRequested) throw new NativeRegisterCanceledException(ReadState(), false, false, token);
        Enter();
        try { return Transact(request, token); }
        finally { Exit(); }
    }
    private void Publish(NativeRegisterStage stage)
        => Volatile.Write(ref snapshot, new NativeRegisterSnapshot(Context.Identity, (NativeRegisterTransportState)Volatile.Read(ref state), stage,
            session.CurrentTime, transactions, acceptedCount, completedCount, edges, lastRequest, accepted, observed, episode, failure, nativeFailure));
    private void Progress(NativeRegisterStage stage, RegisterRequest request, CancellationToken token, bool final = false)
    {
        Publish(stage); progress?.Invoke(new NativeRegisterProgress(request, ReadState()));
        if (!final) token.ThrowIfCancellationRequested();
    }
    private void Retire(string code, RuntimeDiagnostic? diagnostic = null)
    { failure = code; nativeFailure = diagnostic; Volatile.Write(ref state, (int)NativeRegisterTransportState.Interrupted); Publish(NativeRegisterStage.Interrupted); }
    private RuntimeTime NextTime()
    {
        if (session.CurrentTime.Femtoseconds == UInt128.MaxValue) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Register virtual time exceeds UInt128.");
        return new RuntimeTime(session.CurrentTime.Femtoseconds + 1);
    }
    private void Drive(CancellationToken token, params (string Id, uint Value)[] values)
    {
        token.ThrowIfCancellationRequested();
        var time = NextTime(); var events = new List<RuntimeInputEvent>(values.Length);
        foreach (var value in values)
        {
            token.ThrowIfCancellationRequested();
            var id = ReservedEventPrefix + (++eventSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
            events.Add(new RuntimeInputEvent(id, time, value.Id, Value(Context, value.Id, value.Value, token)));
        }
        session.ScheduleFuture(events, token);
        var completed = session.Advance(token);
        if (completed.Count == 0 || completed.Any(o => !o.IsComplete) || completed[^1].Phase != RuntimePhase.Settled || session.State != RuntimeSessionState.Ready || session.CurrentTime != time)
            throw Protocol("Native execution did not return the complete requested phase boundary.", true);
        episode = completed;
    }
    private RuntimeObservation Frame(RuntimePhase phase) => episode.Last(o => o.Phase == phase);
    private RuntimeValue Sample(RuntimeObservation observation, string id) => observation.Samples.Single(s => s.Storage.Id == id).Value;
    private bool Bit(RuntimeObservation frame, string id)
    {
        var text = Sample(frame, id).Bits;
        if (text is not ("0" or "1")) throw Protocol("A sampled register handshake/reset control is nonbinary.", true);
        return text == "1";
    }
    private uint Word(RuntimeObservation frame, string id)
    {
        uint result = 0;
        foreach (char c in Sample(frame, id).Bits)
        { if (c is not ('0' or '1')) throw Protocol("The register reply contains unknown data; it was not coerced to UInt32.", true); result = (result << 1) | (uint)(c - '0'); }
        return result;
    }
    private void Rise(RegisterRequest request, CancellationToken token, ref int localEdges)
    {
        if (localEdges >= Options.MaxEdgesPerTransaction) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Register exchange exhausted its selected edge bound.");
        Drive(token, (Context.ClockId, 1)); localEdges++; edges++;
        if (Bit(Frame(RuntimePhase.PreCommit), Context.ResetId))
        {
            Progress(NativeRegisterStage.ResetObserved, request, token);
            throw Protocol("A completed synchronous reset canceled the register exchange.", true);
        }
    }
    private RegisterResponse Transact(RegisterRequest request, CancellationToken token)
    {
        if (request.ByteAddress >= (1 << AddressBits))
            throw new ArgumentOutOfRangeException(nameof(request), "The byte address exceeds the selected bank's address width.");
        int localEdges = 0; RegisterResponse? reply = null;
        try
        {
            accepted = false; observed = false; lastRequest = request;
            token.ThrowIfCancellationRequested();
            if (transactions >= Options.MaxTransactions) throw new RuntimeException(RuntimeFailure.ResourceLimit, "Register transaction-count budget exhausted.");
            transactions++;
            Drive(token, (Context.ClockId, 0), (Context.RequestValidId, 1), (Context.RequestWriteId, request.Write ? 1U : 0),
                (Context.AddressId, request.ByteAddress), (Context.WriteDataId, request.WriteData), (Context.WriteStrobesId, request.WriteStrobes), (Context.ResponseReadyId, 1));
            while (!accepted)
            {
                Rise(request, token, ref localEdges);
                var before = Frame(RuntimePhase.PreCommit);
                if (Bit(before, Context.RequestValidId) && Bit(before, Context.RequestReadyId))
                { accepted = true; acceptedCount++; Progress(NativeRegisterStage.RequestAccepted, request, token); }
                else { Publish(NativeRegisterStage.IdleCycle); Drive(token, (Context.ClockId, 0)); }
            }
            void Observe(RuntimeObservation frame)
            {
                // Reset masks combinational valid immediately, but its state
                // effect/domain failure belongs to a completed rising edge.
                // Unknown reset between edges must not invent a reply sample.
                if (Sample(frame, Context.ResetId).Bits != "0") return;
                if (!Bit(frame, Context.ResponseValidId))
                {
                    if (observed) throw Protocol("Register response withdrew before acceptance.", true);
                    return;
                }
                var value = new RegisterResponse(Word(frame, Context.ReadDataId), Bit(frame, Context.ErrorId));
                if (reply.HasValue && (reply.Value.ReadData != value.ReadData || reply.Value.Error != value.Error)) throw Protocol("Register response changed while it was held.", true);
                reply = value;
                if (!observed) { observed = true; Progress(NativeRegisterStage.ResponseObserved, request, token); }
            }
            Observe(Frame(RuntimePhase.Settled));
            // An explicit high-clock withdrawal phase makes the subsequent
            // low/rising response boundary observable at4/5 from startup.
            Drive(token, (Context.RequestValidId, 0), (Context.ResponseReadyId, Options.ResponseStallEdges == 0 ? 1U : 0));
            Observe(Frame(RuntimePhase.Settled));
            int held = 0;
            while (true)
            {
                Drive(token, (Context.ClockId, 0), (Context.ResponseReadyId, held >= Options.ResponseStallEdges ? 1U : 0));
                Observe(Frame(RuntimePhase.Settled));
                Rise(request, token, ref localEdges);
                var before = Frame(RuntimePhase.PreCommit); Observe(before);
                bool valid = Bit(before, Context.ResponseValidId), ready = Bit(before, Context.ResponseReadyId);
                if (valid && ready)
                {
                    if (!reply.HasValue) throw Protocol("Accepted response has no complete binary payload.", true);
                    completedCount++; Progress(NativeRegisterStage.ResponseAccepted, request, token, true); return reply.Value;
                }
                if (valid) { held++; Progress(NativeRegisterStage.ResponseHeld, request, token); }
                Observe(Frame(RuntimePhase.Settled));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { Retire(accepted ? "AcceptedCompletionUnavailable" : "CanceledBeforeAcceptance"); throw new NativeRegisterCanceledException(ReadState(), accepted, observed, token); }
        catch (RuntimeException error)
        {
            if (error.Failure == RuntimeFailure.Canceled && token.IsCancellationRequested)
            { Retire(accepted ? "AcceptedCompletionUnavailable" : "CanceledBeforeAcceptance", error.Diagnostic); throw new NativeRegisterCanceledException(ReadState(), accepted, observed, token); }
            Retire(error.Diagnostic.Code, error.Diagnostic);
            throw new NativeRegisterTransportException(error.Diagnostic.Code, error.Message, ReadState(), accepted, observed, error.Diagnostic);
        }
        catch (NativeRegisterTransportException error)
        { Retire(error.Code); throw new NativeRegisterTransportException(error.Code, error.Message, ReadState(), accepted, observed, error.NativeFailure); }
        catch (Exception)
        { Retire("RegisterProtocolViolation"); throw new NativeRegisterTransportException("RegisterProtocolViolation", "Host progress or native register exchange failed; no retry is permitted.", ReadState(), accepted, observed); }
    }
    public void ScheduleInputs(IEnumerable<RuntimeInputEvent> events, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(events); token.ThrowIfCancellationRequested(); Enter();
        try
        {
            var bounded = new List<RuntimeInputEvent>(); long bits = 0;
            foreach (var input in events)
            {
                token.ThrowIfCancellationRequested();
                if (bounded.Count >= Context.Model.Limits.MaxEvents - scheduled || input is null || input.Value.Type.Width > Context.Model.Limits.MaxQueuedBits - bits)
                    throw new RuntimeException(RuntimeFailure.ResourceLimit, "Scheduled host input collection exceeds its finite event/bit budget.");
                if (input.Id.StartsWith(ReservedEventPrefix, StringComparison.Ordinal) || !Context.Model.Bindings.TryGetValue(input.TargetId, out var binding) ||
                    binding.OwnerKind != RuntimeOwnerKind.ExternalInput || reservedTargets.Contains(binding.CanonicalId))
                    throw Protocol("Scheduled host inputs cannot target transport-owned controls or event identities.");
                bits += input.Value.Type.Width; bounded.Add(input);
            }
            session.ScheduleFuture(bounded, token); scheduled += bounded.Count;
        }
        catch (RuntimeException error) when (session.State is RuntimeSessionState.Failed or RuntimeSessionState.Canceled)
        { Retire(error.Diagnostic.Code, error.Diagnostic); throw new NativeRegisterTransportException(error.Diagnostic.Code, error.Message, ReadState(), false, false, error.Diagnostic); }
        finally { Exit(); }
    }
    public void AdvanceCycles(int count, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (count < 0 || count > Options.MaxEdgesPerTransaction) throw new ArgumentOutOfRangeException(nameof(count));
        Enter();
        try
        {
            for (int i = 0; i < count; i++)
            {
                Drive(token, (Context.ClockId, 0), (Context.RequestValidId, 0), (Context.ResponseReadyId, 1));
                Drive(token, (Context.ClockId, 1)); edges++;
                Progress(Bit(Frame(RuntimePhase.PreCommit), Context.ResetId) ? NativeRegisterStage.ResetObserved : NativeRegisterStage.IdleCycle, lastRequest ?? default, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { Retire("CanceledBeforeAcceptance"); throw new NativeRegisterCanceledException(ReadState(), false, false, token); }
        catch (RuntimeException error)
        { Retire(error.Diagnostic.Code, error.Diagnostic); throw new NativeRegisterTransportException(error.Diagnostic.Code, error.Message, ReadState(), false, false, error.Diagnostic); }
        finally { Exit(); }
    }
    public void Dispose()
    {
        if ((NativeRegisterTransportState)Volatile.Read(ref state) == NativeRegisterTransportState.Disposed) return;
        if (Interlocked.CompareExchange(ref gate, 1, 0) != 0) throw Protocol("A running or leased transport cannot be disposed.");
        try { session.Dispose(); episode = Array.Empty<RuntimeObservation>(); Volatile.Write(ref state, (int)NativeRegisterTransportState.Disposed); Publish(NativeRegisterStage.Disposed); }
        finally { Exit(); }
    }
}
