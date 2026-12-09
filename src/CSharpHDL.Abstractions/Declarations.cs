using System;

namespace CSharpHDL
{
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class ModuleAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class CombinationalAttribute : Attribute { }

    public enum ClockEdge { Rising, Falling }

    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class ClockedAttribute : Attribute
    {
        public ClockedAttribute(string clock) { Clock = clock; }
        public string Clock { get; }
        public string Domain { get; set; }
        public ClockEdge Edge { get; set; } = ClockEdge.Rising;
        /// <summary>Local input name in the asynchronous register reset profile.</summary>
        public string AsynchronousReset { get; set; }
        public bool ActiveLowReset { get; set; }
    }

    /// <summary>Exact MSB-first binary value written by the owning asynchronous reset process.</summary>
    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class AsyncResetValueAttribute : Attribute
    {
        public AsyncResetValueAttribute(string bits) { Bits = bits; }
        public string Bits { get; }
    }

    /// <summary>MSB-first 01XZ register initialization metadata, never a CLR initializer.</summary>
    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class InitialAttribute : Attribute
    {
        public InitialAttribute(string bits) { Bits = bits; }
        public string Bits { get; }
    }

    /// <summary>Constant positive bit count; the frontend validates this metadata without invoking user code.</summary>
    [AttributeUsage(AttributeTargets.Struct | AttributeTargets.Enum, Inherited = false)]
    public sealed class BitWidthAttribute : Attribute
    {
        public BitWidthAttribute(int bits) { Bits = bits; }
        public int Bits { get; }
    }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class InstanceAttribute : Attribute
    {
        public InstanceAttribute(string name = null) { Name = name; }
        public string Name { get; }
    }

    /// <summary>Connects a child port to a constant parent/sibling field path; no object construction.</summary>
    [AttributeUsage(AttributeTargets.Field, AllowMultiple = true, Inherited = false)]
    public sealed class ConnectAttribute : Attribute
    {
        public ConnectAttribute(string port, string endpoint) { Port = port; Endpoint = endpoint; }
        public string Port { get; }
        public string Endpoint { get; }
    }

    public interface IWidth { }
    [BitWidth(1)] public readonly struct W1 : IWidth { }
    [BitWidth(4)] public readonly struct W4 : IWidth { }
    [BitWidth(8)] public readonly struct W8 : IWidth { }
    [BitWidth(17)] public readonly struct W17 : IWidth { }
    [BitWidth(129)] public readonly struct W129 : IWidth { }

    /// <summary>Marker only. Implementing it does not grant an arbitrary user type hardware semantics.</summary>
    public interface IHardwareValue { }

    /// <summary>Description tokens have no CLR simulation payload or implicit conversions.</summary>
    public readonly struct Logic4 : IHardwareValue
    {
        public static Logic4 operator &(Logic4 left, Logic4 right) => throw new DescriptionOnlyException();
        public static Logic4 operator |(Logic4 left, Logic4 right) => throw new DescriptionOnlyException();
        public static Logic4 operator ^(Logic4 left, Logic4 right) => throw new DescriptionOnlyException();
        public static Logic4 operator ~(Logic4 value) => throw new DescriptionOnlyException();

        public static Logic4 Zero => throw new DescriptionOnlyException();
        public static Logic4 One => throw new DescriptionOnlyException();
        public static Logic4 X => throw new DescriptionOnlyException();
        public static Logic4 Z => throw new DescriptionOnlyException();
    }

    public readonly struct Bits<TWidth> : IHardwareValue where TWidth : struct, IWidth
    {
        public static Bits<TWidth> operator &(Bits<TWidth> left, Bits<TWidth> right) => throw new DescriptionOnlyException();
        public static Bits<TWidth> operator |(Bits<TWidth> left, Bits<TWidth> right) => throw new DescriptionOnlyException();
        public static Bits<TWidth> operator ^(Bits<TWidth> left, Bits<TWidth> right) => throw new DescriptionOnlyException();
        public static Bits<TWidth> operator +(Bits<TWidth> left, Bits<TWidth> right) => throw new DescriptionOnlyException();
        public static Bits<TWidth> operator -(Bits<TWidth> left, Bits<TWidth> right) => throw new DescriptionOnlyException();
        public static Bits<TWidth> operator ~(Bits<TWidth> value) => throw new DescriptionOnlyException();
    }
    public readonly struct SignedBits<TWidth> : IHardwareValue where TWidth : struct, IWidth
    {
        public static SignedBits<TWidth> operator &(SignedBits<TWidth> left, SignedBits<TWidth> right) => throw new DescriptionOnlyException();
        public static SignedBits<TWidth> operator |(SignedBits<TWidth> left, SignedBits<TWidth> right) => throw new DescriptionOnlyException();
        public static SignedBits<TWidth> operator ^(SignedBits<TWidth> left, SignedBits<TWidth> right) => throw new DescriptionOnlyException();
        public static SignedBits<TWidth> operator +(SignedBits<TWidth> left, SignedBits<TWidth> right) => throw new DescriptionOnlyException();
        public static SignedBits<TWidth> operator -(SignedBits<TWidth> left, SignedBits<TWidth> right) => throw new DescriptionOnlyException();
        public static SignedBits<TWidth> operator ~(SignedBits<TWidth> value) => throw new DescriptionOnlyException();
    }

    // Tokens identify declared members through bound symbols, never through object identity.
    public readonly struct Input<T> where T : struct, IHardwareValue { }
    public readonly struct Output<T> where T : struct, IHardwareValue { }
    public readonly struct Signal<T> where T : struct, IHardwareValue { }
    public readonly struct Register<T> where T : struct, IHardwareValue { }
}
