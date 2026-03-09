using FluentResults;

namespace MusicGenBot.Api.Services;

public interface IAuthService
{
    Task<Result<string>> RegisterAsync(string email, string password, CancellationToken cancellationToken = default);
    Task<Result<string>> LoginAsync(string email, string password, CancellationToken cancellationToken = default);
}
