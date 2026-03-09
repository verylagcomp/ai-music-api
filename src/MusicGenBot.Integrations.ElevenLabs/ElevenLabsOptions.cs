namespace MusicGenBot.Integrations.ElevenLabs;

public class ElevenLabsOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 120;
    public string ModelId { get; set; } = "eleven_monolingual_v1";
    public int DefaultDurationSeconds { get; set; } = 30;
}
