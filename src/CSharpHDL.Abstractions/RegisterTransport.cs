using System;
using System.Threading;
using System.Threading.Tasks;

namespace CSharpHDL
{
    /// <summary>One binary byte-addressed register request; invalid accesses remain representable bus transactions.</summary>
    public readonly struct RegisterRequest
    {
        public RegisterRequest(byte address, bool write, uint writeData, byte writeStrobes)
            : this((ushort)address, write, writeData, writeStrobes) { }

        public RegisterRequest(ushort address, bool write, uint writeData, byte writeStrobes)
        {
            if (writeStrobes > 15) throw new ArgumentOutOfRangeException(nameof(writeStrobes), "Register write strobes must fit four byte lanes.");
            ByteAddress = address; Write = write; WriteData = writeData; WriteStrobes = writeStrobes;
        }
        public byte Address => checked((byte)ByteAddress);
        public ushort ByteAddress { get; }
        public bool Write { get; }
        public uint WriteData { get; }
        public byte WriteStrobes { get; }
    }

    /// <summary>A binary register response; a transport must report unknown read values as failures before constructing it.</summary>
    public readonly struct RegisterResponse
    {
        public RegisterResponse(uint readData, bool error)
        { ReadData = readData; Error = error; }
        public uint ReadData { get; }
        public bool Error { get; }
    }

    /// <summary>Host transport boundary. Implementations define actual handshakes and report interruption without automatic retries.</summary>
    public interface IRegisterTransport
    {
        Task<RegisterResponse> TransactAsync(RegisterRequest request, CancellationToken token = default(CancellationToken));
    }

    /// <summary>A transport that declares the full byte-address width it delivers to the selected bank.</summary>
    public interface IRegisterAddressTransport : IRegisterTransport
    {
        int AddressBits { get; }
    }
}
