using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSharpHDL.Protocol;

namespace CSharpHDL.Eda;

public sealed record SiglentSdsCaptureOptions(string Host, string ExpectedIdnRawSha256, string InstrumentProfileHash,
    string SetupHash, long SampleRateHz, int SampleCount, decimal UartVoltsPerDivision, decimal UartOffsetVolts,
    decimal LedVoltsPerDivision, decimal LedOffsetVolts, int TimebaseUncertaintyPpm, int VoltageCalibrationLimitMicrovolts);
public sealed record SiglentSdsInspection(string Code, byte[] RawResponses, bool Ready);

/// <summary>Explicit single-acquisition adapter. Construction is passive; private endpoint/IDN data remain local.</summary>
public sealed partial class SiglentSdsCapture : IEdaHardwareMeasurementAdapter
{
    private readonly CaptureProfile options;
    private readonly Func<List<WireRecord>, int, CancellationToken, Task<IScpiSession>> connect;
    private readonly Func<EdaDocument, CancellationToken, EdaDocument> validateDeviceAndReceipt;
    private static readonly Encoding Ascii = Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    public SiglentSdsCapture(SiglentSdsCaptureOptions options, Func<EdaDocument, CancellationToken, EdaDocument> validateDeviceAndReceipt)
    {
        ArgumentNullException.ThrowIfNull(options); ArgumentNullException.ThrowIfNull(validateDeviceAndReceipt);
        if (!IPAddress.TryParse(options.Host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            throw Error("SiglentRegistration");
        var profile = new CaptureProfile(options.ExpectedIdnRawSha256, options.InstrumentProfileHash, options.SetupHash,
            options.SampleRateHz, options.SampleCount, options.UartVoltsPerDivision, options.UartOffsetVolts,
            options.LedVoltsPerDivision, options.LedOffsetVolts, options.TimebaseUncertaintyPpm, options.VoltageCalibrationLimitMicrovolts);
        ValidateProfile(profile);
        byte[] host = ip.GetAddressBytes();
        if (!(host[0] is 10 or 127 || host[0] == 172 && host[1] is >= 16 and <= 31 || host[0] == 192 && host[1] == 168 || host[0] == 169 && host[1] == 254)) throw Error("SiglentPrivateEndpoint");
        this.options = profile; connect = (wire, max, token) => ConnectTcp(ip, wire, max, token);
        this.validateDeviceAndReceipt = validateDeviceAndReceipt;
    }

    private sealed record CaptureProfile(string ExpectedIdnRawSha256, string InstrumentProfileHash, string SetupHash,
        long SampleRateHz, int SampleCount, decimal UartVoltsPerDivision, decimal UartOffsetVolts,
        decimal LedVoltsPerDivision, decimal LedOffsetVolts, int TimebaseUncertaintyPpm, int VoltageCalibrationLimitMicrovolts,
        bool UsbDescriptorCount = false, string? ExpectedBandwidthLimitReply = null, bool ArtyReference = false)
    {
        internal int CaptureMilliseconds => ArtyReference ? 14 : 28;
        internal decimal SecondsPerDivision => ArtyReference ? 0.001m : 0.002m;
    }

    private static void ValidateProfile(CaptureProfile options)
    {
        if (options.SampleRateHz is < 10000000 or > 500000000 || options.SampleCount is < 1 or > 16000000 ||
            1000000000000L % options.SampleRateHz != 0 ||
            (long)options.SampleCount * 1000 != options.SampleRateHz * options.CaptureMilliseconds ||
            options.ArtyReference && (options.SampleRateHz != 50000000 || options.SampleCount != 700000) ||
            options.TimebaseUncertaintyPpm is < 1 or > 1000 || options.VoltageCalibrationLimitMicrovolts is < 0 or > 250000 ||
            options.UartVoltsPerDivision is < 0.1m or > 5m || options.LedVoltsPerDivision is < 0.1m or > 5m ||
            Math.Abs(options.UartOffsetVolts) > 4 || Math.Abs(options.LedOffsetVolts) > 4 ||
            options.ExpectedBandwidthLimitReply is { } bandwidth && !ValidBandwidthReply(bandwidth) ||
            new[] { options.ExpectedIdnRawSha256, options.InstrumentProfileHash, options.SetupHash }.Any(h => !Regex.IsMatch(h, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant)))
            throw Error("SiglentRegistration");
    }

    private static bool ValidBandwidthReply(string value)
    {
        if (value.Length is < 1 or > 128 || value.Any(c => c is < ' ' or > '~')) return false;
        string body = value.StartsWith("BANDWIDTH_LIMIT ", StringComparison.Ordinal) ? value[16..]
            : value.StartsWith("BWL ", StringComparison.Ordinal) ? value[4..] : value;
        string[] fields = body.Split(',', StringSplitOptions.TrimEntries);
        if (fields.Length is < 4 or > 8 || fields.Length % 2 != 0) return false;
        var channels = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < fields.Length; i += 2)
            if (fields[i] is not ("C1" or "C2" or "C3" or "C4") || !channels.Add(fields[i]) || fields[i + 1] is not ("ON" or "OFF")) return false;
        return channels.Contains("C1") && channels.Contains("C2");
    }

    public EdaDocument Revalidate(EdaDocument request, CancellationToken token)
    {
        ValidateRequest(request);
        var fresh = validateDeviceAndReceipt(request, token);
        EdaHardwareWire.ValidateSelection(request, fresh);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(10000);
        using var session = Connect(new List<WireRecord>(), 131072, timeout.Token).GetAwaiter().GetResult();
        _ = ReadSettings(session, timeout.Token, inspectTransferOnly: options.UsbDescriptorCount, requireFreshDescriptors: false).GetAwaiter().GetResult();
        return fresh;
    }

    /// <summary>Bounded identity/settings admission with retained private diagnostics. It never starts or stops an acquisition,
    /// clears acquisition events, sets WFSU, programs or resets the DUT. CHDR OFF selects reply formatting only.</summary>
    public async Task<SiglentSdsInspection> InspectAsync(CancellationToken token = default)
    {
        var wire = new List<WireRecord>(); var sessions = new List<IScpiSession>();
        string code = "InspectionCompleted"; bool ready = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(10000);
        try
        {
            using var session = await Connect(wire, 32768, deadline.Token, sessions);
            _ = await ReadSettings(session, deadline.Token, inspectTransferOnly: options.UsbDescriptorCount, requireFreshDescriptors: false);
            ready = true;
        }
        catch (Exception error) when (error is EdaJobException or IOException or SocketException or OperationCanceledException or FormatException or OverflowException)
        {
            code = error is OperationCanceledException ? "Cancelled" : error is EdaJobException job ? job.Code : "SiglentTransportOrReport";
            ready = false;
        }
        // Sessions have been disposed before their bounded transport provenance is serialized, including on failure.
        var provenance = sessions.Select(x => x.TransportProvenance).Where(x => x.HasValue).Select(x => x!.Value).ToArray();
        byte[] raw = provenance.Length == 0
            ? JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.eda.siglent-inspection.v1", kind = "ActualHardware", complete = true, responses = wire })
            : JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.eda.siglent-inspection.v1", kind = "ActualHardware", complete = true, responses = wire, transport = provenance });
        if (raw.Length > 131072)
        {
            code = "SiglentInspectionOutputLimit"; ready = false;
            raw = JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.eda.siglent-inspection.v1", kind = "ActualHardware", complete = false,
                omittedDiagnosticBytes = raw.Length, omittedDiagnosticSha256 = EdaJobFiles.Hash(raw) });
        }
        return new(code, raw, ready);
    }

    public async Task<EdaHardwareMeasurementExecution> CaptureAsync(EdaDocument request, string actionDirectory, CancellationToken token)
    {
        ValidateRequest(request); // The durable executor owns the lease, permission and start journal.
        var fresh = validateDeviceAndReceipt(request, token); EdaHardwareWire.ValidateSelection(request, fresh);
        var limits = request.Data.GetProperty("limits");
        return await CaptureOnce(S(request.Data.GetProperty("measurement"), "expectedBehaviorHash"),
            limits.GetProperty("maxOutputBytes").GetInt32(), limits.GetProperty("terminateMs").GetInt32(),
            programReceiptHash: null, token);
    }

    /// <summary>Passive hash for the selected Arty capture and already completed program receipt.</summary>
    public string ArtyCaptureIdentity(string programReceiptHash)
    {
        if (!options.ArtyReference || !Regex.IsMatch(programReceiptHash, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant))
            throw Error("SiglentRequestContext");
        return CanonicalJson.Hash(CanonicalJson.Parse(JsonSerializer.Serialize(new
        {
            schema = "chdl.eda.arty-siglent-capture.v1",
            programReceiptHash,
            board = VivadoReferencePlan.BoardHash,
            profile = options
        })));
    }

    /// <summary>Single capture for a caller-authenticated current Arty programming receipt.</summary>
    public async Task<EdaHardwareMeasurementExecution> CaptureArtyReferenceAsync(string programReceiptHash,
        EdaHardwareAuthorization permission, CancellationToken token = default)
    {
        if (permission.RequestHash != ArtyCaptureIdentity(programReceiptHash) ||
            !Guid.TryParseExact(permission.PermissionId, "D", out Guid approval) || approval == Guid.Empty ||
            permission.ExpiresUnixMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            throw Error("HardwarePermission");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(120000);
        return await CaptureOnce(VivadoReferencePlan.BoardHash, 16777216, 5000, programReceiptHash, deadline.Token);
    }

    private async Task<EdaHardwareMeasurementExecution> CaptureOnce(string expectedBehaviorHash, int outputLimit,
        int terminateMs, string? programReceiptHash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var wire = new List<WireRecord>(); var sessions = new List<IScpiSession>(); bool acquired = false, stopped = false; string code = "SiglentCaptureFailed";
        byte[] samples = []; Dictionary<string, string>? settings = null;
        try
        {
            using var session = await Connect(wire, checked(options.SampleCount * 2 + 131072), token, sessions);
            settings = await ReadSettings(session, token, configureTransfer: options.UsbDescriptorCount, requireFreshDescriptors: false);
            await session.Send("TRMD STOP", token);
            if (await session.Query("TRMD?", token) != "STOP") throw Error("SiglentStopUnconfirmed");
            _ = ParseScalar(await session.Query("INR?", token), "", true); // Clear all old acquisition events.
            if (!options.UsbDescriptorCount) await session.Send("WFSU SP,0,NP,0,FP,0", token);
            await session.Send("TRMD SINGLE", token);
            bool freshAcquisition = false;
            for (int attempt = 0; attempt < 32; attempt++)
            {
                long state = checked((long)ParseScalar(await session.Query("INR?", token), "", true));
                if ((state & 1) != 0) freshAcquisition = true;
                string mode = await session.Query("TRMD?", token);
                if (mode is not ("SINGLE" or "STOP")) throw Error("SiglentAcquisitionChanged");
                if (freshAcquisition && mode == "STOP") { acquired = true; stopped = true; break; }
                await Task.Delay(50, token);
            }
            if (!acquired) throw Error("SiglentAcquisitionIncomplete");
            var before = await ReadSettings(session, token);
            if (!Same(settings, before, ignoreDescriptors: options.UsbDescriptorCount)) throw Error("SiglentSettingsChanged");
            // Only the fresh stopped record can supply authoritative waveform descriptors.
            settings = before;
            byte[] uartWire = await session.Waveform(1, options.SampleCount, token);
            byte[] ledWire = await session.Waveform(2, options.SampleCount, token);
            if (await session.Query("TRMD?", token) != "STOP") throw Error("SiglentAcquisitionChanged");
            var after = await ReadSettings(session, token);
            if (!Same(before, after)) throw Error("SiglentSettingsChanged");
            byte[] uart = ParseDat2Block(uartWire, 1, options.SampleCount), led = ParseDat2Block(ledWire, 2, options.SampleCount);
            samples = ConvertSamples(uart, led, options.UartVoltsPerDivision, options.UartOffsetVolts,
                options.LedVoltsPerDivision, options.LedOffsetVolts, options.VoltageCalibrationLimitMicrovolts, token);
            code = "CaptureCompleted";
        }
        catch (Exception error) when (error is EdaJobException or IOException or SocketException or OperationCanceledException or FormatException or OverflowException)
        {
            code = error is OperationCanceledException ? "Cancelled" : error is EdaJobException job ? job.Code : "SiglentTransportOrReport";
            acquired = false; samples = [];
            // Stop only this explicitly selected acquisition; never program or reset the DUT.
            stopped = await TryStop(wire, terminateMs, sessions);
        }
        var provenance = sessions.Select(x => x.TransportProvenance).Where(x => x.HasValue).Select(x => x!.Value).ToArray();
        byte[] raw = provenance.Length == 0
            ? JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.eda.siglent-raw-capture.v1", kind = "ActualHardware", responses = wire })
            : JsonSerializer.SerializeToUtf8Bytes(new { schema = "chdl.eda.siglent-raw-capture.v1", kind = "ActualHardware", responses = wire, transport = provenance });
        if ((long)raw.Length + samples.Length > outputLimit) { code = "SiglentOutputLimit"; acquired = false; samples = []; }
        var metadata = JsonSerializer.SerializeToElement(new
        {
            schema = "chdl.eda.hardware.capture-metadata.v1", kind = "ActualHardware", options.InstrumentProfileHash,
            options.SetupHash, expectedBehaviorHash,
            sampleRateHz = options.SampleRateHz, sampleCount = samples.Length, timebaseValid = acquired,
            uniformSimultaneous = acquired, truncated = !acquired, timebaseUncertaintyPpm = options.TimebaseUncertaintyPpm,
            voltageCalibrationLimitMicrovolts = options.VoltageCalibrationLimitMicrovolts, adcConventionUncertaintyCodes = 1,
            edgeUncertaintySamples = 2, thresholdInterpolation = "OnlyBoundedOppositeLevelTransition_Midpoint",
            calibrationQualified = false, calibrationLimit = "DeclaredAdmissionTolerance_NoCalibrationCertificate",
            channelMap = "bit0=C2-electrical-led-count7;bit1=C1-uart-tx", phase = "FreeRunningNoReset",
            firstSampleTimeSeconds = (-options.CaptureMilliseconds / 2000m).ToString(Invariant),
            samplePeriodPs = (1000000000000L / options.SampleRateHz).ToString(Invariant),
            simultaneousBasis = "SameStoppedSingleAcquisition_ExclusiveInstrument_NoExternalFrontend",
            rawCaptureSha256 = EdaJobFiles.Hash(raw), descriptor = settings, instrumentIdnRawSha256 = options.ExpectedIdnRawSha256
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        if (provenance.Length != 0 || programReceiptHash is not null)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(metadata.GetRawText())!.AsObject();
            if (programReceiptHash is not null) node["programReceiptHash"] = programReceiptHash;
            if (provenance.Length != 0) node["transport"] = JsonSerializer.SerializeToNode(provenance);
            if (options.UsbDescriptorCount)
            {
                node["sampleCountBasis"] = "BothWAVEDESCCountIntervalAndChannelPlusExactBothDAT2Lengths";
                node["preAcquisitionCountBasis"] = "MSIZConfigurationOnly_NoStoredWaveformRequired";
                node["waveformTemplateBodySha256"] = QualifiedUsbWaveformTemplateBodySha256;
                node["waveformScaleBasis"] = "SDS1000X_E_DAT2_Guide_RegisteredVDIVOver25MinusOFST_DescriptorScaleNotQualified";
            }
            metadata = JsonSerializer.SerializeToElement(node);
        }
        return new(code, raw, samples, options.SampleRateHz, metadata, acquired, stopped);
    }

    private void ValidateRequest(EdaDocument request)
    {
        _ = EdaHardwareWire.Parse(request.Data);
        if (request.Schema != "chdl.eda.hardware.request.v1" || S(request.Data, "operation") != "measure") throw Error("SiglentOperation");
        var m = request.Data.GetProperty("measurement");
        if (S(m, "instrumentProfileHash") != options.InstrumentProfileHash || S(m, "setupHash") != options.SetupHash ||
            options.ArtyReference && S(m, "expectedBehaviorHash") != VivadoReferencePlan.BoardHash ||
            m.GetProperty("sampleCount").GetInt32() != options.SampleCount || S(m, "samplePeriodPs") != (1000000000000L / options.SampleRateHz).ToString(Invariant) ||
            !m.GetProperty("channels").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "led", "uart-tx" })) throw Error("SiglentRequestContext");
        long estimate = ((long)options.SampleCount * 2 + 131072) * 4 / 3 + 32768 + options.SampleCount;
        if (estimate > request.Data.GetProperty("limits").GetProperty("maxOutputBytes").GetInt64()) throw Error("SiglentOutputLimit");
    }

    private async Task<Dictionary<string, string>> ReadSettings(IScpiSession session, CancellationToken token,
        bool configureTransfer = false, bool inspectTransferOnly = false, bool requireFreshDescriptors = true)
    {
        byte[] idn = await session.QueryRaw("*IDN?", token);
        string identity = Text(idn).TrimEnd('\r', '\n');
        string[] fields = identity.Split(',');
        if (EdaJobFiles.Hash(idn) != options.ExpectedIdnRawSha256 || fields.Length != 4 || fields[0] != "Siglent Technologies" || fields[1] != "SDS1204X-E" || fields.Any(string.IsNullOrWhiteSpace)) throw Error("SiglentInstrumentChanged");
        await session.Send("CHDR OFF", token);
        // USB admission can inspect the current setup without declaring it equivalent to the selected transfer.
        // Only the explicit effect path configures it, after the exact instrument identity has been checked.
        // EN02E programming guide p255 explicitly defines SP1 as all points; the selected USB descriptor reports sparsing1.
        if (configureTransfer) await session.Send("WFSU SP,1,NP,0,FP,0", token);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        async Task<string> Q(string command) { string value = await session.Query(command, token); values.Add(command, value); return value; }
        async Task EqualNumber(string command, decimal expected, string unit) { if (ParseScalar(await Q(command), unit, false) != expected) throw Error("SiglentSettingsMismatch"); }
        async Task EqualText(string command, string expected) { if (await Q(command) != expected) throw Error("SiglentSettingsMismatch"); }
        await EqualNumber("TDIV?", options.SecondsPerDivision, "S"); await EqualNumber("TRDL?", 0, "S");
        await EqualNumber("SARA?", options.SampleRateHz, "Sa/s");
        await EqualText("ACQW?", "SAMPLING");
        await EqualText("HSMD?", "OFF"); // WF? must not select a historical frame instead of this fresh single acquisition.
        // Optional registered analog front-end state: query only, never set a filter inside capture.
        if (options.ExpectedBandwidthLimitReply is { } bandwidth) await EqualText("BWL?", bandwidth);
        foreach (int channel in new[] { 1, 2, 3, 4 }) await EqualText($"C{channel}:TRA?", channel <= 2 ? "ON" : "OFF");
        IUsbDescriptorSession? descriptors = null;
        if (options.UsbDescriptorCount)
        {
            descriptors = session as IUsbDescriptorSession ?? throw Error("SiglentUsbDescriptorSession");
            if (ParseMemorySize(await Q("MSIZ?")) != options.SampleCount) throw Error("SiglentSettingsMismatch");
            await descriptors.VerifyTemplate(token);
        }
        foreach (int channel in new[] { 1, 2 })
        {
            if (descriptors is null) await EqualNumber($"SANU? C{channel}", options.SampleCount, "pts");
            else if (requireFreshDescriptors)
            {
                var descriptor = ParseUsbWaveformDescriptor(await descriptors.Descriptor(channel, token), channel,
                    options.SampleCount, options.SampleRateHz);
                // Timestamp, accumulated sweep and unqualified descriptor scale fields are intentionally excluded.
                // Original descriptor bytes retain those fields; SDS1000X-E DAT2 uses queried VDIV/25 minus OFST.
                values.Add($"C{channel}:WF? DESC", descriptor.StableAcquisitionIdentity);
            }
            await EqualNumber($"C{channel}:ATTN?", 10, ""); await EqualText($"C{channel}:CPL?", "D1M");
            await EqualText($"C{channel}:INVS?", "OFF"); await EqualText($"C{channel}:UNIT?", "V");
            await EqualNumber($"C{channel}:SKEW?", 0, "S");
            await EqualNumber($"C{channel}:VDIV?", channel == 1 ? options.UartVoltsPerDivision : options.LedVoltsPerDivision, "V");
            await EqualNumber($"C{channel}:OFST?", channel == 1 ? options.UartOffsetVolts : options.LedOffsetVolts, "V");
        }
        string transfer = await Q("WFSU?");
        string transferPattern = options.UsbDescriptorCount
            ? "^(?:(?:WFSU|WAVEFORM_SETUP) )?SP,1,NP,0,FP,0$"
            : "^(?:(?:WFSU|WAVEFORM_SETUP) )?SP,0,NP,0,FP,0$";
        if (!inspectTransferOnly && !Regex.IsMatch(transfer, transferPattern, RegexOptions.CultureInvariant)) throw Error("SiglentTransferSettings");
        return values;
    }

    /// <summary>Configured memory depth only; never substitutes for fresh channel descriptor/data counts.</summary>
    public static int ParseMemorySize(string text)
    {
        if (text.Length > 64) throw Error("SiglentMemorySize");
        var match = Regex.Match(text, "^(?:(?:MSIZ|MEMORY_SIZE) )?([+]?(?:[0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)(?:[Ee][+-]?[0-9]+)?)([KM]?)(?:pts)?\\z", RegexOptions.CultureInvariant);
        if (!match.Success) throw Error("SiglentMemorySize");
        try
        {
            decimal count = decimal.Parse(match.Groups[1].Value, NumberStyles.Float, Invariant) *
                (match.Groups[2].Value == "K" ? 1000m : match.Groups[2].Value == "M" ? 1000000m : 1m);
            if (count is < 1 or > 16000000 || count != decimal.Truncate(count)) throw Error("SiglentMemorySize");
            return (int)count;
        }
        catch (Exception error) when (error is FormatException or OverflowException) { throw Error("SiglentMemorySize"); }
    }

    public static decimal ParseScalar(string text, string unit, bool integer)
    {
        string pattern = "^[+-]?(?:[0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)(?:[Ee][+-]?[0-9]+)?" + (unit.Length == 0 ? "" : "(?:" + Regex.Escape(unit) + ")?") + "\\z";
        if (!Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant)) throw Error("SiglentScalar");
        string number = unit.Length > 0 && text.EndsWith(unit, StringComparison.Ordinal) ? text[..^unit.Length] : text;
        decimal value;
        try { value = decimal.Parse(number, NumberStyles.Float, Invariant); }
        catch (Exception e) when (e is FormatException or OverflowException) { throw Error("SiglentScalar"); }
        if (integer && (value < 0 || value != decimal.Truncate(value) || value > 65535)) throw Error("SiglentScalar");
        return value;
    }

    public static byte[] ParseDat2Block(byte[] wire, int channel, int expectedSamples)
    {
        if (channel is < 1 or > 2 || expectedSamples is < 1 or > 16000000 || wire.Length > expectedSamples + 80) throw Error("SiglentWaveformLimit");
        int hash = Array.IndexOf(wire, (byte)'#');
        if (hash is < 0 or > 64 || hash + 11 + expectedSamples + 2 != wire.Length || wire[hash + 1] != '9') throw Error("SiglentBlock");
        string prefix = Text(wire.AsSpan(0, hash).ToArray());
        if (!new[] { "", "DAT2", "DAT2,", "DAT2 ", $"C{channel}:WF DAT2,", $"C{channel}:WF ALL,", $"C{channel}:WF DAT2 ", $"C{channel}:WF ALL " }.Contains(prefix, StringComparer.Ordinal)) throw Error("SiglentChannel");
        string length = Text(wire.AsSpan(hash + 2, 9).ToArray());
        if (length.Any(c => c is < '0' or > '9') || int.Parse(length, Invariant) != expectedSamples || wire[^2] != 10 || wire[^1] != 10) throw Error("SiglentBlock");
        return wire.AsSpan(hash + 11, expectedSamples).ToArray();
    }

    public static byte[] ConvertSamples(byte[] uart, byte[] led, decimal uartVdiv, decimal uartOffset, decimal ledVdiv, decimal ledOffset, int calibrationMicrovolts, CancellationToken token = default)
    {
        if (uart.Length != led.Length || uart.Length is < 1 or > 16000000 || calibrationMicrovolts is < 0 or > 250000 ||
            uartVdiv is < 0.1m or > 5m || ledVdiv is < 0.1m or > 5m || Math.Abs(uartOffset) > 4 || Math.Abs(ledOffset) > 4) throw Error("SiglentSamples");
        int[] Convert(byte[] raw, decimal division, decimal offset)
        {
            var result = new int[raw.Length]; decimal gain = division / 25, uncertainty = gain + calibrationMicrovolts / 1000000m;
            // Conservative admission headroom, frozen before another capture.
            // This does not identify a vendor-specific clamp code or certify unclipped analog input.
            decimal headroomCodes = Math.Max(4m, uncertainty / gain);
            for (int i = 0; i < raw.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                int code = raw[i] < 128 ? raw[i] : raw[i] - 256;
                if (code - headroomCodes <= -128m || code + headroomCodes >= 127m) throw Error("SiglentClipping");
                decimal volts = code * gain - offset;
                result[i] = volts + uncertainty <= 0.8m ? 0 : volts - uncertainty >= 2m ? 1 : -1;
            }
            for (int i = 0; i < result.Length; i++) if (result[i] == -1)
            {
                int first = i; while (i < result.Length && result[i] == -1) i++; int end = i;
                if (first == 0 || end == result.Length || end - first > 4 || result[first - 1] == result[end]) throw Error("SiglentAmbiguousInterior");
                int boundary = first + (end - first) / 2;
                for (int j = first; j < end; j++) result[j] = j < boundary ? result[first - 1] : result[end];
            }
            return result;
        }
        int[] a = Convert(uart, uartVdiv, uartOffset), b = Convert(led, ledVdiv, ledOffset);
        var packed = new byte[a.Length];
        for (int i = 0; i < packed.Length; i++) { if ((i & 4095) == 0) token.ThrowIfCancellationRequested(); packed[i] = (byte)(b[i] | a[i] << 1); }
        return packed;
    }

    private async Task<IScpiSession> Connect(List<WireRecord> wire, int maxBytes, CancellationToken token, List<IScpiSession>? sessions = null)
    {
        var session = await connect(wire, maxBytes, token); sessions?.Add(session); return session;
    }
    private static async Task<IScpiSession> ConnectTcp(IPAddress address, List<WireRecord> wire, int maxBytes, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try { using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(2000); await client.ConnectAsync(address, 5025, deadline.Token); return new Session(client, wire, maxBytes); }
        catch { client.Dispose(); throw; }
    }
    private async Task<bool> TryStop(List<WireRecord> wire, int milliseconds, List<IScpiSession> sessions)
    {
        try { using var stop = new CancellationTokenSource(milliseconds); using var session = await Connect(wire, 8192, stop.Token, sessions);
            if (EdaJobFiles.Hash(await session.QueryRaw("*IDN?", stop.Token)) != options.ExpectedIdnRawSha256) return false;
            await session.Send("TRMD STOP", stop.Token); return await session.Query("TRMD?", stop.Token) == "STOP"; }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or EdaJobException) { return false; }
    }
    private static bool Same(Dictionary<string, string> a, Dictionary<string, string> b, bool ignoreDescriptors = false)
    {
        bool Keep(KeyValuePair<string, string> entry) => !ignoreDescriptors || entry.Key is not ("C1:WF? DESC" or "C2:WF? DESC");
        return a.Count(Keep) == b.Count(Keep) && a.Where(Keep).All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);
    }
    internal sealed record WireRecord(string Command, byte[] Response);
    internal interface IScpiSession : IDisposable
    {
        JsonElement? TransportProvenance { get; }
        Task Send(string command, CancellationToken token);
        Task<byte[]> QueryRaw(string command, CancellationToken token);
        Task<string> Query(string command, CancellationToken token);
        Task<byte[]> Waveform(int channel, int expected, CancellationToken token);
    }
    private sealed class Session(TcpClient client, List<WireRecord> wire, int maxBytes) : IScpiSession
    {
        public JsonElement? TransportProvenance => null;
        private readonly byte[] buffer = new byte[8192]; private int position, count, consumed;
        public void Dispose() => client.Dispose();
        public async Task Send(string command, CancellationToken token)
        { await client.GetStream().WriteAsync(Ascii.GetBytes(command + "\n"), token); if (!command.Contains('?')) wire.Add(new(command, [])); }
        private async Task Read(int length, MemoryStream raw, CancellationToken token)
        {
            while (length > 0)
            {
                if (position == count) { count = await client.GetStream().ReadAsync(buffer, token); position = 0; if (count == 0) throw Error("SiglentUnexpectedEof"); }
                int n = Math.Min(length, count - position); if (consumed + n > maxBytes) throw Error("SiglentWireLimit");
                raw.Write(buffer, position, n); position += n; consumed += n; length -= n;
            }
        }
        public async Task<byte[]> QueryRaw(string command, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(2000); using var raw = new MemoryStream();
            try { await Send(command, deadline.Token); do { if (raw.Length >= 1024) throw Error("SiglentLineLimit"); await Read(1, raw, deadline.Token); } while (raw.GetBuffer()[(int)raw.Length - 1] != 10); return raw.ToArray(); }
            finally { wire.Add(new(command, raw.ToArray())); }
        }
        public async Task<string> Query(string command, CancellationToken token) => Text(await QueryRaw(command, token)).TrimEnd('\r', '\n');
        public async Task<byte[]> Waveform(int channel, int expected, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(5000); using var raw = new MemoryStream(); string command = $"C{channel}:WF? DAT2";
            try
            {
                await Send(command, deadline.Token);
                do { if (raw.Length >= 64) throw Error("SiglentBlock"); await Read(1, raw, deadline.Token); } while (raw.GetBuffer()[(int)raw.Length - 1] != '#');
                int start = checked((int)raw.Length - 1); await Read(10, raw, deadline.Token);
                var header = raw.GetBuffer(); string length = Text(header.AsSpan(start + 2, 9).ToArray());
                if (header[start + 1] != '9' || length.Any(c => c is < '0' or > '9') || int.Parse(length, Invariant) != expected) throw Error("SiglentBlock");
                await Read(expected + 2, raw, deadline.Token); var bytes = raw.ToArray(); _ = ParseDat2Block(bytes, channel, expected); return bytes;
            }
            finally { wire.Add(new(command, raw.ToArray())); }
        }
    }
    private static string Text(byte[] bytes) { try { return Ascii.GetString(bytes); } catch (DecoderFallbackException) { throw Error("SiglentAscii"); } }
    private static string S(JsonElement data, string key) => data.GetProperty(key).GetString()!;
    private static EdaJobException Error(string code) => EdaJobFiles.Error(code);
}
