using System.Text.Json;

namespace CSharpHDL.Runner.Worker;

/// <summary>Immutable committed owned origin. Only the controller can mint it after verifying the store/terminal pair.</summary>
public sealed class RunnerOwnedTerminal
{
    internal RunnerOwnedTerminal(Guid ownerId, RunnerRequest request, RunnerInvocationReply reply, DateTimeOffset createdUtc, DateTimeOffset expiresUtc)
    {
        OwnerId = ownerId; Request = request; Reply = reply; CreatedUtc = createdUtc; ExpiresUtc = expiresUtc;
        ProducerImplementationIdentity = WorkerData.TransportIdentity;
        Identity = RunnerJson.Hash(RunnerJson.Parse(JsonSerializer.Serialize(new
        {
            ownerId = ownerId.ToString("D"), requestIdentity = request.Identity, resultIdentity = reply.Document.Identity,
            inputsIdentity = reply.CapturedInputs!.Identity, producerImplementationIdentity = ProducerImplementationIdentity, createdUtc = createdUtc.ToString("O"), expiresUtc = expiresUtc.ToString("O")
        })));
    }
    public Guid OwnerId { get; }
    public RunnerRequest Request { get; }
    public RunnerInvocationReply Reply { get; }
    public DateTimeOffset CreatedUtc { get; }
    public DateTimeOffset ExpiresUtc { get; }
    public string Identity { get; }
    public string ProducerImplementationIdentity { get; }
}
