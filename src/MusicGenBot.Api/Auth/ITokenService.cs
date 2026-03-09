using MusicGenBot.Core.Entities;

namespace MusicGenBot.Api.Auth;

public interface ITokenService
{
    string GenerateToken(User user);
}
