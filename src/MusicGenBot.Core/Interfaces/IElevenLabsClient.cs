using FluentResults;

namespace MusicGenBot.Core.Interfaces;

public interface IElevenLabsClient
{
    Task<Result<byte[]>> GenerateMusicAsync(string prompt, int durationSeconds, CancellationToken cancellationToken = default);
}
