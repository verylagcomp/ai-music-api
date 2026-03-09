using System.Net.Http.Json;
using FluentResults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MusicGenBot.Core.Interfaces;

namespace MusicGenBot.Integrations.ElevenLabs;

public class ElevenLabsClient : IElevenLabsClient
{
    private readonly HttpClient _httpClient;
    private readonly ElevenLabsOptions _options;
    private readonly ILogger<ElevenLabsClient> _logger;

    public ElevenLabsClient(HttpClient httpClient, IOptions<ElevenLabsOptions> options, ILogger<ElevenLabsClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<Result<byte[]>> GenerateMusicAsync(string prompt, int durationSeconds, CancellationToken cancellationToken = default)
    {
        var requestBody = new
        {
            model_id = _options.ModelId,
            prompt = prompt,
            duration = durationSeconds
        };

        cancellationToken.ThrowIfCancellationRequested();

        _logger.LogInformation("Sending music generation request — prompt length {PromptLength} chars, duration {DurationSeconds}s", prompt.Length, durationSeconds);

        using var response = await _httpClient.PostAsJsonAsync("music/generate", requestBody, cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            _logger.LogInformation("Music generation succeeded — response size {SizeBytes} bytes", bytes.Length);
            return Result.Ok(bytes);
        }

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        var truncatedBody = responseBody.Length > 500 ? responseBody[..500] : responseBody;
        _logger.LogError("Music generation failed — status {StatusCode}, response: {ResponseBody}", (int)response.StatusCode, truncatedBody);
        return Result.Fail($"ElevenLabs API error {(int)response.StatusCode}: {responseBody}");
    }
}
