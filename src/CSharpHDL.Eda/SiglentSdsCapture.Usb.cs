using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

[assembly: InternalsVisibleTo("CSharpHDL.Eda.Tests")]

namespace CSharpHDL.Eda;

/// <summary>Real private USB registration; no placeholder network address or wire-supplied executable.</summary>
public sealed record SiglentSdsUsbCaptureOptions(string LibraryPath, string LibrarySha256, string ExpectedIdnRawSha256,
    string InstrumentProfileHash, string SetupHash, long SampleRateHz, int SampleCount,
    decimal UartVoltsPerDivision, decimal UartOffsetVolts, decimal LedVoltsPerDivision, decimal LedOffsetVolts,
    int TimebaseUncertaintyPpm, int VoltageCalibrationLimitMicrovolts, string? ExpectedBandwidthLimitReply = null)
{
    public bool ArtyReference { get; init; }
}

public sealed partial class SiglentSdsCapture
{
    public const string QualifiedUsbLibrarySha256 = "da642cae6b8dcdf40be6126fbf74298899581a4c25783e561cd8ec09df7d7e97";
    // The retained TMPL? body declares the exact field offsets and enum meanings used below.
    // Only its optional SCPI command header is excluded; all template body bytes are pinned.
    public const string QualifiedUsbWaveformTemplateBodySha256 = "0950261499b1df185a65971ee40cf842f2f0427d7352523f2c40944c0d8794d6";
    public SiglentSdsCapture(SiglentSdsUsbCaptureOptions options, Func<EdaDocument, CancellationToken, EdaDocument> validateDeviceAndReceipt)
    {
        ArgumentNullException.ThrowIfNull(options); ArgumentNullException.ThrowIfNull(validateDeviceAndReceipt);
        if (!Path.IsPathFullyQualified(options.LibraryPath) || options.LibrarySha256 != QualifiedUsbLibrarySha256) throw Error("SiglentUsbRegistration");
        var profile = new CaptureProfile(options.ExpectedIdnRawSha256, options.InstrumentProfileHash, options.SetupHash,
            options.SampleRateHz, options.SampleCount, options.UartVoltsPerDivision, options.UartOffsetVolts,
            options.LedVoltsPerDivision, options.LedOffsetVolts, options.TimebaseUncertaintyPpm, options.VoltageCalibrationLimitMicrovolts,
            UsbDescriptorCount: true, ExpectedBandwidthLimitReply: options.ExpectedBandwidthLimitReply,
            ArtyReference: options.ArtyReference);
        ValidateProfile(profile); this.options = profile; this.validateDeviceAndReceipt = validateDeviceAndReceipt;
        connect = (wire, max, token) => ConnectUsb(options, wire, max, token);
    }

    private SiglentSdsCapture(SiglentSdsUsbCaptureOptions registration, Func<EdaDocument, CancellationToken, EdaDocument> validate,
        Func<List<WireRecord>, int, CancellationToken, Task<IScpiSession>> sessionFactory) : this(registration, validate)
    {
        ArgumentNullException.ThrowIfNull(sessionFactory); connect = sessionFactory;
    }
    internal static SiglentSdsCapture CreateUsbCaptureForTests(SiglentSdsUsbCaptureOptions registration,
        Func<EdaDocument, CancellationToken, EdaDocument> validate,
        Func<List<WireRecord>, int, CancellationToken, Task<IScpiSession>> sessionFactory) => new(registration, validate, sessionFactory);

    private static async Task<IScpiSession> ConnectUsb(SiglentSdsUsbCaptureOptions registration, List<WireRecord> wire, int maxBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Never abandon a native open/transfer task and dispose its live handle.
        var port = await Task.Run(() => NativeUsbPort.Open(registration.LibraryPath), CancellationToken.None);
        try { token.ThrowIfCancellationRequested(); return new UsbSession(port, wire, maxBytes); }
        catch { port.Dispose(); throw; }
    }

    internal interface IUsbTmcPort : IDisposable
    {
        byte EndpointIn { get; }
        byte EndpointOut { get; }
        int PacketBytes { get; }
        JsonElement Provenance { get; }
        int Transfer(byte endpoint, byte[] buffer, int length, int timeoutMilliseconds, out int transferred);
    }
    internal static IScpiSession CreateUsbSessionForTests(IUsbTmcPort port, int maxBytes, List<WireRecord>? wire = null) =>
        new UsbSession(port, wire ?? [], maxBytes);

    internal interface IUsbDescriptorSession
    {
        Task VerifyTemplate(CancellationToken token);
        Task<byte[]> Descriptor(int channel, CancellationToken token);
    }
    internal sealed record UsbWaveformDescriptor(int Count, int Source, int IntervalBits, float VerticalGain, float VerticalOffset)
    {
        internal string StableAcquisitionIdentity => FormattableString.Invariant($"BYTE;LOFIRST;WAVEDESC346;Count={Count};Source={Source};IntervalBits={IntervalBits};FirstValid=0;LastValid={Count - 1};FirstPoint=0;Sparsing=1");
    }
    internal static UsbWaveformDescriptor ParseUsbWaveformDescriptor(byte[] wire, int channel, int expectedSamples, long sampleRateHz)
    {
        if (channel is < 1 or > 2 || expectedSamples is < 1 or > 16000000 || sampleRateHz is < 10000000 or > 500000000 || wire.Length > 426)
            throw Error("SiglentUsbDescriptorLimit");
        int hash = Array.IndexOf(wire, (byte)'#');
        if (hash is < 0 or > 64 || hash + 11 + 346 + 1 != wire.Length || wire[hash + 1] != '9' || wire[^1] != 10)
            throw Error("SiglentUsbDescriptorBlock");
        string prefix = Text(wire.AsSpan(0, hash).ToArray());
        if (!new[] { "", "DESC", "DESC,", "DESC ", $"C{channel}:WF DESC,", $"C{channel}:WF DESC " }.Contains(prefix, StringComparer.Ordinal))
            throw Error("SiglentUsbDescriptorChannel");
        if (Text(wire.AsSpan(hash + 2, 9).ToArray()) != "000000346") throw Error("SiglentUsbDescriptorBlock");
        ReadOnlySpan<byte> payload = wire.AsSpan(hash + 11, 346);
        if (!payload[..8].SequenceEqual("WAVEDESC"u8) || BinaryPrimitives.ReadInt16LittleEndian(payload[32..34]) != 0 ||
            BinaryPrimitives.ReadInt16LittleEndian(payload[34..36]) != 1 || BinaryPrimitives.ReadInt32LittleEndian(payload[36..40]) != 346 ||
            BinaryPrimitives.ReadInt16LittleEndian(payload[172..174]) != 8)
            throw Error("SiglentUsbDescriptorFormat");
        int count = BinaryPrimitives.ReadInt32LittleEndian(payload[116..120]);
        int source = BinaryPrimitives.ReadInt16LittleEndian(payload[344..346]);
        int intervalBits = BinaryPrimitives.ReadInt32LittleEndian(payload[176..180]);
        float interval = BitConverter.Int32BitsToSingle(intervalBits);
        if (source != channel - 1) throw Error("SiglentUsbDescriptorChannel");
        if (count != expectedSamples || BinaryPrimitives.ReadInt32LittleEndian(payload[60..64]) != count ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[64..68]) != 0 || BinaryPrimitives.ReadInt32LittleEndian(payload[124..128]) != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[128..132]) != count - 1 || BinaryPrimitives.ReadInt32LittleEndian(payload[132..136]) != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[136..140]) != 1)
            throw Error("SiglentUsbDescriptorCount");
        if (!float.IsFinite(interval) || interval != (float)(1d / sampleRateHz)) throw Error("SiglentUsbDescriptorInterval");
        return new(count, source, intervalBits, BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(payload[156..160])),
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(payload[160..164])));
    }
    private sealed class UsbSession(IUsbTmcPort port, List<WireRecord> wire, int maxBytes) : IScpiSession, IUsbDescriptorSession
    {
        private const int MaximumNativeTransfers = 131072, MaximumEnvelopeReads = 2048, DiagnosticTransfersPerEnd = 16;
        private sealed record TransferEvidence(int Index, string Direction, int Result, int Bytes, string Sha256, byte[]? OriginalSmallFrame);
        private readonly List<TransferEvidence> firstTransfers = [];
        private readonly Queue<TransferEvidence> lastTransfers = new();
        private readonly IncrementalHash transferStream = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private int nextTag = 1, receivedBytes, receivedScpiBytes, sentBytes, transferCount;
        private string? completedTransferStreamHash;
        private bool disposed, templateVerified;
        private byte[]? failedEnvelope;
        public JsonElement? TransportProvenance => JsonSerializer.SerializeToElement(new
        {
            kind = "UsbTmc", native = port.Provenance, transferCount, receivedNativeBytes = receivedBytes, sentNativeBytes = sentBytes,
            transferStreamSha256 = completedTransferStreamHash ?? Convert.ToHexStringLower(transferStream.GetCurrentHash()),
            transferStreamHashBasis = "OrderedEndpointU8_ResultI32LE_CountI32LE_TransferredBytes",
            diagnosticTransfersComplete = transferCount <= DiagnosticTransfersPerEnd * 2,
            omittedDiagnosticTransfers = Math.Max(0, transferCount - DiagnosticTransfersPerEnd * 2),
            diagnosticTransferLimit = DiagnosticTransfersPerEnd * 2,
            transfers = firstTransfers.Concat(lastTransfers), maximumNativeTransfers = MaximumNativeTransfers, maximumReadsPerEnvelope = MaximumEnvelopeReads,
            failedEnvelope, nativeTransferTimeoutMilliseconds = 1000, automaticRetry = false,
            resetIssued = false, configurationSet = false, kernelDriverDetached = false, staleInputDrained = false
        });
        private void RecordTransfer(byte endpoint, byte[] buffer, int count, int result)
        {
            // Every ordered call contributes its framing, status and exact returned/sent bytes.
            // Only a fixed first/last window retains individual diagnostic records.
            Span<byte> prefix = stackalloc byte[9]; prefix[0] = endpoint;
            BinaryPrimitives.WriteInt32LittleEndian(prefix[1..5], result); BinaryPrimitives.WriteInt32LittleEndian(prefix[5..9], count);
            transferStream.AppendData(prefix); transferStream.AppendData(buffer.AsSpan(0, count));
            var evidence = new TransferEvidence(++transferCount, (endpoint & 128) != 0 ? "in" : "out", result, count,
                Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, count))), count <= 128 ? buffer.AsSpan(0, count).ToArray() : null);
            if (firstTransfers.Count < DiagnosticTransfersPerEnd) firstTransfers.Add(evidence);
            else
            {
                if (lastTransfers.Count == DiagnosticTransfersPerEnd) lastTransfers.Dequeue();
                lastTransfers.Enqueue(evidence);
            }
        }
        private byte Tag() { byte value = (byte)nextTag; nextTag = nextTag == 255 ? 1 : nextTag + 1; return value; }
        private static byte[] Header(byte messageId, byte tag, int bytes, bool eom)
        {
            var result = new byte[12]; result[0] = messageId; result[1] = tag; result[2] = (byte)(tag ^ 255);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), checked((uint)bytes)); result[8] = eom ? (byte)1 : (byte)0; return result;
        }
        private async Task<(int Code, int Count)> Transfer(byte endpoint, byte[] buffer, int length, CancellationToken token)
        {
            if (disposed) throw Error("SiglentUsbDisposed"); token.ThrowIfCancellationRequested();
            if (transferCount == MaximumNativeTransfers) throw Error("SiglentUsbWireLimit");
            var result = await Task.Run(() =>
            {
                int code = port.Transfer(endpoint, buffer, length, 1000, out int count); return (Code: code, Count: count);
            }, CancellationToken.None);
            if (result.Count < 0 || result.Count > length) throw Error("SiglentUsbTransferredBound");
            if ((endpoint & 128) != 0) receivedBytes = checked(receivedBytes + result.Count); else sentBytes = checked(sentBytes + result.Count);
            RecordTransfer(endpoint, buffer, result.Count, result.Code);
            if (receivedBytes > (long)maxBytes + 65536 || sentBytes > 65536) throw Error("SiglentUsbWireLimit");
            // The caller preserves any bytes returned with an error before rejecting.
            return result;
        }
        private async Task Write(byte[] bytes, CancellationToken token)
        {
            var result = await Transfer(port.EndpointOut, bytes, bytes.Length, token);
            if (result.Code != 0 || result.Count != bytes.Length) throw Error("SiglentUsbWrite");
            token.ThrowIfCancellationRequested();
        }
        public async Task Send(string command, CancellationToken token)
        {
            byte[] text = Ascii.GetBytes(command + "\n"); if (text.Length is < 1 or > 128 || command.Contains('\n') || command.Contains('\r')) throw Error("SiglentUsbCommand");
            byte tag = Tag(); byte[] packet = new byte[12 + text.Length + ((-text.Length) & 3)];
            Header(1, tag, text.Length, true).CopyTo(packet, 0); text.CopyTo(packet, 12);
            await Write(packet, token); if (!command.Contains('?')) wire.Add(new(command, []));
        }
        private async Task ReadReply(MemoryStream scpi, int cap, CancellationToken token)
        {
            int messages = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int requested = Math.Min(65524, cap - checked((int)scpi.Length));
                if (requested < 1 || ++messages > 256) throw Error("SiglentUsbMessageLimit");
                byte tag = Tag(); await Write(Header(2, tag, requested, false), token);
                using var envelope = new MemoryStream(); int? payloadBytes = null; int emitted = 0, required = 0; bool eom = false;
                var buffer = new byte[65536];
                try
                {
                    for (int read = 0; ; read++)
                    {
                        if (read == MaximumEnvelopeReads) throw Error("SiglentUsbReadCount");
                        int remaining = payloadBytes is null ? requested + 15 : required - checked((int)envelope.Length);
                        int size = Math.Min(65536, checked(((Math.Max(remaining, 1) + port.PacketBytes - 1) / port.PacketBytes) * port.PacketBytes));
                        var result = await Transfer(port.EndpointIn, buffer, size, token);
                        envelope.Write(buffer, 0, result.Count);
                        if (envelope.Length > 65536) throw Error("SiglentUsbEnvelopeLimit");
                        if (payloadBytes is null && envelope.Length >= 12)
                        {
                            byte[] bytes = envelope.GetBuffer(); uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
                            if (bytes[0] != 2 || bytes[1] != tag || bytes[2] != (byte)(tag ^ 255) || bytes[3] != 0 ||
                                length is < 1 || length > requested || bytes[8] > 1 || bytes[9] != 0 || bytes[10] != 0 || bytes[11] != 0)
                                throw Error("SiglentUsbHeader");
                            payloadBytes = (int)length; required = checked(12 + payloadBytes.Value + ((-payloadBytes.Value) & 3)); eom = bytes[8] == 1;
                        }
                        if (payloadBytes is not null)
                        {
                            int available = Math.Min(payloadBytes.Value, Math.Max(0, checked((int)envelope.Length) - 12));
                            if (available > emitted)
                            {
                                receivedScpiBytes = checked(receivedScpiBytes + available - emitted);
                                if (receivedScpiBytes > maxBytes) throw Error("SiglentUsbWireLimit");
                                scpi.Write(envelope.GetBuffer(), 12 + emitted, available - emitted); emitted = available;
                            }
                            if (envelope.Length > required) throw Error("SiglentUsbTrailingReply");
                        }
                        if (result.Code != 0) throw Error("SiglentUsbRead");
                        token.ThrowIfCancellationRequested();
                        // A successful zero-length USB continuation is not the end of this SCPI reply.
                        // Keep the same outstanding request; the existing read/call/deadline caps still apply.
                        if (result.Count == 0) continue;
                        if (payloadBytes is not null && envelope.Length == required)
                        {
                            byte[] bytes = envelope.GetBuffer();
                            for (int n = 12 + payloadBytes.Value; n < required; n++) if (bytes[n] != 0) throw Error("SiglentUsbPadding");
                            break;
                        }
                    }
                }
                catch { failedEnvelope = envelope.ToArray(); throw; }
                if (eom) return;
            }
        }
        public async Task<byte[]> QueryRaw(string command, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(2000); using var raw = new MemoryStream();
            try
            {
                await Send(command, deadline.Token); await ReadReply(raw, 1024, deadline.Token); byte[] reply = raw.ToArray();
                if (reply.Length == 0 || Array.IndexOf(reply, (byte)10) != reply.Length - 1) throw Error("SiglentUsbScpiLine");
                return reply;
            }
            finally { wire.Add(new(command, raw.ToArray())); }
        }
        public async Task<string> Query(string command, CancellationToken token) => Text(await QueryRaw(command, token)).TrimEnd('\r', '\n');
        private async Task<byte[]> BinaryQuery(string command, int cap, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(2000); using var raw = new MemoryStream();
            try { await Send(command, deadline.Token); await ReadReply(raw, cap, deadline.Token); return raw.ToArray(); }
            finally { wire.Add(new(command, raw.ToArray())); }
        }
        public async Task VerifyTemplate(CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); if (templateVerified) return;
            byte[] raw = await BinaryQuery("TMPL?", 32768, token);
            ReadOnlyMemory<byte> body = raw.AsMemory();
            if (raw.AsSpan().StartsWith("TMPL "u8)) body = body[5..];
            else if (raw.AsSpan().StartsWith("TEMPLATE "u8)) body = body[9..];
            if (body.Length != 21008 || Convert.ToHexStringLower(SHA256.HashData(body.Span)) != QualifiedUsbWaveformTemplateBodySha256)
                throw Error("SiglentUsbTemplateChanged");
            templateVerified = true;
        }
        public Task<byte[]> Descriptor(int channel, CancellationToken token)
        {
            if (channel is < 1 or > 2) throw Error("SiglentUsbDescriptorChannel");
            return BinaryQuery($"C{channel}:WF? DESC", 426, token);
        }
        public async Task<byte[]> Waveform(int channel, int expected, CancellationToken token)
        {
            if (channel is < 1 or > 2 || expected is < 1 or > 16000000) throw Error("SiglentWaveformLimit");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(5000); using var raw = new MemoryStream();
            string command = $"C{channel}:WF? DAT2";
            try { await Send(command, deadline.Token); await ReadReply(raw, expected + 80, deadline.Token); byte[] bytes = raw.ToArray(); _ = ParseDat2Block(bytes, channel, expected); return bytes; }
            finally { wire.Add(new(command, raw.ToArray())); }
        }
        public void Dispose()
        {
            if (disposed) return; disposed = true;
            try { port.Dispose(); }
            finally { completedTransferStreamHash = Convert.ToHexStringLower(transferStream.GetHashAndReset()); transferStream.Dispose(); }
        }
    }

    internal static int[] UsbNativeAbiSizesForTests() => NativeUsbPort.AbiSizes();

    private sealed class NativeUsbPort : IUsbTmcPort
    {
        private IntPtr library, context, handle;
        private int claimed = -1;
        private int? releaseCode;
        private bool closed;
        private Api? api;
        public byte EndpointIn { get; private set; }
        public byte EndpointOut { get; private set; }
        public int PacketBytes { get; private set; }
        public JsonElement Provenance => JsonSerializer.SerializeToElement(new
        {
            librarySha256 = QualifiedUsbLibrarySha256, vid = "f4ec", pid = "ee38", interfaceNumber = claimedInterface,
            alternate = 0, bulkIn = EndpointIn, bulkOut = EndpointOut, packetBytes = PacketBytes, releaseCode, closed,
            transportCleanup = "Release claimed alt0 interface; libusb may issue SET_INTERFACE alt0"
        });
        private int claimedInterface;
        internal static int[] AbiSizes() => [Marshal.SizeOf<UsbDevice>(), Marshal.SizeOf<UsbEndpoint>(),
            Marshal.SizeOf<UsbInterfaceDescriptor>(), Marshal.SizeOf<UsbInterface>(), Marshal.SizeOf<UsbConfiguration>()];
        private static void Check(int code, string stage) { if (code != 0) throw Error("SiglentUsb" + stage); }
        internal static NativeUsbPort Open(string path)
        {
            if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) throw Error("SiglentUsbHostUnqualified");
            if (EdaJobFiles.Hash(EdaJobFiles.Read(path, 2097152)) != QualifiedUsbLibrarySha256) throw Error("SiglentUsbLibraryChanged");
            var port = new NativeUsbPort(); IntPtr listing = IntPtr.Zero, configuration = IntPtr.Zero;
            try
            {
                port.library = NativeLibrary.Load(path); port.api = new Api(port.library); var a = port.api;
                int initialization = a.Init(out port.context); if (initialization != 0) port.context = IntPtr.Zero; Check(initialization, "Init");
                long count = a.GetDevices(port.context, out listing).ToInt64(); if (count is < 0 or > 128 || count > 0 && listing == IntPtr.Zero) throw Error("SiglentUsbDiscoveryBound");
                var matches = new List<IntPtr>();
                for (int n = 0; n < count; n++)
                {
                    IntPtr device = Marshal.ReadIntPtr(listing, n * IntPtr.Size); Check(a.Descriptor(device, out var d), "Descriptor");
                    if (d.Vid == 0xf4ec && d.Pid == 0xee38) matches.Add(device);
                }
                if (matches.Count != 1) throw Error("SiglentUsbMissingOrAmbiguousDevice");
                Check(a.Configuration(matches[0], out configuration), "ActiveConfiguration");
                var cfg = Marshal.PtrToStructure<UsbConfiguration>(configuration); if (cfg.Interfaces is < 1 or > 16 || cfg.Interface == IntPtr.Zero) throw Error("SiglentUsbInterfaceBound");
                var interfaces = new List<(int Number, byte In, byte Out, int Packet)>();
                for (int n = 0; n < cfg.Interfaces; n++)
                {
                    var group = Marshal.PtrToStructure<UsbInterface>(IntPtr.Add(cfg.Interface, n * Marshal.SizeOf<UsbInterface>()));
                    if (group.Count is < 1 or > 16 || group.Alternates == IntPtr.Zero) throw Error("SiglentUsbAlternateBound");
                    for (int k = 0; k < group.Count; k++)
                    {
                        var row = Marshal.PtrToStructure<UsbInterfaceDescriptor>(IntPtr.Add(group.Alternates, k * Marshal.SizeOf<UsbInterfaceDescriptor>()));
                        if (row.Class != 0xfe || row.Subclass != 3) continue;
                        if (group.Count != 1 || row.Alternate != 0 || row.Protocol > 1 || row.Endpoints is < 2 or > 3 || row.Endpoint == IntPtr.Zero) throw Error("SiglentUsbUnsupportedInterface");
                        var incoming = new List<UsbEndpoint>(); var outgoing = new List<UsbEndpoint>();
                        for (int e = 0; e < row.Endpoints; e++)
                        {
                            var endpoint = Marshal.PtrToStructure<UsbEndpoint>(IntPtr.Add(row.Endpoint, e * Marshal.SizeOf<UsbEndpoint>()));
                            if ((endpoint.Attributes & 3) != 2) continue;
                            if ((endpoint.Address & 15) == 0 || (endpoint.Address & 0x70) != 0 || endpoint.Packet is not (64 or 512)) throw Error("SiglentUsbBulkEndpoints");
                            ((endpoint.Address & 128) != 0 ? incoming : outgoing).Add(endpoint);
                        }
                        if (incoming.Count != 1 || outgoing.Count != 1) throw Error("SiglentUsbBulkEndpoints");
                        interfaces.Add((row.Number, incoming[0].Address, outgoing[0].Address, incoming[0].Packet));
                    }
                }
                if (interfaces.Count != 1) throw Error("SiglentUsbMissingOrAmbiguousInterface");
                var selected = interfaces[0]; port.claimedInterface = selected.Number; port.EndpointIn = selected.In; port.EndpointOut = selected.Out; port.PacketBytes = selected.Packet;
                Check(a.Open(matches[0], out port.handle), "Open");
                if (a.KernelActive(port.handle, selected.Number) is not (0 or -12)) throw Error("SiglentUsbKernelDriverOrAccess");
                Check(a.Claim(port.handle, selected.Number), "Claim"); port.claimed = selected.Number; return port;
            }
            catch (Exception error)
            {
                if (configuration != IntPtr.Zero) { port.api!.FreeConfiguration(configuration); configuration = IntPtr.Zero; }
                if (listing != IntPtr.Zero) { port.api!.FreeDevices(listing, 1); listing = IntPtr.Zero; }
                port.Dispose(); if (error is EdaJobException) throw; throw Error("SiglentUsbNativeBinding");
            }
            finally
            {
                if (configuration != IntPtr.Zero) port.api!.FreeConfiguration(configuration);
                if (listing != IntPtr.Zero) port.api!.FreeDevices(listing, 1);
            }
        }
        public int Transfer(byte endpoint, byte[] buffer, int length, int timeoutMilliseconds, out int transferred)
        {
            if (closed || handle == IntPtr.Zero || api is null || length < 1 || length > buffer.Length || timeoutMilliseconds is < 1 or > 1000) throw Error("SiglentUsbNativeState");
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try { return api.Bulk(handle, endpoint, pin.AddrOfPinnedObject(), length, out transferred, checked((uint)timeoutMilliseconds)); }
            finally { pin.Free(); }
        }
        public void Dispose()
        {
            if (closed) return; closed = true;
            try
            {
                if (claimed >= 0) { releaseCode = api!.Release(handle, claimed); claimed = -1; }
            }
            finally
            {
                if (handle != IntPtr.Zero) { api!.Close(handle); handle = IntPtr.Zero; }
                if (context != IntPtr.Zero) { api!.Exit(context); context = IntPtr.Zero; }
                if (library != IntPtr.Zero) { NativeLibrary.Free(library); library = IntPtr.Zero; }
            }
            if (releaseCode is not (null or 0)) throw Error("SiglentUsbRelease");
        }
        [StructLayout(LayoutKind.Sequential)] internal struct UsbDevice
        { public byte Length, Type; public ushort Usb; public byte Class, Subclass, Protocol, Packet0; public ushort Vid, Pid, Version; public byte Manufacturer, Product, Serial, Configurations; }
        [StructLayout(LayoutKind.Sequential)] internal struct UsbEndpoint
        { public byte Length, Type, Address, Attributes; public ushort Packet; public byte Interval, Refresh, Sync; public IntPtr Extra; public int ExtraLength; }
        [StructLayout(LayoutKind.Sequential)] internal struct UsbInterfaceDescriptor
        { public byte Length, Type, Number, Alternate, Endpoints, Class, Subclass, Protocol, Name; public IntPtr Endpoint, Extra; public int ExtraLength; }
        [StructLayout(LayoutKind.Sequential)] internal struct UsbInterface { public IntPtr Alternates; public int Count; }
        [StructLayout(LayoutKind.Sequential)] internal struct UsbConfiguration
        { public byte Length, Type; public ushort Total; public byte Interfaces, Value, Name, Attributes, Power; public IntPtr Interface, Extra; public int ExtraLength; }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int InitFn(out IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ContextFn(IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr DevicesFn(IntPtr context, out IntPtr list);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FreeDevicesFn(IntPtr list, int unref);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int DescriptorFn(IntPtr device, out UsbDevice descriptor);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ConfigurationFn(IntPtr device, out IntPtr configuration);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int OpenFn(IntPtr device, out IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int InterfaceFn(IntPtr handle, int number);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int BulkFn(IntPtr handle, byte endpoint, IntPtr data, int length, out int transferred, uint timeout);
        private sealed class Api
        {
            internal readonly InitFn Init; internal readonly ContextFn Exit, Close, FreeConfiguration;
            internal readonly DevicesFn GetDevices; internal readonly FreeDevicesFn FreeDevices; internal readonly DescriptorFn Descriptor;
            internal readonly ConfigurationFn Configuration; internal readonly OpenFn Open; internal readonly InterfaceFn KernelActive, Claim, Release; internal readonly BulkFn Bulk;
            internal Api(IntPtr library)
            {
                T F<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
                Init = F<InitFn>("libusb_init"); Exit = F<ContextFn>("libusb_exit"); GetDevices = F<DevicesFn>("libusb_get_device_list");
                FreeDevices = F<FreeDevicesFn>("libusb_free_device_list"); Descriptor = F<DescriptorFn>("libusb_get_device_descriptor");
                Configuration = F<ConfigurationFn>("libusb_get_active_config_descriptor"); FreeConfiguration = F<ContextFn>("libusb_free_config_descriptor");
                Open = F<OpenFn>("libusb_open"); Close = F<ContextFn>("libusb_close"); KernelActive = F<InterfaceFn>("libusb_kernel_driver_active");
                Claim = F<InterfaceFn>("libusb_claim_interface"); Release = F<InterfaceFn>("libusb_release_interface"); Bulk = F<BulkFn>("libusb_bulk_transfer");
            }
        }
    }
}
