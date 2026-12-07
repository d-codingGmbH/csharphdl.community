using System.Diagnostics;
using System.Globalization;
using System.Text;
using CSharpHDL.Model;

namespace CSharpHDL.Verilog;

/// <summary>Two verified root clocks; separate deferred commits always read the common old bank.</summary>
internal static class VerilogClockedSequential
{
    internal static VerilogSequentialFragment Lower(VerifiedVerilogModel input, int? maxBytes, long? maxWork, CancellationToken token)
    {
        int Limit(string key) => input.Configuration.GetProperty("limits").GetProperty(key).GetInt32();
        int cap = maxBytes ?? Limit("maxGeneratedBytes"), bytes = 0, line = 1;
        long workCap = maxWork ?? Limit("maxLoweringWork"), work = 0;
        var timer = Stopwatch.StartNew(); var text = new StringBuilder(); var regions = new List<VerilogRtlRegion>();
        var proposals = new Dictionary<string, string>(StringComparer.Ordinal);
        var guards = new List<VerilogResolvedLogicGuard>();
        var root = input.Model.Instances.Single(i => i.Instance == input.Model.Root);
        VerilogAdmissionException Error(string code, string message, IrElement at, VerilogStatus status = VerilogStatus.ResourceLimit)
            => new(code, message, status, at.Id, at.Instance, at.Source);
        void Check(IrElement at, long amount = 1)
        {
            if (token.IsCancellationRequested) throw Error("Canceled", "M30 sequential projection canceled.", at, VerilogStatus.Canceled);
            if (amount < 0 || amount > workCap - work || timer.ElapsedMilliseconds > Limit("maxLoweringMilliseconds"))
                throw Error("SequentialWork", "M30 sequential work/time budget exhausted.", at);
            work += amount;
        }
        void Append(string value, IrElement at, string kind, IrSource? source = null)
        {
            int size = Encoding.UTF8.GetByteCount(value); Check(at, size + 1L);
            if (size > cap - bytes) throw Error("SequentialBytes", "M30 complete sequential output exceeds the selected cap.", at);
            int start = line; line += value.Count(c => c == '\n'); text.Append(value); bytes += size;
            regions.Add(new(at.Id, at.Instance, kind, source ?? at.Source, start, line - 1, Encoding.UTF8.GetByteCount(value.TrimEnd('\n').Split('\n')[^1]) + 1));
        }
        if (cap < 1 || cap > Limit("maxGeneratedBytes") || workCap < 1 || workCap > Limit("maxLoweringWork"))
            throw Error("SequentialBudget", "M30 selected caps must fit the admitted finite request.", root);
        var processes = input.Plan.Processes.Where(p => p.Kind == IrProcessKind.Clocked).ToDictionary(p => p.Id, StringComparer.Ordinal);
        foreach (var process in processes.Values.OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            Check(process); var fragment = VerilogCombinational.ClockedProposals(input, process, cap - bytes, workCap - work, token);
            Check(process, fragment.Work); int offset = line - 1;
            if (fragment.Text.Length != 0) Append(fragment.Text, process, "ClockedProposalNetwork");
            foreach (var region in fragment.Regions) regions.Add(region with { StartLine = region.StartLine + offset, EndLine = region.EndLine + offset });
            foreach (var pair in fragment.Drivers)
                if (!proposals.TryAdd(pair.Key, pair.Value)) throw Error("DuplicateProposalOwner", "M30 register has conflicting process owners.", process, VerilogStatus.RejectedModel);
            guards.AddRange(fragment.Guards);
        }
        var clocks = processes.Values.Select(p => input.Plan.Storage[p.Clock!].CanonicalId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var histories = clocks.ToDictionary(id => id, id => "h_" + id, StringComparer.Ordinal);
        Append("`ifndef SYNTHESIS\n", root, "SimulationClockHistoryStart");
        foreach (var id in clocks) Append("reg [0:0] " + histories[id] + ";\n", input.Plan.Storage[id].Original, "ClockHistoryDeclaration");
        Append("`endif\ninitial begin\n`ifndef SYNTHESIS\n", root, "InitializationStart");
        foreach (var id in clocks) Append("  " + histories[id] + " = 1'bx;\n", input.Plan.Storage[id].Original, "ClockHistoryInitialization");
        Append("`endif\n", root, "SimulationClockInitializationEnd");
        var registers = input.Plan.Storage.Values.Where(s => !s.IsAlias && s.Original.Kind == IrStorageKind.Register).OrderBy(s => s.CanonicalId, StringComparer.Ordinal).ToArray();
        foreach (var register in registers)
        {
            var type = register.Original.Type; string bits = register.Original.Initial ?? new string('X', type.Width);
            Append("  " + register.CanonicalName + " = " + type.Width.ToString(CultureInfo.InvariantCulture) + (type.Signed ? "'sb" : "'b") + bits.ToLowerInvariant() + ";\n",
                register.Original, register.Original.Initial is null ? "UnknownInitialization" : "SourceInitialization");
        }
        Append("end\n", root, "InitializationEnd");
        if (input.Model.AsyncResets is { } asyncResets)
        {
            var resetIds = asyncResets.Processes.Where(p => p.ResetId is not null)
                .Select(p => input.Plan.Storage[p.ResetId!].CanonicalId).Distinct(StringComparer.Ordinal);
            Append("`ifndef SYNTHESIS\n", root, "SimulationControlStart");
            foreach (var id in clocks)
            {
                var clock = input.Plan.Storage[id];
                Append("always @(" + clock.CanonicalName + ") " + histories[id] + " <= " + clock.CanonicalName + ";\n",
                    clock.Original, "ClockHistoryUpdate");
            }
            foreach (var id in clocks.Concat(resetIds).Order(StringComparer.Ordinal))
            {
                var control = input.Plan.Storage[id];
                string pin = control.CanonicalName, seen = "a_" + id;
                Append("reg " + seen + ";\ninitial " + seen + " = 1'b0;\nalways @(" + pin + ") begin\n" +
                    "  if ((" + pin + " === 1'b0) || (" + pin + " === 1'b1)) " + seen + " = 1'b1;\n" +
                    "  else if (" + seen + ") begin\n    $display(\"CHDL_ASYNC_RESET_REFUSAL|AsyncResetUnknownControl|" + id + "|%b\", " + pin + ");\n" +
                    "    $stop;\n  end\nend\n", control.Original, "BinaryRegisterControl");
            }
            Append("`endif\n", root, "SimulationControlEnd");
            foreach (var row in asyncResets.Processes.OrderBy(p => p.ProcessId, StringComparer.Ordinal))
            {
                var process = processes[row.ProcessId];
                var clock = input.Plan.Storage[row.ClockId];
                var reset = row.ResetId is null ? null : input.Plan.Storage[row.ResetId];
                string sensitivity = "posedge " + clock.CanonicalName;
                if (reset is not null)
                    sensitivity += (row.ActiveLow ? " or negedge " : " or posedge ") + reset.CanonicalName;
                Append("always @(" + sensitivity + ") begin\n", process, "RegisterEventControl", row.Source);
                if (reset is not null)
                {
                    Append("  if (" + (row.ActiveLow ? "!" : "") + reset.CanonicalName + ") begin\n",
                        process, "AsynchronousResetPriority", row.Source);
                    foreach (var value in row.Values.OrderBy(v => v.RegisterId, StringComparer.Ordinal))
                    {
                        var register = input.Plan.Storage[value.RegisterId];
                        var type = register.Original.Type;
                        Append("    " + register.CanonicalName + " <= " + type.Width.ToString(CultureInfo.InvariantCulture) +
                            (type.Signed ? "'sb" : "'b") + value.Bits + ";\n", register.Original, "AsynchronousResetValue", value.Source);
                    }
                    Append("  end else begin\n", process, "ResetElse", row.Source);
                }
                Append("`ifndef SYNTHESIS\n  if ((" + histories[clock.CanonicalId] + " === 1'b0) && (" +
                    clock.CanonicalName + " === 1'b1)) begin\n`endif\n", process, "ExactRegisterClock", row.Source);
                foreach (var register in registers.Where(r => r.OwnerId == process.Id && proposals.ContainsKey(r.CanonicalId)))
                    Append("    " + register.CanonicalName + " <= " + proposals[register.CanonicalId] + ";\n",
                        register.Original, "DeferredRegisterCommit");
                Append("`ifndef SYNTHESIS\n  end\n`endif\n", process, "ExactRegisterClockEnd", row.Source);
                if (reset is not null) Append("  end\n", process, "ResetEnd", row.Source);
                Append("end\n", process, "RegisterEventEnd", row.Source);
            }
            Check(root);
            return new(text.ToString(), regions, proposals, null, work);
        }
        foreach (var id in clocks)
        {
            var clock = input.Plan.Storage[id]; string current = clock.CanonicalName, history = histories[id];
            string unknown = IrProfile.IsM31(input.Model.Profile)
                ? "$fatal(1, \"CHDL_M31_REFUSAL|M30UnknownClockReset|" + clock.Original.Id + "|%b\", " + current + ");"
                : "$fatal(1, \"M30_UNKNOWN_CLOCK\");";
            Append("`ifdef SYNTHESIS\nalways @(posedge " + current + ") begin\n`else\nalways @(" + current + ") begin\n" +
                "  if ((" + current + " !== 1'b0) && (" + current + " !== 1'b1)) " + unknown + "\n" +
                "  if ((" + history + " === 1'b0) && (" + current + " === 1'b1)) begin\n`endif\n", clock.Original, "ExactClockGuard");
            if (IrProfile.IsM31(input.Model.Profile)) foreach (var guard in guards.Where(g => input.Plan.Storage[processes[g.Expression.Process].Clock!].CanonicalId == id))
                Append(guard.EdgeCheck, guard.Expression, "CheckedClockedBoundary");
            foreach (var register in registers.Where(r => r.OwnerId is not null && processes.TryGetValue(r.OwnerId, out var owner) && input.Plan.Storage[owner.Clock!].CanonicalId == id && proposals.ContainsKey(r.CanonicalId)))
                Append("    " + register.CanonicalName + " <= " + proposals[register.CanonicalId] + ";\n", register.Original, "DeferredRegisterCommit");
            Append("`ifndef SYNTHESIS\n  end\n  " + history + " = " + current + ";\n`endif\nend\n", clock.Original, "ClockHistoryUpdate");
        }
        foreach (var id in input.Model.ClockMetadata!.Domains.Select(d => input.Plan.Storage[d.ResetRequestId].CanonicalId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var reset = input.Plan.Storage[id];
            string unknown = IrProfile.IsM31(input.Model.Profile)
                ? "$fatal(1, \"CHDL_M31_REFUSAL|M30UnknownClockReset|" + reset.Original.Id + "|%b\", " + reset.CanonicalName + ");"
                : "$fatal(1, \"M30_UNKNOWN_RESET\");";
            Append("`ifndef SYNTHESIS\nalways @(" + reset.CanonicalName + ") begin\n  if ((" + reset.CanonicalName + " !== 1'b0) && (" + reset.CanonicalName + " !== 1'b1)) " + unknown + "\nend\n`endif\n", reset.Original, "ResetRequestDomainGuard");
        }
        Check(root); return new(text.ToString(), regions, proposals, null, work);
    }
}
