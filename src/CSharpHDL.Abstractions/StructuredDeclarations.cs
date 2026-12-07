using System;

namespace CSharpHDL
{
    public readonly struct EnumBits<E> : IHardwareValue where E : struct, Enum { }

    [AttributeUsage(AttributeTargets.Struct, Inherited = false)]
    public sealed class BundleAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class HardwareArrayAttribute : Attribute
    {
        public HardwareArrayAttribute(int length) { Length = length; }
        public int Length { get; }
    }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class RepeatAttribute : Attribute
    {
        public RepeatAttribute(int start, int count, int step, string blockLabel = null)
        { Start = start; Count = count; Step = step; BlockLabel = blockLabel; }
        public int Start { get; }
        public int Count { get; }
        public int Step { get; }
        public string BlockLabel { get; }
    }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class SelectAttribute : Attribute
    {
        public SelectAttribute(bool condition, string branchLabel) { Condition = condition; BranchLabel = branchLabel; }
        public bool Condition { get; }
        public string BranchLabel { get; }
    }

    public enum StreamDirection { Source, Sink }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class StreamAttribute : Attribute
    {
        public StreamAttribute(string name, string data, string valid, string ready, StreamDirection direction)
        { Name = name; Data = data; Valid = valid; Ready = ready; Direction = direction; }
        public string Name { get; }
        public string Data { get; }
        public string Valid { get; }
        public string Ready { get; }
        public StreamDirection Direction { get; }
        public string Clock { get; set; }
        public string Reset { get; set; }
        public string Enable { get; set; }
        public string Stall { get; set; }
        public string Abort { get; set; }
        public int Capacity { get; set; }
        public int LatencyCycles { get; set; }
        public int InitiationInterval { get; set; } = 1;
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class HardwareLatencyAttribute : Attribute
    {
        public HardwareLatencyAttribute(int cycles, int initiationInterval = 1)
        { Cycles = cycles; InitiationInterval = initiationInterval; }
        public int Cycles { get; }
        public int InitiationInterval { get; }
        public string Clock { get; set; }
        public string Reset { get; set; }
        public string Enable { get; set; }
        public string Stall { get; set; }
        public string Abort { get; set; }
        public int Capacity { get; set; }
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class HardwareResourceAttribute : Attribute
    {
        public HardwareResourceAttribute(string kind, int maximum) { Kind = kind; Maximum = maximum; }
        public string Kind { get; }
        public int Maximum { get; }
    }
}
