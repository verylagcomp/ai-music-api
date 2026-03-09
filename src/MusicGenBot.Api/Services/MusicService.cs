using FluentResults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MusicGenBot.Api.BackgroundServices;
using MusicGenBot.Api.DTO;
using MusicGenBot.Core.Entities;
using MusicGenBot.Core.Enums;
using MusicGenBot.Core.Interfaces;

namespace MusicGenBot.Api.Services;

public class MusicService : IMusicService
{
    private readonly IMusicRequestRepository _repository;
    private readonly MusicProcessingOptions _processingOptions;
    private readonly ILogger<MusicService> _logger;

    public MusicService(
        IMusicRequestRepository repository,
        IOptions<MusicProcessingOptions> processingOptions,
        ILogger<MusicService> logger)
    {
        _repository = repository;
        _processingOptions = processingOptions.Value;
        _logger = logger;
    }

    public async Task<Result<CreateMusicRequestResponseDto>> CreateRequestAsync(
        Guid userId,
        string prompt,
        int? durationSeconds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return Result.Fail("Prompt is required");

        if (prompt.Length > 2000)
            return Result.Fail("Prompt must not exceed 2000 characters");

        var effectiveDuration = durationSeconds ?? _processingOptions.DefaultDurationSeconds;

        if (effectiveDuration < 1 || effectiveDuration > 120)
            return Result.Fail("DurationSeconds must be between 1 and 120");

        var request = new MusicRequest
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Prompt = prompt,
            DurationSeconds = effectiveDuration,
            Status = RequestStatus.New,
            CreatedAt = DateTime.UtcNow,
        };

        var created = await _repository.CreateAsync(request, cancellationToken);

        _logger.LogInformation("Music request {RequestId} created for user {UserId}", created.Id, userId);

        return Result.Ok(new CreateMusicRequestResponseDto
        {
            RequestId = created.Id,
            Status = created.Status.ToString(),
            CreatedAt = created.CreatedAt,
        });
    }

    public async Task<Result<MusicRequestDto>> GetRequestAsync(
        Guid userId,
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        var request = await _repository.GetByIdAsync(requestId, cancellationToken);

        if (request is null || request.UserId != userId)
            return Result.Fail("Not found");

        return Result.Ok(MapToDto(request));
    }

    public async Task<Result<MusicRequestListResponseDto>> GetUserRequestsAsync(
        Guid userId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (page < 1)
            page = 1;

        pageSize = Math.Clamp(pageSize, 1, 50);

        var (items, totalCount) = await _repository.GetByUserIdPagedAsync(userId, page, pageSize, cancellationToken);

        return Result.Ok(new MusicRequestListResponseDto
        {
            Items = items.Select(MapToDto).ToList(),
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
        });
    }

    private static MusicRequestDto MapToDto(MusicRequest request)
    {
        var dto = new MusicRequestDto
        {
            RequestId = request.Id,
            Status = request.Status.ToString(),
            Prompt = request.Prompt,
            DurationSeconds = request.DurationSeconds,
            CreatedAt = request.CreatedAt,
            ProcessedAt = request.ProcessedAt,
        };

        if (request.Status == RequestStatus.Done && request.GeneratedFileName is not null)
            dto.DownloadUrl = $"/api/music/files/{request.GeneratedFileName}";

        if (request.Status == RequestStatus.Error)
            dto.ErrorReason = request.ErrorReason;

        return dto;
    }
}
