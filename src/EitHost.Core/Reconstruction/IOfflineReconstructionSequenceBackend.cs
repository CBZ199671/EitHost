namespace EitHost.Core.Reconstruction;

public interface IOfflineReconstructionSequenceBackend : IRealtimeReconstructionBackend
{
    Task<IReadOnlyList<RealtimeReconstructionResult>> ReconstructSequenceAsync(
        IReadOnlyList<RealtimeReconstructionRequest> requests,
        CancellationToken cancellationToken = default);
}
