using MusicGenBot.Core.Enums;

namespace MusicGenBot.Core.Entities;

public class MusicRequest
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Prompt { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public RequestStatus Status { get; set; }
    public string? GeneratedFileName { get; set; }
    public string? ErrorReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }

    public User User { get; set; } = null!;
}
