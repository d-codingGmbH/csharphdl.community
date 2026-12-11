using System;
using System.Collections.Generic;

namespace CSharpHDL.Model
{
    /// <summary>Explicit source-bound domain facts. Metadata never performs a reset.</summary>
    public sealed class MultiClockDomain : IrElement
    {
        public MultiClockDomain(string instance, string key, IrSource source, string clockId,
            string resetRequestId, string effectiveResetId, IEnumerable<string> releaseRegisters, string id = null)
            : base("clock-domain", instance, key, source, id)
        { ClockId = clockId; ResetRequestId = resetRequestId; EffectiveResetId = effectiveResetId; ReleaseRegisters = IrCollections.Copy(releaseRegisters); }
        public string ClockId { get; }
        public string ResetRequestId { get; }
        public string EffectiveResetId { get; }
        public IReadOnlyList<string> ReleaseRegisters { get; }
    }
    public sealed class ClockedProcessDomain
    {
        public ClockedProcessDomain(string processId, string domainId) { ProcessId = processId; DomainId = domainId; }
        public string ProcessId { get; }
        public string DomainId { get; }
    }
    public sealed class MultiClockMetadata
    {
        public const int MaximumResolvedRoots = 16;
        public const int MaximumResolvedInstances = 1024;
        public const int MaximumResolvedDomains = 512;
        public const int MaximumResolvedProcessBindings = 4096;
        public const int MaximumResolvedSourceFiles = 512;
        public const int MaximumResolvedSourceCharacters = 16 * 1024 * 1024;
        public const string Version = "chdl.native.domains.v1";
        public MultiClockMetadata(IEnumerable<MultiClockDomain> domains = null, IEnumerable<ClockedProcessDomain> processDomains = null)
        { Domains = IrCollections.Copy(domains); ProcessDomains = IrCollections.Copy(processDomains); }
        public IReadOnlyList<MultiClockDomain> Domains { get; }
        public IReadOnlyList<ClockedProcessDomain> ProcessDomains { get; }
    }
}
