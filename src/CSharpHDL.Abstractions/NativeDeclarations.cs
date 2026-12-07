using System;

namespace CSharpHDL
{
    /// <summary>Empty source-bound register declaration handle; it carries no hardware or CLR value.</summary>
    public readonly struct RegisterWord<W> where W : struct, IWidth { }

    public enum RegisterAccess
    {
        ReadOnly = 0,
        ReadWrite = 1,
        WriteOneToClear = 2,
        FifoData = 3
    }

    /// <summary>Binds an ordinary partial module's register bus through source metadata.</summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class RegisterBankAttribute : Attribute
    {
        public RegisterBankAttribute(string profile, string clock, string reset)
        { Profile = profile; Clock = clock; Reset = reset; }
        public string Profile { get; }
        public string Clock { get; }
        public string Reset { get; }
        public string RequestValid { get; set; }
        public string RequestReady { get; set; }
        public string RequestWrite { get; set; }
        public string Address { get; set; }
        public string WriteData { get; set; }
        public string WriteStrobes { get; set; }
        public string ResponseValid { get; set; }
        public string ResponseReady { get; set; }
        public string ReadData { get; set; }
        public string Error { get; set; }
    }

    /// <summary>Declares one register word; generation binds constants and endpoint symbols without executing user code.</summary>
    [AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
    public sealed class RegisterWordAttribute : Attribute
    {
        public RegisterWordAttribute(int byteOffset, RegisterAccess access)
        { ByteOffset = byteOffset; Access = access; }
        public int ByteOffset { get; }
        public RegisterAccess Access { get; }
        public uint Reset { get; set; }
        public uint WriteMask { get; set; } = uint.MaxValue;
        public uint Maximum { get; set; } = uint.MaxValue;
        public string Value { get; set; }
        public string HardwareSet { get; set; }
        public string ReadData { get; set; }
        public string ReadValid { get; set; }
        public string ReadPop { get; set; }
        public string WriteReady { get; set; }
        public string WritePush { get; set; }
        public string WriteData { get; set; }
    }
}
