using System;

namespace CSharpHDL
{
    /// <summary>Source metadata only; reset behavior remains explicit hardware expressions.</summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class ClockDomainAttribute : Attribute
    {
        public ClockDomainAttribute(string key, string clock, string resetRequest, string effectiveReset,
            int releaseStages, params string[] releaseRegisters)
        { Key = key; Clock = clock; ResetRequest = resetRequest; EffectiveReset = effectiveReset; ReleaseStages = releaseStages; ReleaseRegisters = releaseRegisters; }
        public string Key { get; }
        public string Clock { get; }
        public string ResetRequest { get; }
        public string EffectiveReset { get; }
        public int ReleaseStages { get; }
        public string[] ReleaseRegisters { get; }
    }
}
