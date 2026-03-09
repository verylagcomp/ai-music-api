using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MusicGenBot.Core.Interfaces;

namespace MusicGenBot.Integrations.ElevenLabs.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddElevenLabsIntegration(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<ElevenLabsOptions>(configuration.GetSection("ElevenLabs"));

        services.AddHttpClient<IElevenLabsClient, ElevenLabsClient>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<ElevenLabsOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
            client.DefaultRequestHeaders.Add("xi-api-key", options.ApiKey);
            client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        });

        return services;
    }
}
