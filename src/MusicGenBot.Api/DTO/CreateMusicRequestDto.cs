using System.ComponentModel.DataAnnotations;

namespace MusicGenBot.Api.DTO;

public class CreateMusicRequestDto
{
    [Required]
    public string Prompt { get; set; } = string.Empty;

    public int? DurationSeconds { get; set; }
}
