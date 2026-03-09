using System.ComponentModel.DataAnnotations;

namespace MusicGenBot.Api.DTO;

public class RegisterRequestDto
{
    [Required]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    public string Password { get; set; } = string.Empty;
}
