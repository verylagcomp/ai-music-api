using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MusicGenBot.Core.Entities;
using MusicGenBot.Core.Enums;
using MusicGenBot.Core.Interfaces;

namespace MusicGenBot.Api.BackgroundServices;

public class MusicRequestProcessorService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MusicProcessingOptions _options;
    private readonly ILogger<MusicRequestProcessorService> _logger;

    public MusicRequestProcessorService(
        IServiceScopeFactory scopeFactory,
        IOptions<MusicProcessingOptions> options,
        ILogger<MusicRequestProcessorService> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using (var scope = _scopeFactory.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IMusicRequestRepository>();
            var resetCount = await repository.ResetProcessingToNewAsync(stoppingToken);

            if (resetCount > 0)
                _logger.LogWarning("Reset {Count} stuck Processing requests back to New on startup", resetCount);
            else
                _logger.LogInformation("No stuck Processing requests found on startup");
        }

        var pollingInterval = TimeSpan.FromSeconds(Math.Max(1, _options.PollingIntervalSeconds));
        using var timer = new PeriodicTimer(pollingInterval);

        await RunCycleAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;

                await RunCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled exception in music processing loop");
            }
        }
    }

    private async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        MusicRequest? claimedRequest = null;
        IMusicRequestRepository? repository = null;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            repository = scope.ServiceProvider.GetRequiredService<IMusicRequestRepository>();
            var elevenLabsClient = scope.ServiceProvider.GetRequiredService<IElevenLabsClient>();

            var newRequests = await repository.GetNewRequestsAsync(cancellationToken);
            var request = newRequests.FirstOrDefault();

            if (request is null)
                return;

            var claimed = await repository.TryClaimRequestAsync(request.Id, cancellationToken);
            if (!claimed)
            {
                _logger.LogDebug("Failed to claim request {RequestId} — skipping", request.Id);
                return;
            }

            claimedRequest = request;

            _logger.LogInformation("Processing music request {RequestId}", request.Id);

            var result = await elevenLabsClient.GenerateMusicAsync(request.Prompt, request.DurationSeconds, cancellationToken);

            if (result.IsSuccess)
            {
                var fileName = $"{request.Id}.mp3";
                var filePath = Path.Combine(_options.FileStoragePath, fileName);

                Directory.CreateDirectory(_options.FileStoragePath);
                await File.WriteAllBytesAsync(filePath, result.Value, cancellationToken);

                request.GeneratedFileName = fileName;
                request.Status = RequestStatus.Done;
                request.ProcessedAt = DateTime.UtcNow;

                _logger.LogInformation("Request {RequestId} completed — file saved to {FilePath}", request.Id, filePath);
            }
            else
            {
                request.Status = RequestStatus.Error;
                var rawError = string.Join("; ", result.Errors.Select(e => e.Message));
                request.ErrorReason = "Music generation failed. Please try again later.";
                request.ProcessedAt = DateTime.UtcNow;

                _logger.LogError("Request {RequestId} failed: {RawError}", request.Id, rawError);
            }

            await repository.UpdateAsync(request, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception while processing a request cycle");

            if (claimedRequest is not null && repository is not null)
            {
                try
                {
                    claimedRequest.Status = RequestStatus.Error;
                    claimedRequest.ErrorReason = ex.Message;
                    claimedRequest.ProcessedAt = DateTime.UtcNow;
                    await repository.UpdateAsync(claimedRequest, CancellationToken.None);
                }
                catch (Exception updateEx)
                {
                    _logger.LogError(updateEx, "Failed to mark request {RequestId} as Error after unhandled exception", claimedRequest.Id);
                }
            }
        }
    }
}
