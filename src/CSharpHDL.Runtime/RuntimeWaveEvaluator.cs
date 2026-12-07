using CSharpHDL.Model;

namespace CSharpHDL.Runtime;

/// <summary>
/// Trusted, explicit scalar-wave backend boundary. Scheduling, state publication,
/// memory/register effects and observations remain owned by the native runtime.
/// A backend returns proposals; this contract grants no commit authority.
/// </summary>
internal interface IRuntimeWaveEvaluator
{
    RuntimeProposalWave EvaluateWave(LoadedModel plan,
        IReadOnlyDictionary<string, RuntimeValue> snapshot,
        IEnumerable<IrProcess> selectedProcesses, RuntimeWork work,
        CancellationToken token = default, long retainedProposalBits = 0);
}
