using System;
using System.Collections.Generic;
using System.Linq;

namespace CSharpHDL.Model
{
    public sealed class AsyncRegisterValue
    {
        public AsyncRegisterValue(string registerId, string bits, IrSource source)
        {
            RegisterId = registerId ?? throw new ArgumentNullException(nameof(registerId));
            Bits = bits ?? throw new ArgumentNullException(nameof(bits));
            Source = source ?? throw new ArgumentNullException(nameof(source));
        }

        public string RegisterId { get; }
        public string Bits { get; }
        public IrSource Source { get; }
    }

    public sealed class AsyncResetProcess
    {
        public AsyncResetProcess(string processId, string domain, string clockId, IrSource source,
            string resetId = null, bool activeLow = false, IEnumerable<AsyncRegisterValue> values = null)
        {
            ProcessId = processId ?? throw new ArgumentNullException(nameof(processId));
            Domain = domain ?? throw new ArgumentNullException(nameof(domain));
            ClockId = clockId ?? throw new ArgumentNullException(nameof(clockId));
            Source = source ?? throw new ArgumentNullException(nameof(source));
            ResetId = resetId;
            ActiveLow = activeLow;
            Values = IrCollections.Copy(values);
        }

        public string Id => IrIdentity.Element("async-reset-process", ProcessId, Domain + "|" + ClockId + "|" +
            ResetId + "|" + (ActiveLow ? "low" : "high") + "|" +
            string.Join("|", Values.OrderBy(v => v.RegisterId, StringComparer.Ordinal).Select(v => v.RegisterId + ":" + v.Bits)));
        public string ProcessId { get; }
        public string Domain { get; }
        public string ClockId { get; }
        public string ResetId { get; }
        public bool ActiveLow { get; }
        public IrSource Source { get; }
        public IReadOnlyList<AsyncRegisterValue> Values { get; }
    }

    public sealed class AsyncResetMetadata
    {
        public const string Version = "async-reset-catalog-v1";

        public AsyncResetMetadata(IEnumerable<AsyncResetProcess> processes)
        {
            Processes = IrCollections.Copy(processes);
        }

        public IReadOnlyList<AsyncResetProcess> Processes { get; }

        internal static string ModelId(string root, string declaration, AsyncResetMetadata metadata, IEnumerable<IrConnection> connections) =>
            IrIdentity.Element("model", root, declaration + "|" + IrProfile.AsyncRegisterReset.Id + "|" +
                string.Join("|", (metadata?.Processes ?? Array.Empty<AsyncResetProcess>())
                    .OrderBy(p => p.ProcessId, StringComparer.Ordinal).Select(p => p.Id)) + "|" +
                string.Join("|", connections.OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => c.From + ":" + c.To)));
    }
}
