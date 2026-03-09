using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MusicGenBot.Api.DTO;
using MusicGenBot.Api.Services;

namespace MusicGenBot.Api.Controllers;

[ApiController]
[Route("api/auth")]
[AllowAnonymous]
public class AuthController : ControllerBase
{
    private readonly IAuthService _authService;
    private readonly ILogger<AuthController> _logger;

    public AuthController(IAuthService authService, ILogger<AuthController> logger)
    {
        _authService = authService;
        _logger = logger;
    }

    [HttpPost("register")]
    public async Task<IActionResult> RegisterAsync(
        [FromBody] RegisterRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var result = await _authService.RegisterAsync(request.Email, request.Password, cancellationToken);

        if (result.IsSuccess)
        {
            _logger.LogInformation("User registered with email {Email}", request.Email);
            return Ok(new AuthResponseDto { Token = result.Value });
        }

        _logger.LogWarning("Registration failed for email {Email}: {Error}", request.Email, result.Errors[0].Message);
        return BadRequest(new ErrorResponseDto { Error = result.Errors[0].Message });
    }

    [HttpPost("login")]
    public async Task<IActionResult> LoginAsync(
        [FromBody] LoginRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var result = await _authService.LoginAsync(request.Email, request.Password, cancellationToken);

        if (result.IsSuccess)
        {
            _logger.LogInformation("User logged in with email {Email}", request.Email);
            return Ok(new AuthResponseDto { Token = result.Value });
        }

        _logger.LogWarning("Login failed for email {Email}", request.Email);
        return Unauthorized(new ErrorResponseDto { Error = result.Errors[0].Message });
    }
}
