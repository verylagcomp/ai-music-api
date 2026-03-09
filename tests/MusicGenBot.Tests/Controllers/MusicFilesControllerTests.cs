using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicGenBot.Api.BackgroundServices;
using MusicGenBot.Api.Controllers;

namespace MusicGenBot.Tests.Controllers;

/// <summary>
/// Tests for MusicFilesController — the HTTP endpoint that serves generated audio files.
///
/// Acceptance criteria covered:
///   AC #22 — GET /api/music/files/{fileName} for an existing file returns 200 with audio/mpeg
///   AC #23 — GET /api/music/files/{fileName} for a non-existent file returns 404
///   AC #24 — GET /api/music/files/../../etc/passwd returns 404 and does not escape the storage directory
///   AC #25 — The endpoint requires authentication (controller has [Authorize])
///
/// Strategy:
///   MusicFilesController is tested by constructing it directly with a real IOptions<MusicProcessingOptions>
///   that points to a temporary directory created per-test. For tests that require a real file,
///   the file is created in the temp directory before the controller is invoked. This approach
///   tests the actual Path.GetFileName() sanitisation behaviour, not a mock of it.
///   Temp directories are cleaned up in test teardown via IDisposable.
/// </summary>
public class MusicFilesControllerTests : IDisposable
{
    // -------------------------------------------------------------------------
    // Temporary directory management
    // -------------------------------------------------------------------------

    /// <summary>
    /// A unique temporary directory for each test instance. Using one directory per
    /// test class instance keeps tests isolated when run in parallel.
    /// </summary>
    private readonly string _tempDirectory;

    public MusicFilesControllerTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "MusicFilesControllerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    // -------------------------------------------------------------------------
    // Shared helpers
    // -------------------------------------------------------------------------

    private MusicFilesController BuildController(string? fileStoragePath = null)
    {
        var options = Options.Create(new MusicProcessingOptions
        {
            FileStoragePath = fileStoragePath ?? _tempDirectory,
            PollingIntervalSeconds = 10,
        });

        var controller = new MusicFilesController(options, NullLogger<MusicFilesController>.Instance);

        var claims = new[] { new System.Security.Claims.Claim("UserId", Guid.NewGuid().ToString()) };
        var identity = new System.Security.Claims.ClaimsIdentity(claims, "TestAuth");
        var principal = new System.Security.Claims.ClaimsPrincipal(identity);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal },
        };

        return controller;
    }

    /// <summary>
    /// Creates a real file inside the temp directory and returns its name (not the full path).
    /// Used by tests that need an actually-existing file on disk.
    /// </summary>
    private string CreateTestAudioFile(string fileName = "test-track.mp3")
    {
        var fullPath = Path.Combine(_tempDirectory, fileName);
        File.WriteAllBytes(fullPath, new byte[] { 0xFF, 0xFB, 0x90, 0x00 }); // minimal MP3 header bytes
        return fileName;
    }

    // -------------------------------------------------------------------------
    // DownloadAsync — happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #22: When the requested file exists in the configured storage directory,
    /// the controller must return a PhysicalFileResult with Content-Type audio/mpeg and
    /// status 200. The controller must not return a stream — it must use PhysicalFile so
    /// ASP.NET Core handles range requests correctly.
    /// </summary>
    [Fact]
    public void DownloadAsync_ForExistingFile_ReturnsPhysicalFileWithAudioMpeg()
    {
        var fileName = CreateTestAudioFile("existing-track.mp3");
        var controller = BuildController();

        var actionResult = controller.Download(fileName);

        var physicalFile = actionResult.Should().BeOfType<PhysicalFileResult>().Subject;
        physicalFile.ContentType.Should().Be("audio/mpeg",
            "all generated files are MP3 audio and must be served with the correct MIME type (AC #22)");
    }

    /// <summary>
    /// AC #22: The PhysicalFileResult must point to the file inside the configured
    /// FileStoragePath, not some other location.
    /// </summary>
    [Fact]
    public void DownloadAsync_ForExistingFile_PhysicalFilePathIsInsideStorageDirectory()
    {
        var fileName = CreateTestAudioFile("track-to-verify-path.mp3");
        var controller = BuildController();

        var actionResult = controller.Download(fileName);

        var physicalFile = actionResult.Should().BeOfType<PhysicalFileResult>().Subject;
        physicalFile.FileName.Should().StartWith(_tempDirectory,
            "the physical file path must be within the configured storage directory");
        physicalFile.FileName.Should().EndWith(fileName,
            "the physical file path must end with the requested file name");
    }

    // -------------------------------------------------------------------------
    // DownloadAsync — file not found
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #23: When the file name resolves to a path that does not exist on disk,
    /// the controller must return 404 Not Found — not a 500 or an empty body.
    /// </summary>
    [Fact]
    public void DownloadAsync_ForNonExistentFile_ReturnsNotFound()
    {
        var controller = BuildController();

        var actionResult = controller.Download("this-file-does-not-exist.mp3");

        actionResult.Should().BeAssignableTo<ObjectResult>()
            .Which.StatusCode.Should().Be(404,
                "a missing audio file must return 404 Not Found, not a 500 error (AC #23)");
    }

    // -------------------------------------------------------------------------
    // DownloadAsync — path traversal prevention (AC #24)
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #24: A fileName of "../../etc/passwd" must not cause the controller to serve a
    /// file outside the configured storage directory. After Path.GetFileName() sanitisation,
    /// the traversal sequences are stripped. If the resulting name does not exist in the
    /// storage directory, the controller must return 404. This test verifies that no file
    /// is served — not that a specific sanitisation method is used.
    /// </summary>
    [Fact]
    public void DownloadAsync_WithPathTraversalAttempt_ReturnsNotFound()
    {
        // The traversal attempt tries to escape the storage directory.
        // Path.GetFileName() strips path components, leaving only "passwd" or similar.
        // Since "passwd" does not exist in _tempDirectory, the result must be 404.
        const string traversalAttempt = "../../etc/passwd";
        var controller = BuildController();

        var actionResult = controller.Download(traversalAttempt);

        actionResult.Should().BeAssignableTo<ObjectResult>()
            .Which.StatusCode.Should().Be(404,
            "a path traversal attempt must return 404 — the controller must sanitise fileName " +
            "with Path.GetFileName() before resolving it within the storage directory (AC #24)");
    }

    /// <summary>
    /// AC #24: A Windows-style path traversal using backslashes must also be blocked.
    /// Path.GetFileName() strips directory separators on all platforms.
    /// </summary>
    [Fact]
    public void DownloadAsync_WithWindowsStylePathTraversalAttempt_ReturnsNotFound()
    {
        const string windowsTraversal = @"..\..\..\Windows\System32\drivers\etc\hosts";
        var controller = BuildController();

        var actionResult = controller.Download(windowsTraversal);

        actionResult.Should().BeAssignableTo<ObjectResult>()
            .Which.StatusCode.Should().Be(404,
            "Windows-style path traversal must also be sanitised and return 404 (AC #24)");
    }

    /// <summary>
    /// AC #24 (regression): A legitimate file placed inside the storage directory must still
    /// be accessible after the sanitisation step. The sanitisation must strip traversal
    /// sequences but must NOT strip a normal filename. This guards against over-sanitisation
    /// that would break valid downloads.
    /// </summary>
    [Fact]
    public void DownloadAsync_WithLegitimateFileNameAfterSanitisation_ServesFile()
    {
        // Create a file whose name happens to have no path separators — a normal MP3.
        var fileName = CreateTestAudioFile($"{Guid.NewGuid():N}.mp3");
        var controller = BuildController();

        var actionResult = controller.Download(fileName);

        actionResult.Should().BeOfType<PhysicalFileResult>(
            "a legitimate file name must still be served after path sanitisation — " +
            "the guard must not block valid downloads");
    }

    /// <summary>
    /// AC #24 (boundary): An attacker might place a file named "passwd" inside the storage
    /// directory itself. In that case, the controller IS allowed to serve it, because the
    /// file is legitimately within the storage directory. This test documents the accepted
    /// risk (spec Accepted Risk #1): any authenticated user can download any file in the
    /// storage directory by guessing the name.
    /// </summary>
    [Fact]
    public void DownloadAsync_WithTraversalStrippedToExistingFileName_ServesFile()
    {
        // Create a file named "passwd" inside the STORAGE directory (not /etc/).
        var fileName = CreateTestAudioFile("passwd");

        // The traversal attempt ../../etc/passwd strips to "passwd" via Path.GetFileName().
        // Since "passwd" EXISTS in _tempDirectory, the controller must serve it.
        var controller = BuildController();

        var actionResult = controller.Download("../../etc/passwd");

        // After sanitisation the controller tries _tempDirectory/passwd — which exists.
        // It must serve it rather than returning 404.
        actionResult.Should().BeOfType<PhysicalFileResult>(
            "Path.GetFileName('../../etc/passwd') yields 'passwd'; " +
            "if 'passwd' exists inside the storage directory, it must be served — " +
            "this is the documented accepted risk for V1 (spec Accepted Risk #1)");
    }

    // -------------------------------------------------------------------------
    // Auth enforcement — AC #25
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #25: The file download endpoint must require authentication. The enforcement
    /// mechanism in ASP.NET Core is the [Authorize] attribute applied at the controller level.
    /// A controller without [Authorize] would serve audio files to unauthenticated callers,
    /// violating the spec. This test verifies the attribute is present so that JWT middleware
    /// will return 401 for requests without a valid Bearer token.
    /// </summary>
    [Fact]
    public void MusicFilesController_HasAuthorizeAttribute()
    {
        typeof(MusicFilesController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .Should().NotBeEmpty(
                "the file download endpoint must require authentication per AC #25 — " +
                "a missing [Authorize] attribute would allow unauthenticated file downloads");
    }
}
