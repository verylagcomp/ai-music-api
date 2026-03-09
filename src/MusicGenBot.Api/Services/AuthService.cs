using FluentResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MusicGenBot.Api.Auth;
using MusicGenBot.Core.Entities;
using MusicGenBot.Core.Interfaces;

namespace MusicGenBot.Api.Services;

public class AuthService : IAuthService
{
    private const string InvalidCredentialsError = "Invalid email or password.";

    private readonly IUserRepository _userRepository;
    private readonly ITokenService _tokenService;
    private readonly IPasswordHasher<User> _passwordHasher;

    public AuthService(
        IUserRepository userRepository,
        ITokenService tokenService,
        IPasswordHasher<User> passwordHasher)
    {
        _userRepository = userRepository;
        _tokenService = tokenService;
        _passwordHasher = passwordHasher;
    }

    public async Task<Result<string>> RegisterAsync(string email, string password, CancellationToken cancellationToken = default)
    {
        email = email.Trim().ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(email))
            return Result.Fail("Email is required.");

        if (string.IsNullOrWhiteSpace(password))
            return Result.Fail("Password is required.");

        if (password.Length < 6)
            return Result.Fail("Password must be at least 6 characters.");

        if (password.Length > 128)
            return Result.Fail("Password must not exceed 128 characters.");

        var existing = await _userRepository.GetByEmailAsync(email, cancellationToken);
        if (existing is not null)
            return Result.Fail("Email is already taken.");

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            Role = "User",
            CreatedAt = DateTime.UtcNow,
        };

        user.PasswordHash = _passwordHasher.HashPassword(user, password);

        try
        {
            await _userRepository.CreateAsync(user, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("unique", StringComparison.OrdinalIgnoreCase) == true
                                        || ex.InnerException?.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) == true)
        {
            return Result.Fail("Email is already taken.");
        }

        return Result.Ok(_tokenService.GenerateToken(user));
    }

    public async Task<Result<string>> LoginAsync(string email, string password, CancellationToken cancellationToken = default)
    {
        email = email.Trim().ToLowerInvariant();

        var user = await _userRepository.GetByEmailAsync(email, cancellationToken);
        if (user is null)
            return Result.Fail(InvalidCredentialsError);

        var verificationResult = _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (verificationResult == PasswordVerificationResult.Failed)
            return Result.Fail(InvalidCredentialsError);

        return Result.Ok(_tokenService.GenerateToken(user));
    }
}
