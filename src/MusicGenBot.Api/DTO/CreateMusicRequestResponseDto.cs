namespace MusicGenBot.Api.DTO;

public class CreateMusicRequestResponseDto
{
    public Guid RequestId { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}
