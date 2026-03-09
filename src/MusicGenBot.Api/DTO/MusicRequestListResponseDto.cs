namespace MusicGenBot.Api.DTO;

public class MusicRequestListResponseDto
{
    public List<MusicRequestDto> Items { get; set; } = new();
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
}
