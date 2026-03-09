using Microsoft.EntityFrameworkCore;
using MusicGenBot.Core.Entities;
using MusicGenBot.Core.Enums;
using MusicGenBot.Core.Interfaces;

namespace MusicGenBot.DAL.Repositories;

public class MusicRequestRepository(MusicGenBotDbContext context) : IMusicRequestRepository
{
    public Task<MusicRequest?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => context.MusicRequests
                  .AsNoTracking()
                  .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    public async Task<(List<MusicRequest> Items, int TotalCount)> GetByUserIdPagedAsync(
        Guid userId, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var query = context.MusicRequests
                           .AsNoTracking()
                           .Where(r => r.UserId == userId)
                           .OrderByDescending(r => r.CreatedAt);

        var totalCount = await query.CountAsync(cancellationToken);
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (items, totalCount);
    }

    public async Task<MusicRequest> CreateAsync(MusicRequest request, CancellationToken cancellationToken = default)
    {
        context.MusicRequests.Add(request);
        await context.SaveChangesAsync(cancellationToken);
        return request;
    }

    public async Task UpdateAsync(MusicRequest request, CancellationToken cancellationToken = default)
    {
        context.MusicRequests.Update(request);
        await context.SaveChangesAsync(cancellationToken);
    }

    public Task<List<MusicRequest>> GetNewRequestsAsync(CancellationToken cancellationToken = default)
        => context.MusicRequests
                  .Where(r => r.Status == RequestStatus.New)
                  .OrderBy(r => r.CreatedAt)
                  .ToListAsync(cancellationToken);

    public async Task<int> ResetProcessingToNewAsync(CancellationToken cancellationToken = default)
        => await context.MusicRequests
                        .Where(r => r.Status == RequestStatus.Processing)
                        .ExecuteUpdateAsync(
                            s => s.SetProperty(r => r.Status, RequestStatus.New),
                            cancellationToken);

    public async Task<bool> TryClaimRequestAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var rowsAffected = await context.Database.ExecuteSqlRawAsync(
            "UPDATE MusicRequests SET Status = 1, ProcessedAt = NULL WHERE Id = {0} AND Status = 0",
            [id],
            cancellationToken);

        return rowsAffected > 0;
    }
}
