using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MusicGenBot.Api.DTO;
using MusicGenBot.Api.Services;

namespace MusicGenBot.Api.Controllers;

[ApiController]
[Route("api/music/requests")]
[Authorize]
public class MusicRequestsController : ControllerBase
{
    private readonly IMusicService _musicService;
    private readonly ILogger<MusicRequestsController> _logger;

    public MusicRequestsController(IMusicService musicService, ILogger<MusicRequestsController> logger)
    {
        _musicService = musicService;
        _logger = logger;
    }

    [HttpPost]
    public async Task<IActionResult> CreateAsync(
        [FromBody] CreateMusicRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(new ErrorResponseDto { Error = "Invalid token" });

        var result = await _musicService.CreateRequestAsync(
            userId,
            request.Prompt,
            request.DurationSeconds,
            cancellationToken);

        if (result.IsFailed)
        {
            _logger.LogWarning("Music request creation failed for user {UserId}: {Error}", userId, result.Errors[0].Message);
            return BadRequest(new ErrorResponseDto { Error = result.Errors[0].Message });
        }

        _logger.LogInformation("Music request {RequestId} created for user {UserId}", result.Value.RequestId, userId);
        return CreatedAtAction(
            nameof(GetByIdAsync),
            new { id = result.Value.RequestId },
            result.Value);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(new ErrorResponseDto { Error = "Invalid token" });

        var result = await _musicService.GetRequestAsync(userId, id, cancellationToken);

        if (result.IsFailed)
        {
            _logger.LogDebug("Music request {RequestId} not found for user {UserId}", id, userId);
            return NotFound(new ErrorResponseDto { Error = result.Errors[0].Message });
        }

        _logger.LogInformation("Music request {RequestId} polled by user {UserId} — status {Status}", id, userId, result.Value.Status);
        return Ok(result.Value);
    }

    [HttpGet]
    public async Task<IActionResult> GetListAsync(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(new ErrorResponseDto { Error = "Invalid token" });

        var result = await _musicService.GetUserRequestsAsync(userId, page, pageSize, cancellationToken);

        if (result.IsFailed)
        {
            _logger.LogWarning("Failed to list music requests for user {UserId}: {Error}", userId, result.Errors[0].Message);
            return BadRequest(new ErrorResponseDto { Error = result.Errors[0].Message });
        }

        _logger.LogInformation("Listed music requests for user {UserId} — page {Page}, total {TotalCount}", userId, page, result.Value.TotalCount);
        return Ok(result.Value);
    }

    private bool TryGetUserId(out Guid userId)
    {
        var claim = User.FindFirst("UserId");
        if (claim is not null && Guid.TryParse(claim.Value, out userId))
            return true;
        userId = default;
        return false;
    }
}
