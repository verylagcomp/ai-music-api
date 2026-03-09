using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MusicGenBot.Api.BackgroundServices;
using MusicGenBot.Api.Services;
using MusicGenBot.Core.Entities;
using MusicGenBot.Core.Enums;
using MusicGenBot.Core.Interfaces;

namespace MusicGenBot.Tests.Services;

/// <summary>
/// Tests for MusicService — the application service that orchestrates music request creation,
/// retrieval, and listing.
///
/// Acceptance criteria covered:
///   AC #12 — CreateRequestAsync with valid prompt returns success DTO with Status="New"
///   AC #13 — Created request is persisted with Status=New
///   AC #14 — CreateRequestAsync with empty prompt returns failed Result
///   AC #15 — CreateRequestAsync with durationSeconds less than 1 returns failed Result
///   AC #15 — CreateRequestAsync with durationSeconds greater than 120 returns failed Result
///   AC #16 — CreateRequestAsync with null durationSeconds uses ElevenLabsOptions.DefaultDurationSeconds
///   AC #17 — GetRequestAsync for existing request owned by user returns success with DTO
///   AC #18 — GetRequestAsync for request owned by different user returns failed Result
///   AC #19 — GetRequestAsync for non-existent ID returns failed Result
///   AC #20 — GetRequestAsync when status is Done includes DownloadUrl
///   AC #21 — GetRequestAsync when status is Error includes ErrorReason
///   AC #26 — GetUserRequestsAsync returns paginated results
///   AC #27 — GetUserRequestsAsync respects pageSize
///   AC #28 — GetUserRequestsAsync clamps pageSize greater than 50 to 50
///   AC #29 — GetUserRequestsAsync only returns requests for the given user
///   AC #50 — Responses use DTOs, not EF entities
///
/// Strategy:
///   MusicService is tested by constructing it directly with a mocked IMusicRequestRepository
///   and real IOptions<ElevenLabsOptions>. Tests verify the FluentResults outcome and the
///   shape of the returned DTOs. No EF entities are asserted on directly in response assertions.
/// </summary>
public class MusicServiceTests
{
    // -------------------------------------------------------------------------
    // Shared helpers
    // -------------------------------------------------------------------------

    private static IOptions<MusicProcessingOptions> BuildMusicProcessingOptions(int defaultDurationSeconds = 30)
        => Options.Create(new MusicProcessingOptions
        {
            FileStoragePath = string.Empty,
            DefaultDurationSeconds = defaultDurationSeconds,
        });

    private static MusicService BuildService(
        Mock<IMusicRequestRepository> repositoryMock,
        IOptions<MusicProcessingOptions>? processingOptions = null)
        => new(repositoryMock.Object, processingOptions ?? BuildMusicProcessingOptions(), NullLogger<MusicService>.Instance);

    /// <summary>
    /// Returns a MusicRequest entity simulating a persisted record. Tests can customise
    /// status, userId, fileName, and errorReason to exercise different lifecycle states.
    /// </summary>
    private static MusicRequest BuildMusicRequest(
        Guid? id = null,
        Guid? userId = null,
        string prompt = "An upbeat electronic track",
        int durationSeconds = 30,
        RequestStatus status = RequestStatus.New,
        string? generatedFileName = null,
        string? errorReason = null,
        DateTime? processedAt = null)
        => new()
        {
            Id = id ?? Guid.NewGuid(),
            UserId = userId ?? Guid.NewGuid(),
            Prompt = prompt,
            DurationSeconds = durationSeconds,
            Status = status,
            GeneratedFileName = generatedFileName,
            ErrorReason = errorReason,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            ProcessedAt = processedAt,
            User = new User { Id = userId ?? Guid.NewGuid(), Email = "user@example.com", PasswordHash = "hash", CreatedAt = DateTime.UtcNow },
        };

    // -------------------------------------------------------------------------
    // CreateRequestAsync — happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #12: CreateRequestAsync with a valid prompt and explicit durationSeconds must return
    /// a successful Result containing a DTO whose Status is "New". The requestId in the DTO
    /// must be a non-empty Guid.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithValidPromptAndDuration_ReturnsSuccessWithNewStatus()
    {
        var userId = Guid.NewGuid();
        var repositoryMock = new Mock<IMusicRequestRepository>();

        repositoryMock
            .Setup(r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MusicRequest req, CancellationToken _) => req);

        var service = BuildService(repositoryMock);

        var result = await service.CreateRequestAsync(userId, "An upbeat electronic track", 30);

        result.IsSuccess.Should().BeTrue("valid prompt and duration should produce a successful result");
        result.Value.RequestId.Should().NotBeEmpty("the returned DTO must carry the new request's ID");
        result.Value.Status.Should().Be("New", "all newly created requests start in New status");
        result.Value.CreatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5),
            "CreatedAt must be set to approximately the current time");
    }

    /// <summary>
    /// AC #13: CreateRequestAsync must persist a MusicRequest entity with Status=New via the
    /// repository. This confirms the record actually reaches the database layer.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithValidInput_PersistsRequestWithStatusNew()
    {
        var userId = Guid.NewGuid();
        var repositoryMock = new Mock<IMusicRequestRepository>();
        MusicRequest? capturedRequest = null;

        repositoryMock
            .Setup(r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .Callback<MusicRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync((MusicRequest req, CancellationToken _) => req);

        var service = BuildService(repositoryMock);

        await service.CreateRequestAsync(userId, "A calm piano melody", 60);

        repositoryMock.Verify(
            r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "the service must persist the request exactly once");

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Status.Should().Be(RequestStatus.New,
            "the persisted entity must have Status=New (AC #13)");
        capturedRequest.UserId.Should().Be(userId,
            "the persisted entity must be associated with the correct user");
        capturedRequest.Prompt.Should().Be("A calm piano melody");
    }

    // -------------------------------------------------------------------------
    // CreateRequestAsync — validation failures
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #14: An empty string prompt must return a failed Result without touching the repository.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithEmptyPrompt_ReturnsFailedResult()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        var service = BuildService(repositoryMock);

        var result = await service.CreateRequestAsync(Guid.NewGuid(), string.Empty, 30);

        result.IsFailed.Should().BeTrue("an empty prompt is not valid for music generation");
        repositoryMock.Verify(
            r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "nothing must be persisted when the prompt is empty");
    }

    /// <summary>
    /// AC #14: A whitespace-only prompt must also return a failed Result.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithWhitespacePrompt_ReturnsFailedResult()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        var service = BuildService(repositoryMock);

        var result = await service.CreateRequestAsync(Guid.NewGuid(), "   ", 30);

        result.IsFailed.Should().BeTrue("a whitespace-only prompt is not valid input");
        repositoryMock.Verify(
            r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// AC #15: durationSeconds of 0 (less than the minimum of 1) must return a failed Result.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithDurationZero_ReturnsFailedResult()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        var service = BuildService(repositoryMock);

        var result = await service.CreateRequestAsync(Guid.NewGuid(), "Valid prompt", 0);

        result.IsFailed.Should().BeTrue("durationSeconds=0 is below the minimum of 1");
        repositoryMock.Verify(
            r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// AC #15: A negative durationSeconds must return a failed Result.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithNegativeDuration_ReturnsFailedResult()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        var service = BuildService(repositoryMock);

        var result = await service.CreateRequestAsync(Guid.NewGuid(), "Valid prompt", -1);

        result.IsFailed.Should().BeTrue("negative durationSeconds is below the minimum of 1");
    }

    /// <summary>
    /// AC #15: durationSeconds of 121 (one above the maximum of 120) must return a failed Result.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithDuration121_ReturnsFailedResult()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        var service = BuildService(repositoryMock);

        var result = await service.CreateRequestAsync(Guid.NewGuid(), "Valid prompt", 121);

        result.IsFailed.Should().BeTrue("durationSeconds=121 exceeds the maximum of 120");
        repositoryMock.Verify(
            r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// AC #15: durationSeconds of exactly 120 (the maximum) must be accepted.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithDuration120_Succeeds()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();

        repositoryMock
            .Setup(r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MusicRequest req, CancellationToken _) => req);

        var service = BuildService(repositoryMock);

        var result = await service.CreateRequestAsync(Guid.NewGuid(), "Valid prompt", 120);

        result.IsSuccess.Should().BeTrue("durationSeconds=120 is at the maximum boundary and must be accepted");
    }

    /// <summary>
    /// AC #15: durationSeconds of exactly 1 (the minimum) must be accepted.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithDuration1_Succeeds()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();

        repositoryMock
            .Setup(r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MusicRequest req, CancellationToken _) => req);

        var service = BuildService(repositoryMock);

        var result = await service.CreateRequestAsync(Guid.NewGuid(), "Valid prompt", 1);

        result.IsSuccess.Should().BeTrue("durationSeconds=1 is at the minimum boundary and must be accepted");
    }

    /// <summary>
    /// AC #16: When durationSeconds is null, the service must use
    /// ElevenLabsOptions.DefaultDurationSeconds (30 by default). This is verified by
    /// inspecting what value gets persisted to the repository.
    /// </summary>
    [Fact]
    public async Task CreateRequestAsync_WithNullDuration_UsesElevenLabsDefaultDurationSeconds()
    {
        const int configuredDefault = 45;
        var repositoryMock = new Mock<IMusicRequestRepository>();
        MusicRequest? capturedRequest = null;

        repositoryMock
            .Setup(r => r.CreateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .Callback<MusicRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync((MusicRequest req, CancellationToken _) => req);

        var service = BuildService(repositoryMock, BuildMusicProcessingOptions(defaultDurationSeconds: configuredDefault));

        var result = await service.CreateRequestAsync(Guid.NewGuid(), "Valid prompt", null);

        result.IsSuccess.Should().BeTrue("null durationSeconds should succeed by falling back to the configured default");
        capturedRequest.Should().NotBeNull();
        capturedRequest!.DurationSeconds.Should().Be(configuredDefault,
            "the service must apply ElevenLabsOptions.DefaultDurationSeconds when durationSeconds is null (AC #16)");
    }

    // -------------------------------------------------------------------------
    // GetRequestAsync — happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #17: GetRequestAsync for an existing request owned by the authenticated user must
    /// return a success Result with a MusicRequestDto reflecting the current status.
    /// </summary>
    [Fact]
    public async Task GetRequestAsync_ForOwnedExistingRequest_ReturnsSuccessWithDto()
    {
        var userId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var storedRequest = BuildMusicRequest(id: requestId, userId: userId, status: RequestStatus.Processing);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        repositoryMock
            .Setup(r => r.GetByIdAsync(requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedRequest);

        var service = BuildService(repositoryMock);

        var result = await service.GetRequestAsync(userId, requestId);

        result.IsSuccess.Should().BeTrue("a request owned by the authenticated user must be accessible");
        result.Value.RequestId.Should().Be(requestId);
        result.Value.Status.Should().Be("Processing");
        result.Value.Prompt.Should().Be(storedRequest.Prompt);
        result.Value.DurationSeconds.Should().Be(storedRequest.DurationSeconds);
    }

    // -------------------------------------------------------------------------
    // GetRequestAsync — ownership and not-found failures
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #18: GetRequestAsync for a request that exists but belongs to a different user must
    /// return a failed Result. The service must NOT reveal whether the request exists at all
    /// (treat it as a 404, not a 403 — per spec).
    /// </summary>
    [Fact]
    public async Task GetRequestAsync_ForRequestOwnedByDifferentUser_ReturnsFailedResult()
    {
        var requestOwnerId = Guid.NewGuid();
        var callerUserId = Guid.NewGuid(); // a different user
        var requestId = Guid.NewGuid();

        var storedRequest = BuildMusicRequest(id: requestId, userId: requestOwnerId);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        repositoryMock
            .Setup(r => r.GetByIdAsync(requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedRequest);

        var service = BuildService(repositoryMock);

        var result = await service.GetRequestAsync(callerUserId, requestId);

        result.IsFailed.Should().BeTrue(
            "a request belonging to a different user must return a failed result to prevent enumeration (AC #18)");
    }

    /// <summary>
    /// AC #19: GetRequestAsync for an ID that does not exist in the database must return a
    /// failed Result. The caller should not be able to distinguish between "not found" and
    /// "not authorized".
    /// </summary>
    [Fact]
    public async Task GetRequestAsync_ForNonExistentId_ReturnsFailedResult()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        repositoryMock
            .Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MusicRequest?)null);

        var service = BuildService(repositoryMock);

        var result = await service.GetRequestAsync(Guid.NewGuid(), Guid.NewGuid());

        result.IsFailed.Should().BeTrue("a non-existent request ID must return a failed result (AC #19)");
    }

    // -------------------------------------------------------------------------
    // GetRequestAsync — status-specific DTO fields
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #20: When the request status is Done, the returned DTO must include a non-null
    /// DownloadUrl that points to /api/music/files/{fileName}.
    /// </summary>
    [Fact]
    public async Task GetRequestAsync_WhenStatusIsDone_DtoIncludesDownloadUrl()
    {
        var userId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        const string generatedFileName = "abc123.mp3";
        var storedRequest = BuildMusicRequest(
            id: requestId,
            userId: userId,
            status: RequestStatus.Done,
            generatedFileName: generatedFileName,
            processedAt: DateTime.UtcNow);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        repositoryMock
            .Setup(r => r.GetByIdAsync(requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedRequest);

        var service = BuildService(repositoryMock);

        var result = await service.GetRequestAsync(userId, requestId);

        result.IsSuccess.Should().BeTrue();
        result.Value.DownloadUrl.Should().NotBeNullOrEmpty(
            "a Done request must include a download URL so the client knows where to fetch the file (AC #20)");
        result.Value.DownloadUrl.Should().Contain(generatedFileName,
            "the download URL must reference the generated file name");
        result.Value.DownloadUrl.Should().StartWith("/api/music/files/",
            "the download URL must follow the pattern /api/music/files/{fileName} per spec AC #20");
    }

    /// <summary>
    /// AC #21: When the request status is Error, the returned DTO must include a non-null
    /// ErrorReason so the client can display why the generation failed.
    /// </summary>
    [Fact]
    public async Task GetRequestAsync_WhenStatusIsError_DtoIncludesErrorReason()
    {
        var userId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        const string errorReason = "Music generation failed. Please try again later.";
        var storedRequest = BuildMusicRequest(
            id: requestId,
            userId: userId,
            status: RequestStatus.Error,
            errorReason: errorReason,
            processedAt: DateTime.UtcNow);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        repositoryMock
            .Setup(r => r.GetByIdAsync(requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedRequest);

        var service = BuildService(repositoryMock);

        var result = await service.GetRequestAsync(userId, requestId);

        result.IsSuccess.Should().BeTrue();
        result.Value.ErrorReason.Should().Be(errorReason,
            "an Error request must expose the error reason stored during background processing (AC #21)");
        result.Value.DownloadUrl.Should().BeNull(
            "an Error request must not have a download URL since no file was produced");
    }

    /// <summary>
    /// AC #20: When the request status is Done, ProcessedAt must be non-null.
    /// </summary>
    [Fact]
    public async Task GetRequestAsync_WhenStatusIsDone_DtoIncludesProcessedAt()
    {
        var userId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var processedAt = DateTime.UtcNow.AddMinutes(-1);
        var storedRequest = BuildMusicRequest(
            id: requestId,
            userId: userId,
            status: RequestStatus.Done,
            generatedFileName: "track.mp3",
            processedAt: processedAt);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        repositoryMock
            .Setup(r => r.GetByIdAsync(requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedRequest);

        var service = BuildService(repositoryMock);

        var result = await service.GetRequestAsync(userId, requestId);

        result.IsSuccess.Should().BeTrue();
        result.Value.ProcessedAt.Should().NotBeNull(
            "ProcessedAt must be populated for a Done request");
    }

    // -------------------------------------------------------------------------
    // GetUserRequestsAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #26 + #27: GetUserRequestsAsync must return a paginated result. With pageSize=5
    /// and a repository returning 5 items out of 12 total, the DTO must reflect
    /// both the items and the totalCount.
    /// </summary>
    [Fact]
    public async Task GetUserRequestsAsync_WithPageSizeFive_ReturnsUpToFiveItems()
    {
        var userId = Guid.NewGuid();
        var items = Enumerable.Range(0, 5)
            .Select(_ => BuildMusicRequest(userId: userId))
            .ToList();

        var repositoryMock = new Mock<IMusicRequestRepository>();
        repositoryMock
            .Setup(r => r.GetByUserIdPagedAsync(userId, 1, 5, It.IsAny<CancellationToken>()))
            .ReturnsAsync((items, 12));

        var service = BuildService(repositoryMock);

        var result = await service.GetUserRequestsAsync(userId, page: 1, pageSize: 5);

        result.IsSuccess.Should().BeTrue();
        result.Value.Items.Should().HaveCount(5, "the service must return exactly what the repository provides");
        result.Value.TotalCount.Should().Be(12, "TotalCount must reflect the full count across all pages");
        result.Value.Page.Should().Be(1);
        result.Value.PageSize.Should().Be(5);
    }

    /// <summary>
    /// AC #28: A pageSize greater than 50 must be silently clamped to 50. The service must
    /// NOT return an error — it clamps rather than rejects.
    /// </summary>
    [Fact]
    public async Task GetUserRequestsAsync_WithPageSizeGreaterThan50_ClampsTo50()
    {
        var userId = Guid.NewGuid();
        var repositoryMock = new Mock<IMusicRequestRepository>();

        repositoryMock
            .Setup(r => r.GetByUserIdPagedAsync(userId, 1, 50, It.IsAny<CancellationToken>()))
            .ReturnsAsync((new List<MusicRequest>(), 0));

        var service = BuildService(repositoryMock);

        var result = await service.GetUserRequestsAsync(userId, page: 1, pageSize: 200);

        result.IsSuccess.Should().BeTrue("clamping is not an error — the service must succeed");

        repositoryMock.Verify(
            r => r.GetByUserIdPagedAsync(userId, 1, 50, It.IsAny<CancellationToken>()),
            Times.Once,
            "when pageSize exceeds 50, the service must clamp it to 50 before querying the repository (AC #28)");

        result.Value.PageSize.Should().Be(50,
            "the returned DTO must reflect the effective (clamped) pageSize");
    }

    /// <summary>
    /// AC #29: GetUserRequestsAsync must query the repository with the caller's userId,
    /// ensuring results are scoped to that user only. Requests owned by other users must
    /// never appear in the result.
    /// </summary>
    [Fact]
    public async Task GetUserRequestsAsync_QueriesRepositoryWithCallerUserId()
    {
        var callerUserId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();

        var repositoryMock = new Mock<IMusicRequestRepository>();

        repositoryMock
            .Setup(r => r.GetByUserIdPagedAsync(callerUserId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new List<MusicRequest>(), 0));

        var service = BuildService(repositoryMock);

        await service.GetUserRequestsAsync(callerUserId, page: 1, pageSize: 10);

        repositoryMock.Verify(
            r => r.GetByUserIdPagedAsync(callerUserId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "the service must pass the caller's userId to the repository to scope results (AC #29)");

        repositoryMock.Verify(
            r => r.GetByUserIdPagedAsync(otherUserId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "the service must never query with a different userId");
    }

    /// <summary>
    /// AC #26 (ordering): Items returned by GetUserRequestsAsync must map to DTOs that
    /// preserve the data from the underlying entities. DownloadUrl is set when status is Done.
    /// </summary>
    [Fact]
    public async Task GetUserRequestsAsync_MapsEntitiesToDtos_WithDownloadUrlForDoneRequests()
    {
        var userId = Guid.NewGuid();
        var doneRequest = BuildMusicRequest(
            userId: userId,
            status: RequestStatus.Done,
            generatedFileName: "done-file.mp3",
            processedAt: DateTime.UtcNow);
        var newRequest = BuildMusicRequest(userId: userId, status: RequestStatus.New);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        repositoryMock
            .Setup(r => r.GetByUserIdPagedAsync(userId, 1, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync((new List<MusicRequest> { doneRequest, newRequest }, 2));

        var service = BuildService(repositoryMock);

        var result = await service.GetUserRequestsAsync(userId, page: 1, pageSize: 10);

        result.IsSuccess.Should().BeTrue();
        result.Value.Items.Should().HaveCount(2);

        var doneDto = result.Value.Items.Single(i => i.Status == "Done");
        doneDto.DownloadUrl.Should().NotBeNullOrEmpty("Done items in the list must include a DownloadUrl");
        doneDto.DownloadUrl.Should().Contain("done-file.mp3");

        var newDto = result.Value.Items.Single(i => i.Status == "New");
        newDto.DownloadUrl.Should().BeNull("New items must not have a DownloadUrl");
    }
}
