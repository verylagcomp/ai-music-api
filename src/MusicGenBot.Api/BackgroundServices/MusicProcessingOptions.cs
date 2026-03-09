namespace MusicGenBot.Api.BackgroundServices;

public class MusicProcessingOptions
{
    public int PollingIntervalSeconds { get; set; } = 10;
    public string FileStoragePath { get; set; } = string.Empty;
    public int DefaultDurationSeconds { get; set; } = 30;
}
