using FluentResults;
using MusicGenBot.Api.DTO;

namespace MusicGenBot.Api.Services;

public interface IMusicService
{
    Task<Result<CreateMusicRequestResponseDto>> CreateRequestAsync(
        Guid userId,
        string prompt,
        int? durationSeconds,
        CancellationToken cancellationToken = default);

    Task<Result<MusicRequestDto>> GetRequestAsync(
        Guid userId,
        Guid requestId,
        CancellationToken cancellationToken = default);

    Task<Result<MusicRequestListResponseDto>> GetUserRequestsAsync(
        Guid userId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);
}
