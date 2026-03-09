namespace MusicGenBot.Api.DTO;

public class MusicRequestDto
{
    public Guid RequestId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? DownloadUrl { get; set; }
    public string? ErrorReason { get; set; }
    public DateTime? ProcessedAt { get; set; }
}
