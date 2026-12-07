using System;

namespace CSharpHDL
{
    /// <summary>Declaration marker; memory depth is bound from source metadata, never a CLR getter.</summary>
    public interface IMemoryDepth { }

    [AttributeUsage(AttributeTargets.Struct, Inherited = false)]
    public sealed class MemoryDepthAttribute : Attribute
    {
        public MemoryDepthAttribute(int length) { Length = length; }
        public int Length { get; }
    }

    // These empty handles identify memory declarations, not hardware values or host arrays.
    public readonly struct Ram<W, D> where W : struct, IWidth where D : struct, IMemoryDepth { }
    public readonly struct Rom<W, D> where W : struct, IWidth where D : struct, IMemoryDepth { }

    /// <summary>Trusted marker for max(1,ceil(log2(D))); the frontend supplies its width.</summary>
    public readonly struct DepthAddress<D> : IWidth where D : struct, IMemoryDepth { }

    /// <summary>Trusted marker for max(1,ceil(log2(D+1))); the frontend supplies its width.</summary>
    public readonly struct DepthCount<D> : IWidth where D : struct, IMemoryDepth { }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class InitialZeroAttribute : Attribute { }

    /// <summary>Address-ascending, MSB-first 01XZ word metadata; no host image loading.</summary>
    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class MemoryImageAttribute : Attribute
    {
        public MemoryImageAttribute(params string[] words) { Words = words; }
        public string[] Words { get; }
    }

    public enum MemoryCollisionMode { ReadFirst = 0, WriteFirst = 1, NoChange = 2 }

    [AttributeUsage(AttributeTargets.Field, Inherited = false)]
    public sealed class MemoryPortsAttribute : Attribute
    {
        public MemoryPortsAttribute(string clock, string reset, string readEnable, string readAddress, string readQ)
        { Clock = clock; Reset = reset; ReadEnable = readEnable; ReadAddress = readAddress; ReadQ = readQ; }
        public string Clock { get; }
        public string Reset { get; }
        public string ReadEnable { get; }
        public string ReadAddress { get; }
        public string ReadQ { get; }
        public string WriteEnable { get; set; }
        public string WriteAddress { get; set; }
        public string WriteData { get; set; }
        // The frontend requires explicit named presence for RAM and absence for ROM.
        public MemoryCollisionMode Collision { get; set; }
    }

    /// <summary>Binds ordinary FIFO declarations and streams; it creates no queue behavior.</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class FifoContractAttribute : Attribute
    {
        public FifoContractAttribute(string memory, string inputStream, string outputStream)
        { Memory = memory; InputStream = inputStream; OutputStream = outputStream; }
        public string Memory { get; }
        public string InputStream { get; }
        public string OutputStream { get; }
        public string Flush { get; set; }
        public string Abort { get; set; }
    }
}
