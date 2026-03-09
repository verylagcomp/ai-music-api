using MusicGenBot.Core.Entities;

namespace MusicGenBot.Core.Interfaces;

public interface IMusicRequestRepository
{
    Task<MusicRequest?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<(List<MusicRequest> Items, int TotalCount)> GetByUserIdPagedAsync(Guid userId, int page, int pageSize, CancellationToken cancellationToken = default);
    Task<MusicRequest> CreateAsync(MusicRequest request, CancellationToken cancellationToken = default);
    Task UpdateAsync(MusicRequest request, CancellationToken cancellationToken = default);
    Task<List<MusicRequest>> GetNewRequestsAsync(CancellationToken cancellationToken = default);
    Task<int> ResetProcessingToNewAsync(CancellationToken cancellationToken = default);
    Task<bool> TryClaimRequestAsync(Guid id, CancellationToken cancellationToken = default);
}
