using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Vhdl;

public sealed record VhdlRtlRegion(string ElementId, string Instance, string Kind, IrSource OriginalSource, int StartLine, int EndLine, int EndColumn);

public sealed class VhdlCombinationalFragment
{
    internal VhdlCombinationalFragment(string text, IEnumerable<VhdlRtlRegion> regions, Dictionary<string,string> drivers, long work)
    { Text = text; Regions = Array.AsReadOnly(regions.ToArray()); Drivers = new ReadOnlyDictionary<string,string>(drivers); Work = work; }
    public string Text { get; }
    public IReadOnlyList<VhdlRtlRegion> Regions { get; }
    public IReadOnlyDictionary<string,string> Drivers { get; }
    public long Work { get; }
    public int ByteLength => Encoding.UTF8.GetByteCount(Text);
}

/// <summary>Immediate ordered local variables and whole-process deferred signal proposals. No I/O.</summary>
public static class VhdlCombinational
{
    public static VhdlCombinationalFragment Lower(VerifiedVhdlModel input, int? maxBytes = null, CancellationToken cancellationToken = default)
        => new Builder(input, maxBytes, null, cancellationToken).Run();
    internal static VhdlCombinationalFragment LowerWithBudget(VerifiedVhdlModel input, int maxBytes, long maxWork, CancellationToken token)
        => new Builder(input, maxBytes, maxWork, token).Run();
    internal static VhdlCombinationalFragment ClockedProcesses(VerifiedVhdlModel input, int maxBytes, long maxWork, CancellationToken token)
        => new Builder(input, maxBytes, maxWork, token, true).Run();

    private sealed class Builder
    {
        private readonly VerifiedVhdlModel input;
        private readonly CancellationToken token;
        private readonly int cap;
        private readonly long workCap;
        private readonly bool clocked;
        private readonly Stopwatch timer = Stopwatch.StartNew();
        private readonly StringBuilder text = new();
        private readonly List<VhdlRtlRegion> regions = [];
        private readonly Dictionary<string,string> drivers = new(StringComparer.Ordinal);
        private long work, bytes;
        private int line = 1;
        internal Builder(VerifiedVhdlModel input, int? maxBytes, long? maxWork, CancellationToken token, bool clocked = false)
        {
            ArgumentNullException.ThrowIfNull(input); this.input = input; this.token = token; this.clocked = clocked;
            cap = maxBytes ?? Limit("maxGeneratedBytes"); workCap = maxWork ?? Limit("maxLoweringWork");
            if (cap < 1 || cap > Limit("maxGeneratedBytes") || workCap < 1 || workCap > Limit("maxLoweringWork")) throw Error("CombinationalBudget", "Remaining process budgets must fit the admitted request.", input.Model.Instances[0], VhdlStatus.ResourceLimit);
        }
        private int Limit(string key) => input.Configuration.GetProperty("limits").GetProperty(key).GetInt32();
        private static VhdlAdmissionException Error(string code, string message, IrElement at, VhdlStatus status = VhdlStatus.UnsupportedModel) => new(code, message, status, at.Id, at.Instance, at.Source);
        private void Check(IrElement at, long amount = 1)
        {
            if (token.IsCancellationRequested) throw Error("Canceled", "Combinational lowering canceled.", at, VhdlStatus.Canceled);
            if (!IrProfile.IsM17(input.Model.Profile) && (amount < 0 || amount > workCap - work || timer.ElapsedMilliseconds > Limit("maxLoweringMilliseconds")))
                throw Error("CombinationalWork", "Complete process lowering exceeds its work/time cap.", at, VhdlStatus.ResourceLimit);
            if (IrProfile.IsM17(input.Model.Profile))
            {
                if (amount < 0 || amount > workCap - work)
                    throw Error("CombinationalWork", $"VHDL combinational lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its work limit of {workCap} units (used {work}, requested {amount}, elapsed {timer.ElapsedMilliseconds} ms).", at, VhdlStatus.ResourceLimit);
                int milliseconds = Limit("maxLoweringMilliseconds");
                if (milliseconds > 0 && timer.ElapsedMilliseconds > milliseconds)
                    throw Error("CombinationalDeadline", $"VHDL combinational lowering for {input.Model.Metadata.Configuration.RootMetadataName} exceeded its explicit limit of {milliseconds} ms after {timer.ElapsedMilliseconds} ms.", at, VhdlStatus.ResourceLimit);
            }
            work += amount;
        }
        private void Append(string data, IrElement at, string kind)
        {
            Check(at); int size = Encoding.UTF8.GetByteCount(data);
            if (size > cap - bytes) throw ByteLimit(at, bytes + size, "Complete process lowering exceeds its byte cap.");
            int start = line; text.Append(data); bytes += size; line += data.Count(c => c == '\n');
            regions.Add(new(at.Id, at.Instance, kind, at.Source, start, line - 1, Encoding.UTF8.GetByteCount(data.TrimEnd('\n').Split('\n')[^1]) + 1));
        }
        private VhdlAdmissionException ByteLimit(IrElement at, long required, string legacyMessage)
        {
            string message = IrProfile.IsM17(input.Model.Profile)
                ? $"VHDL process lowering for {input.Model.Metadata.Configuration.RootMetadataName} would require {required} bytes against its remaining output limit of {cap} bytes."
                : legacyMessage;
            return Error("CombinationalBytes", message, at, VhdlStatus.ResourceLimit);
        }
        internal VhdlCombinationalFragment Run()
        {
            foreach (var p in input.Plan.Processes.Where(p => p.Kind == (clocked ? IrProcessKind.Clocked : IrProcessKind.Combinational))) Process(p);
            foreach (var b in input.Plan.Storage.Values.Where(s => !clocked && s.IsAlias).OrderBy(s => s.Original.Id, StringComparer.Ordinal))
            {
                Append(b.Name + " <= " + b.ValueName + ";\n", b.Original, "TransparentAlias");
                foreach (var c in input.Model.Connections.Where(c => c.To == b.Original.Id).OrderBy(c => c.Id, StringComparer.Ordinal))
                    regions.Add(new(c.Id, c.Instance, "Connection", c.Source, line - 1, line - 1, Encoding.UTF8.GetByteCount(b.Name + " <= " + b.ValueName + ";") + 1));
                var instance = input.Model.Instances.Single(i => i.Instance == b.Original.Instance);
                regions.Add(new(instance.Id, instance.Instance, "Instance", instance.Source, line - 1, line - 1, Encoding.UTF8.GetByteCount(b.Name + " <= " + b.ValueName + ";") + 1));
            }
            Check(input.Model.Instances[0]); return new(text.ToString(), regions, drivers, work);
        }
        private void Process(IrProcess p)
        {
            Check(p);
            var owned = input.Plan.Storage.Values.Where(s => !s.IsAlias && s.OwnerId == p.Id).OrderBy(s => s.CanonicalId, StringComparer.Ordinal).ToArray();
            var expectedOwner = clocked ? VhdlCellOwner.Clocked : VhdlCellOwner.Combinational;
            if (owned.Any(s => s.Owner != expectedOwner || clocked && s.Original.Kind != IrStorageKind.Register)) throw Error("ProcessOwner", "Native process/register ownership differs.", p);
            VhdlStoragePlan? clock = null;
            AsyncResetProcess? resetBinding = null;
            VhdlStoragePlan? reset = null;
            if (clocked)
            {
                bool m30 = IrProfile.IsM30(input.Model.Profile);
                resetBinding = input.Model.AsyncResets?.Processes.Single(row => row.ProcessId == p.Id);
                bool domainClock = m30 || resetBinding is not null;
                if (p.Trigger != IrTrigger.ExactZeroToOne || p.Clock is null || !domainClock && (input.Plan.ClockId is null || input.Plan.Storage[p.Clock].CanonicalId != input.Plan.ClockId)) throw Error("ClockDomain", "An exact native canonical clock is required.", p);
                clock = input.Plan.Storage[domainClock ? input.Plan.Storage[p.Clock].CanonicalId : input.Plan.ClockId!];
                if (!clock.Original.Type.Equals(IrType.Logic) || clock.Owner != VhdlCellOwner.ExternalInput || clock.Port != VhdlPortDirection.Input) throw Error("ClockType", "The canonical clock must be a native root logic input.", clock.Original);
                if (resetBinding?.ResetId is { } resetId)
                    reset = input.Plan.Storage[input.Plan.Storage[resetId].CanonicalId];
            }
            var bindings = p.Locals.ToDictionary(l => l.Id, l => new VhdlLocalBinding(l.Type, input.Plan.Symbols[l.Id]), StringComparer.Ordinal);
            var declaration = new StringBuilder(); var body = new StringBuilder();
            var declarationRegions = new List<VhdlRtlRegion>(); var bodyRegions = new List<VhdlRtlRegion>();
            int declarationLine = 1, bodyLine = 1;
            long processBytes = 0;
            void Part(StringBuilder target, List<VhdlRtlRegion> targetRegions, ref int cursor, string value, IrElement origin, string kind, IrSource? source = null)
            {
                int size = Encoding.UTF8.GetByteCount(value); Check(origin, size + 1L); if (size + processBytes + bytes > cap)
                    throw ByteLimit(origin, size + processBytes + bytes, "Complete process buffers exceed the remaining byte cap.");
                processBytes += size;
                int start = cursor; target.Append(value); cursor += value.Count(c => c == '\n');
                targetRegions.Add(new(origin.Id, origin.Instance, kind, source ?? origin.Source, start, cursor - 1, Encoding.UTF8.GetByteCount(value.TrimEnd('\n').Split('\n')[^1]) + 1));
            }
            void Declare(string value, IrElement at, string kind) => Part(declaration, declarationRegions, ref declarationLine, value + "\n", at, kind);
            void Emit(string value, IrElement at, string kind, IrSource? source = null) => Part(body, bodyRegions, ref bodyLine, value + "\n", at, kind, source);
            if (clock is not null)
            {
                string name = clock.ValueName;
                if (resetBinding is not null)
                {
                    if (reset is not null)
                    {
                        Emit("if " + reset.ValueName + "=" + (resetBinding.ActiveLow ? "'0'" : "'1'") + " then", p, "AsynchronousResetPriority", resetBinding.Source);
                        foreach (var value in resetBinding.Values.OrderBy(v => v.RegisterId, StringComparer.Ordinal))
                        {
                            var register = input.Plan.Storage[value.RegisterId];
                            Emit(register.ValueName + " <= " + VhdlExpressions.Literal(register.Original.Type, value.Bits) + ";",
                                register.Original, "AsynchronousResetValue", value.Source);
                        }
                    }
                    Emit((reset is null ? "if" : "elsif") + " rising_edge(" + name + ") then", p, "ExactRegisterClock", resetBinding.Source);
                }
                else
                {
                    Emit(IrProfile.IsM30(input.Model.Profile)
                        ? "assert (" + name + "='0' or " + name + "='1') report \"M30_UNKNOWN_CLOCK\" severity failure;"
                        : "assert chdl_native(" + name + ") report \"M09_DOMAIN|clock|\" & std_ulogic'image(" + name + ") severity failure;", clock.Original, "ClockDomainGuard");
                    Emit("if " + name + "'event and " + name + "='1' and " + name + "'last_value='0' then", clock.Original, "ExactClockGuard");
                }
                Emit("null;", p, "ClockedActivation");
            }
            foreach (var local in p.Locals.OrderBy(l => l.Id, StringComparer.Ordinal)) Declare("variable " + bindings[local.Id].Symbol + ": " + VhdlExpressions.TypeText(local.Type) + ";", local, "LocalDeclaration");
            foreach (var b in owned)
            {
                Declare("variable d_" + b.CanonicalId + ": " + VhdlExpressions.TypeText(b.Original.Type) + ";", b.Original, "ProposalDeclaration");
                if (clocked) Emit("d_" + b.CanonicalId + " := chdl_guard(" + b.ValueName + ");", b.Original, "HoldProposal");
                else
                {
                    Declare("variable w_" + b.CanonicalId + ": boolean;", b.Original, "DriveFlagDeclaration");
                    Emit("w_" + b.CanonicalId + " := false;", b.Original, "DriveFlagReset");
                }
            }
            void Statements(IEnumerable<IrStatement> statements, int depth)
            {
                if (depth > Limit("maxExpressionDepth")) throw Error("CombinationalDepth", "Native statement nesting exceeds its cap.", p, VhdlStatus.ResourceLimit);
                foreach (var s in statements)
                {
                    Check(s, input.Model.Expressions.Count + bindings.Count + 1L);
                    var fragment = clocked ? VhdlExpressions.LowerAtExactEdge(input, s.Value, s.Id, bindings, cap, token) : VhdlExpressions.Lower(input, s.Value, s.Id, bindings, cap, token);
                    Check(s, fragment.Temporaries.Count);
                    foreach (var t in fragment.Temporaries)
                    {
                        var original = input.Model.Expressions.Single(e => e.Id == t.ExpressionId);
                        Declare(t.Declaration, original, "ExpressionDeclaration");
                        Emit(t.Assignment, original, "Expression");
                    }
                    string rhs = fragment.Root;
                    if (s.Kind == IrStatementKind.AssignLocal)
                    {
                        var local = p.Locals.Single(l => l.Id == s.Target);
                        Emit(bindings[local.Id].Symbol + " := " + rhs + ";", local, "LocalAssignment");
                        bodyRegions.Add(new(s.Id, s.Instance, "LocalStatement", s.Source, bodyLine - 1, bodyLine - 1, Encoding.UTF8.GetByteCount(bindings[local.Id].Symbol + " := " + rhs + ";") + 1));
                    }
                    else if (s.Kind == (clocked ? IrStatementKind.Next : IrStatementKind.Drive))
                    {
                        var b = input.Plan.Storage[s.Target!];
                        if (b.OwnerId != p.Id || b.Owner != expectedOwner) throw Error("ProcessOwner", "Proposal targets a foreign canonical owner.", s);
                        Emit("d_" + b.CanonicalId + " := " + rhs + ";", s, clocked ? "NextProposal" : "DriveProposal");
                        if (!clocked) Emit("w_" + b.CanonicalId + " := true;", s, "DriveFlag");
                    }
                    else if (s.Kind == IrStatementKind.If)
                    {
                        if (!fragment.Type.Equals(IrType.Boolean)) throw Error("PredicateType", "Native branch needs a Boolean predicate.", s);
                        Emit("if " + rhs + " then", s, "Branch"); Statements(s.WhenTrue, depth + 1);
                        if (s.WhenTrue.Count == 0) Emit("null;", s, "EmptyBranch");
                        Emit("else", s, "BranchElse"); Statements(s.WhenFalse, depth + 1);
                        if (s.WhenFalse.Count == 0) Emit("null;", s, "EmptyBranch");
                        Emit("end if;", s, "BranchEnd");
                    }
                    else throw Error("ProcessStatement", "Non-combinational native statement in combinational owner.", s);
                }
            }
            Statements(p.Body, 0);
            foreach (var b in owned)
            {
                if (!drivers.TryAdd(b.CanonicalId, "d_" + b.CanonicalId)) throw Error("DuplicateDriver", "Canonical cell has duplicate combinational drivers.", b.Original);
                if (!clocked) Emit("assert w_" + b.CanonicalId + " report \"M09_MISSING_DRIVE|" + b.CanonicalId + "\" severity failure;", b.Original, "CompleteDrive");
                Emit(b.ValueName + " <= chdl_guard(d_" + b.CanonicalId + ");", b.Original, clocked ? "DeferredRegisterCommit" : "CombinationalDriver");
            }
            if (clock is not null) Emit("end if;", clock.Original, "ClockGuardEnd");
            string sensitivity = clock?.ValueName ?? "all";
            if (reset is not null) sensitivity += ", " + reset.ValueName;
            int processStart = line; Append(input.Plan.Symbols[p.Id] + ": process(" + sensitivity + ")\n", p, "ProcessHeader");
            int declarationOffset = line - 1;
            if (declaration.Length != 0) Append(declaration.ToString(), p, "ProcessDeclarations");
            foreach (var r in declarationRegions) regions.Add(r with { StartLine = r.StartLine + declarationOffset, EndLine = r.EndLine + declarationOffset });
            Append("begin\n", p, "ProcessBegin"); int bodyOffset = line - 1;
            if (body.Length != 0) Append(body.ToString(), p, "ProcessStatements");
            foreach (var r in bodyRegions) regions.Add(r with { StartLine = r.StartLine + bodyOffset, EndLine = r.EndLine + bodyOffset });
            Append("end process;\n", p, "ProcessEnd");
            regions.Add(new(p.Id, p.Instance, "Process", p.Source, processStart, line - 1, "end process;".Length + 1));
            var instance = input.Model.Instances.Single(i => i.Instance == p.Instance);
            regions.Add(new(instance.Id, instance.Instance, "Instance", instance.Source, processStart, line - 1, "end process;".Length + 1));
        }
    }
}
