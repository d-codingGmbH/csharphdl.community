using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpHDL.Protocol;

namespace CSharpHDL.Ams;

public readonly record struct ConnectionVoltage(decimal Microvolts);
public readonly record struct ConnectionResistance(long Milliohms);
public readonly record struct ConnectionDuration(ulong Femtoseconds);

public enum ConnectionLogic { Zero, One, Unknown, HighImpedance }
public enum ConnectionPhase { Sample, Commit, Propagate, Settled }

public readonly record struct ConnectionPosition(ulong TimeFs, ConnectionPhase Phase, uint Delta, ulong Ordinal)
    : IComparable<ConnectionPosition>
{
    public int CompareTo(ConnectionPosition other) =>
        (TimeFs, Phase, Delta, Ordinal).CompareTo((other.TimeFs, other.Phase, other.Delta, other.Ordinal));
}

public readonly record struct ConnectionDrive(ConnectionPosition Position, ConnectionLogic Logic);
public readonly record struct ConnectionObservation(ConnectionPosition Position, ConnectionVoltage? Voltage);
public readonly record struct ConnectionThreshold(ConnectionObservation Original, ConnectionLogic Logic, bool Changed);
public readonly record struct ConnectionRamp(ConnectionPosition Source, ulong EndFs, ConnectionVoltage From,
    ConnectionVoltage To, ConnectionVoltage DcLoadedFrom, ConnectionVoltage DcLoadedTo);

public sealed class ConnectionContractException(string code, string location, string message) : Exception(message)
{
    public string Code { get; } = code;
    public string Location { get; } = location;
}

/// <summary>Immutable AMS-1 boundary parameters and deterministic digital and electrical conversions.</summary>
public sealed class SolverConnections
{
    public const string Schema = "chdl.ams.solver-connection.v1";
    public const int MaximumObservations = 4096;
    private const long MaximumMicrovolts = 5_000_000;
    private const long MaximumMilliohms = 1_000_000_000_000;
    private const ulong MaximumEdgeFs = 1_000_000_000_000;
    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    private sealed record Quantity(long Value, string Unit);

    private sealed record Declaration(string Schema, Quantity RailLow, Quantity RailHigh, Quantity SourceResistance,
        Quantity LoadResistance, Quantity Rise, Quantity Fall, Quantity FallingThreshold, Quantity RisingThreshold,
        string InitialLogic);

    public string DeclarationSha256 { get; }
    public string EffectiveSha256 { get; }
    public ConnectionVoltage RailLow { get; }
    public ConnectionVoltage RailHigh { get; }
    public ConnectionResistance SourceResistance { get; }
    public ConnectionResistance LoadResistance { get; }
    public ConnectionDuration Rise { get; }
    public ConnectionDuration Fall { get; }
    public ConnectionVoltage FallingThreshold { get; }
    public ConnectionVoltage RisingThreshold { get; }
    public ConnectionLogic InitialLogic { get; }
    public ConnectionVoltage InitialDrive => Rail(InitialLogic);

    private SolverConnections(Declaration value, string declaredHash)
    {
        DeclarationSha256 = declaredHash;
        RailLow = Voltage(value.RailLow, "/railLow");
        RailHigh = Voltage(value.RailHigh, "/railHigh");
        SourceResistance = Resistance(value.SourceResistance, "/sourceResistance");
        LoadResistance = Resistance(value.LoadResistance, "/loadResistance");
        Rise = Duration(value.Rise, "/rise");
        Fall = Duration(value.Fall, "/fall");
        FallingThreshold = Voltage(value.FallingThreshold, "/fallingThreshold");
        RisingThreshold = Voltage(value.RisingThreshold, "/risingThreshold");
        if (RailLow.Microvolts >= RailHigh.Microvolts)
            throw Error("ConnectionRailOrder", "/railHigh", "The high rail must exceed the low rail.");
        if (FallingThreshold.Microvolts < RailLow.Microvolts || RisingThreshold.Microvolts > RailHigh.Microvolts ||
            FallingThreshold.Microvolts >= RisingThreshold.Microvolts)
            throw Error("ConnectionThresholdOrder", "/risingThreshold", "Order both thresholds within the declared rails.");
        InitialLogic = value.InitialLogic switch
        {
            "0" => ConnectionLogic.Zero,
            "1" => ConnectionLogic.One,
            _ => throw Error("ConnectionInitialLogic", "/initialLogic", "Declare an initial driven bit.")
        };
        EffectiveSha256 = CanonicalJson.Hash(JsonSerializer.SerializeToElement(new
        {
            schema = Schema,
            railLowUv = (long)RailLow.Microvolts,
            railHighUv = (long)RailHigh.Microvolts,
            sourceMilliohms = SourceResistance.Milliohms,
            loadMilliohms = LoadResistance.Milliohms,
            riseFs = Rise.Femtoseconds,
            fallFs = Fall.Femtoseconds,
            fallingUv = (long)FallingThreshold.Microvolts,
            risingUv = (long)RisingThreshold.Microvolts,
            initialLogic = value.InitialLogic
        }));
    }

    public static SolverConnections Admit(string json)
    {
        JsonElement element;
        Declaration? declaration;
        try
        {
            element = CanonicalJson.Parse(json, 4096);
            declaration = element.Deserialize<Declaration>(Wire);
        }
        catch (ProtocolContractException error)
        {
            throw Error(error.Code, "/", "Expected a bounded canonical connection declaration.");
        }
        catch (JsonException)
        {
            throw Error("ConnectionShape", "/", "Supply all declared, typed connection fields.");
        }
        if (declaration?.Schema != Schema)
            throw Error("ConnectionSchema", "/schema", "Use the versioned solver connection schema.");
        return new SolverConnections(declaration, CanonicalJson.Hash(element));
    }

    /// <summary>Steady-state divider voltage at a resistive load connected to reference.</summary>
    public ConnectionVoltage DcLoaded(ConnectionVoltage voltage)
    {
        CheckVoltage(voltage.Microvolts, "/voltage");
        return new(voltage.Microvolts * LoadResistance.Milliohms /
            (SourceResistance.Milliohms + LoadResistance.Milliohms));
    }

    /// <summary>Project driven digital edges into finite linear ramps with exact source positions.</summary>
    public IReadOnlyList<ConnectionRamp> Drive(IReadOnlyList<ConnectionDrive> originals)
    {
        ArgumentNullException.ThrowIfNull(originals);
        CheckCount(originals.Count);
        var projected = new List<ConnectionRamp>();
        ConnectionPosition? previous = null;
        var logic = InitialLogic;
        foreach (var original in originals)
        {
            CheckOrder(previous, original.Position);
            previous = original.Position;
            var target = Rail(original.Logic);
            if (original.Logic == logic) continue;
            ulong start = original.Position.TimeFs;
            ulong width = (original.Logic == ConnectionLogic.One ? Rise : Fall).Femtoseconds;
            if (projected.Count != 0 && start < projected[^1].EndFs)
                throw Error("ConnectionOverlappingRamp", "/drive", "Distinct drive transitions need separate finite ramps.");
            if (start > ulong.MaxValue - width)
                throw Error("ConnectionTimeRange", "/drive", "The ramp endpoint exceeds the femtosecond axis.");
            var from = Rail(logic);
            projected.Add(new(original.Position, start + width, from, target, DcLoaded(from), DcLoaded(target)));
            logic = original.Logic;
        }
        return projected.AsReadOnly();
    }

    /// <summary>Measure exact chronological originals from the configured initial state.</summary>
    public IReadOnlyList<ConnectionThreshold> Sense(IReadOnlyList<ConnectionObservation> originals)
    {
        ArgumentNullException.ThrowIfNull(originals);
        CheckCount(originals.Count);
        var decisions = new List<ConnectionThreshold>();
        ConnectionPosition? previous = null;
        var logic = InitialLogic;
        foreach (var original in originals)
        {
            CheckOrder(previous, original.Position);
            previous = original.Position;
            var next = SenseAt(original.Voltage, logic);
            decisions.Add(new(original, next, next != logic));
            logic = next;
        }
        return decisions.AsReadOnly();
    }

    public ConnectionLogic SenseAt(ConnectionVoltage? voltage, ConnectionLogic prior)
    {
        _ = Rail(prior);
        if (voltage is null)
            throw Error("ConnectionFloating", "/sense", "A floating electrical observation has no admitted threshold value.");
        decimal value = voltage.Value.Microvolts;
        CheckVoltage(value, "/sense");
        if (value >= RisingThreshold.Microvolts) return ConnectionLogic.One;
        if (value <= FallingThreshold.Microvolts) return ConnectionLogic.Zero;
        return prior;
    }

    private ConnectionVoltage Rail(ConnectionLogic logic) => logic switch
    {
        ConnectionLogic.Zero => RailLow,
        ConnectionLogic.One => RailHigh,
        ConnectionLogic.Unknown => throw Error("ConnectionUnknownLogic", "/logic", "Resolve the X drive explicitly."),
        ConnectionLogic.HighImpedance => throw Error("ConnectionHighImpedance", "/logic", "The selected source requires a finite drive."),
        _ => throw Error("ConnectionLogic", "/logic", "Use one of the defined logic states.")
    };

    private static ConnectionVoltage Voltage(Quantity? amount, string path)
    {
        long multiplier = amount?.Unit switch
        {
            "V" => 1_000_000,
            "mV" => 1000,
            "uV" => 1,
            _ => throw Error("ConnectionUnit", path, "Use V, mV or uV for a voltage.")
        };
        decimal value = (decimal)amount!.Value * multiplier;
        CheckVoltage(value, path);
        return new(value);
    }

    private static ConnectionResistance Resistance(Quantity? amount, string path)
    {
        long multiplier = amount?.Unit switch
        {
            "ohm" => 1000,
            "milliohm" => 1,
            _ => throw Error("ConnectionUnit", path, "Use ohm or milliohm for an impedance.")
        };
        decimal value = (decimal)amount!.Value * multiplier;
        if (value is < 1 or > MaximumMilliohms)
            throw Error("ConnectionResistanceRange", path, "Declare finite positive resistance within the selected range.");
        return new((long)value);
    }

    private static ConnectionDuration Duration(Quantity? amount, string path)
    {
        if (amount?.Unit != "fs")
            throw Error("ConnectionUnit", path, "Use exact integer femtoseconds for the ramp duration.");
        if (amount.Value < 1 || (ulong)amount.Value > MaximumEdgeFs)
            throw Error("ConnectionTimeRange", path, "Declare a finite positive ramp duration.");
        return new((ulong)amount.Value);
    }

    private static void CheckVoltage(decimal value, string path)
    {
        if (value is < -MaximumMicrovolts or > MaximumMicrovolts)
            throw Error("ConnectionVoltageRange", path, "Use finite voltage within the selected ±5 V range.");
    }

    private static void CheckOrder(ConnectionPosition? prior, ConnectionPosition next)
    {
        if (!Enum.IsDefined(next.Phase) || prior.HasValue && prior.Value.CompareTo(next) >= 0)
            throw Error("ConnectionOrder", "/position", "Supply originals in strict time, phase, delta and ordinal order.");
    }

    private static void CheckCount(int count)
    {
        if (count > MaximumObservations)
            throw Error("ConnectionObservationBudget", "/originals", "Use at most 4096 original observations.");
    }

    private static ConnectionContractException Error(string code, string location, string message) => new(code, location, message);
}
