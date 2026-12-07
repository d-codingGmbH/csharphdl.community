using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CSharpHDL
{
    /// <summary>One owned host operation, including its contract reads and requested transaction.</summary>
    public interface IRegisterOperation : IRegisterTransport, IDisposable { }

    /// <summary>Optional provider ownership for a complete checked register operation.</summary>
    public interface IRegisterOperationTransport
    {
        IRegisterOperation BeginOperation();
    }

    /// <summary>Fail-fast host coordination shared by all accessors using the same transport object.</summary>
    public static class RegisterTransportOperations
    {
        // ConditionalWeakTable uses reference identity and does not retain an
        // otherwise unreachable transport. No thread identity crosses awaits.
        private static readonly ConditionalWeakTable<IRegisterTransport, Gate> Gates = new ConditionalWeakTable<IRegisterTransport, Gate>();
        private sealed class Gate { internal int Busy; }
        private static Gate CreateGate(IRegisterTransport transport) => new Gate();

        public static IRegisterOperation Enter(IRegisterTransport transport)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            var gate = Gates.GetValue(transport, CreateGate);
            if (Interlocked.CompareExchange(ref gate.Busy, 1, 0) != 0) throw new InvalidOperationException("RegisterOperationBusy");
            IRegisterOperation owned = null;
            try
            {
                var provider = transport as IRegisterOperationTransport;
                if (provider != null)
                {
                    owned = provider.BeginOperation();
                    if (owned == null) throw new InvalidOperationException("RegisterOperationUnavailable");
                }
                return new Operation(owned ?? transport, owned, gate);
            }
            catch
            {
                try { owned?.Dispose(); }
                finally { Volatile.Write(ref gate.Busy, 0); }
                throw;
            }
        }

        private sealed class Operation : IRegisterOperation
        {
            private readonly IRegisterTransport target;
            private readonly IRegisterOperation owned;
            private readonly Gate gate;
            private readonly object sync = new object();
            private bool disposed, active;
            internal Operation(IRegisterTransport target, IRegisterOperation owned, Gate gate)
            { this.target = target; this.owned = owned; this.gate = gate; }

            public Task<RegisterResponse> TransactAsync(RegisterRequest request, CancellationToken token = default(CancellationToken))
            {
                lock (sync)
                {
                    if (disposed) throw new ObjectDisposedException(nameof(IRegisterOperation));
                    if (active) throw new InvalidOperationException("RegisterOperationBusy");
                    token.ThrowIfCancellationRequested(); active = true;
                }
                return TransactCoreAsync(request, token);
            }
            private async Task<RegisterResponse> TransactCoreAsync(RegisterRequest request, CancellationToken token)
            {
                try { return await target.TransactAsync(request, token).ConfigureAwait(false); }
                finally { lock (sync) active = false; }
            }
            public void Dispose()
            {
                lock (sync)
                {
                    if (disposed) return;
                    if (active) throw new InvalidOperationException("RegisterOperationBusy");
                    disposed = true;
                }
                try { owned?.Dispose(); }
                finally { Volatile.Write(ref gate.Busy, 0); }
            }
        }
    }
}
