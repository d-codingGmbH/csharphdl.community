using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

public sealed class VhdlSequentialFragment
{
    internal VhdlSequentialFragment(string declarations, IEnumerable<VhdlRtlRegion> declarationRegions, VhdlCombinationalFragment processes, Dictionary<string,VhdlValue> initial, string? history, long work)
    { Declarations = declarations; DeclarationRegions = Array.AsReadOnly(declarationRegions.ToArray()); Text = processes.Text; Regions = processes.Regions; Proposals = processes.Drivers; InitialValues = new ReadOnlyDictionary<string,VhdlValue>(initial); ClockHistory = history; Work = work; }
    public string Declarations { get; }
    public IReadOnlyList<VhdlRtlRegion> DeclarationRegions { get; }
    public string Text { get; }
    public IReadOnlyList<VhdlRtlRegion> Regions { get; }
    public IReadOnlyDictionary<string,string> Proposals { get; }
    public IReadOnlyDictionary<string,VhdlValue> InitialValues { get; }
    public string? ClockHistory { get; }
    public long Work { get; }
    public int ByteLength => Encoding.UTF8.GetByteCount(Declarations) + Encoding.UTF8.GetByteCount(Text);
}

/// <summary>Explicit native register initialization and exact-event, old-Q, simultaneous deferred commits.</summary>
public static class VhdlSequential
{
    public static VhdlSequentialFragment Lower(VerifiedVhdlModel input, int? maxBytes = null, CancellationToken cancellationToken = default)
        => Bounded(input, maxBytes, null, cancellationToken);
    internal static VhdlSequentialFragment LowerWithBudget(VerifiedVhdlModel input, int maxBytes, long maxWork, CancellationToken token)
        => Bounded(input, maxBytes, maxWork, token);
    private static VhdlSequentialFragment Bounded(VerifiedVhdlModel input, int? maxBytes, long? maxWork, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        int Limit(string name) => input.Configuration.GetProperty("limits").GetProperty(name).GetInt32();
        int cap = maxBytes ?? Limit("maxGeneratedBytes"); long workCap = maxWork ?? Limit("maxLoweringWork");
        var root = input.Model.Instances.Single(i => i.Instance == input.Model.Root);
        if (cap < 1 || cap > Limit("maxGeneratedBytes") || workCap < 1 || workCap > Limit("maxLoweringWork")) throw Error("SequentialBudget", "Remaining sequential caps must fit the admitted request.", root, VhdlStatus.ResourceLimit);
        bool m17 = IrProfile.IsM17(input.Model.Profile);
        int milliseconds = Limit("maxLoweringMilliseconds");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (milliseconds > 0) deadline.CancelAfter(milliseconds);
        var timer = Stopwatch.StartNew(); var declarations = new StringBuilder(); var regions = new List<VhdlRtlRegion>(); var initial = new Dictionary<string,VhdlValue>(StringComparer.Ordinal); long work = 0; int bytes = 0, line = 1;
        void Check(IrElement e, long amount = 1)
        {
            if (token.IsCancellationRequested) throw Error("Canceled", "Sequential lowering canceled.", e, VhdlStatus.Canceled);
            if (!m17 && (deadline.IsCancellationRequested || timer.ElapsedMilliseconds > milliseconds || amount > workCap - work))
                throw Error("SequentialWork", "Complete sequential lowering exceeds its finite work/time cap.", e, VhdlStatus.ResourceLimit);
            if (m17)
            {
                string module = input.Model.Metadata.Configuration.RootMetadataName;
                if (deadline.IsCancellationRequested)
                    throw Error("SequentialDeadline", $"VHDL sequential lowering for {module} exceeded its explicit limit of {milliseconds} ms after {timer.ElapsedMilliseconds} ms.", e, VhdlStatus.ResourceLimit);
                if (amount < 0 || amount > workCap - work)
                    throw Error("SequentialWork", $"VHDL sequential lowering for {module} exceeded its work limit of {workCap} units (used {work}, requested {amount}, elapsed {timer.ElapsedMilliseconds} ms).", e, VhdlStatus.ResourceLimit);
            }
            work += amount;
        }
        foreach (var b in input.Plan.Storage.Values.Where(s => !s.IsAlias && s.Original.Kind == IrStorageKind.Register).OrderBy(s => s.CanonicalId, StringComparer.Ordinal))
        {
            Check(b.Original); var type = b.Original.Type; string bits = b.Original.Initial ?? new string('X', type.Width);
            var value = new VhdlValue(type.Width, type.Signed, type.Domain.ToString(), bits); initial.Add(b.CanonicalId, value);
            string data = "signal " + b.CanonicalName + ": " + VhdlExpressions.TypeText(type) + " := " + VhdlExpressions.Literal(type, bits) + ";\n";
            int size = Encoding.UTF8.GetByteCount(data); Check(b.Original, size);
            if (size > cap - bytes) throw Error("SequentialBytes", "Complete initialization exceeds its byte cap.", b.Original, VhdlStatus.ResourceLimit);
            declarations.Append(data); bytes += size; regions.Add(new(b.Original.Id, b.Original.Instance, b.Original.Initial is null ? "UnknownInitialization" : "SourceInitialization", b.Original.Source, line, line, size)); line++;
        }
        bool m16 = IrProfile.IsM16(input.Model.Profile) || m17;
        if (m16)
        {
            Check(root, VhdlMemory.Work(input.Model));
            void MemoryDeclaration(string data, IrElement row, string kind)
            {
                int size = Encoding.UTF8.GetByteCount(data); Check(row, size + 1L);
                if (size > cap - bytes) throw Error("SequentialBytes", "Complete memory declarations exceed their byte cap.", row, VhdlStatus.ResourceLimit);
                int start = line; declarations.Append(data); bytes += size; line += data.Count(c => c == '\n');
                regions.Add(new(row.Id, row.Instance, kind, row.Source, start, line - 1, Encoding.UTF8.GetByteCount(data.TrimEnd('\n').Split('\n')[^1]) + 1));
            }
            VhdlMemory.Declarations(input, MemoryDeclaration);
            if (m17) { Check(root, VhdlNativeRegisters.Work(input.Model)); VhdlNativeRegisters.Declarations(input, MemoryDeclaration); }
        }
        VhdlCombinationalFragment processes;
        try
        {
            Check(root);
            if (m16 || input.Plan.Processes.Any(p => p.Kind == IrProcessKind.Clocked))
            {
                if (cap - bytes < 1 || workCap - work < 1) throw Error("SequentialBytes", "No complete clocked-process budget remains.", root, VhdlStatus.ResourceLimit);
                processes = m16 ? VhdlMemory.ClockedProcesses(input, cap - bytes, workCap - work, deadline.Token) : VhdlCombinational.ClockedProcesses(input, cap - bytes, workCap - work, deadline.Token);
            }
            else processes = new("", [], new(StringComparer.Ordinal), 0);
        }
        catch (VhdlAdmissionException e) when (e.Status == VhdlStatus.Canceled && !token.IsCancellationRequested)
        { throw new VhdlAdmissionException("SequentialDeadline", "Complete sequential lowering exceeded its deadline.", VhdlStatus.ResourceLimit, e.ElementId, e.Instance, e.OriginalSource); }
        Check(root, processes.Work);
        string? history = input.Plan.ClockId is null ? null : input.Plan.Storage[input.Plan.ClockId].CanonicalName + "'last_value";
        return new(declarations.ToString(), regions, processes, initial, history, work);
    }
    private static VhdlAdmissionException Error(string code, string message, IrElement e, VhdlStatus status) => new(code, message, status, e.Id, e.Instance, e.Source);
}
