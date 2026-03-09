using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MusicGenBot.Api.BackgroundServices;
using MusicGenBot.Api.DTO;

namespace MusicGenBot.Api.Controllers;

[ApiController]
[Route("api/music/files")]
[Authorize]
public class MusicFilesController : ControllerBase
{
    private readonly MusicProcessingOptions _processingOptions;
    private readonly ILogger<MusicFilesController> _logger;

    public MusicFilesController(IOptions<MusicProcessingOptions> processingOptions, ILogger<MusicFilesController> logger)
    {
        _processingOptions = processingOptions.Value;
        _logger = logger;
    }

    [HttpGet("{fileName}")]
    public IActionResult Download(string fileName)
    {
        var sanitizedFileName = Path.GetFileName(fileName);
        var filePath = Path.Combine(_processingOptions.FileStoragePath, sanitizedFileName);

        if (!System.IO.File.Exists(filePath))
        {
            _logger.LogWarning("Download requested for missing file {FileName}", sanitizedFileName);
            return NotFound(new ErrorResponseDto { Error = "File not found" });
        }

        _logger.LogInformation("Serving audio file {FileName}", sanitizedFileName);
        return PhysicalFile(filePath, "audio/mpeg");
    }
}
