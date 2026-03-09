using FluentAssertions;
using FluentResults;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MusicGenBot.Api.Controllers;
using MusicGenBot.Api.DTO;
using MusicGenBot.Api.Services;

namespace MusicGenBot.Tests.Controllers;

/// <summary>
/// Tests for MusicRequestsController — the HTTP entry point for music request creation,
/// status polling, and listing.
///
/// Acceptance criteria covered:
///   AC #10 — All /api/music/* endpoints require authentication (controller has [Authorize])
///   AC #11 — All /api/music/* endpoints return 401 with an invalid/expired token (enforced by [Authorize])
///   AC #12 — POST /api/music/requests on success returns 201 Created with the response DTO
///   AC #14 — POST /api/music/requests when service returns failed result returns 400
///   AC #17 — GET /api/music/requests/{id} on success returns 200 with the request DTO
///   AC #18 / #19 — GET /api/music/requests/{id} when service returns failed result returns 404
///   AC #26 — GET /api/music/requests on success returns 200 with paginated list DTO
///
/// Strategy:
///   MusicRequestsController is tested by constructing it directly with a mocked IMusicService.
///   Authentication is simulated by injecting a ClaimsPrincipal with a UserId claim into
///   HttpContext. Each test focuses on status code and response body shape, not on service
///   internals.
/// </summary>
public class MusicRequestsControllerTests
{
    // -------------------------------------------------------------------------
    // Shared helpers
    // -------------------------------------------------------------------------

    private static MusicRequestsController BuildController(
        Mock<IMusicService> musicServiceMock,
        Guid? userId = null)
    {
        var controller = new MusicRequestsController(musicServiceMock.Object, NullLogger<MusicRequestsController>.Instance);

        // Inject a ClaimsPrincipal carrying the UserId claim so the controller
        // can extract the user identity without a real JWT middleware.
        var effectiveUserId = userId ?? Guid.NewGuid();
        var claims = new[] { new System.Security.Claims.Claim("UserId", effectiveUserId.ToString()) };
        var identity = new System.Security.Claims.ClaimsIdentity(claims, "TestAuth");
        var principal = new System.Security.Claims.ClaimsPrincipal(identity);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal },
        };

        return controller;
    }

    private static CreateMusicRequestDto BuildCreateRequest(
        string prompt = "An upbeat track",
        int? durationSeconds = 30)
        => new() { Prompt = prompt, DurationSeconds = durationSeconds };

    private static CreateMusicRequestResponseDto BuildCreateResponse(Guid? requestId = null)
        => new()
        {
            RequestId = requestId ?? Guid.NewGuid(),
            Status = "New",
            CreatedAt = DateTime.UtcNow,
        };

    private static MusicRequestDto BuildMusicRequestDto(
        Guid? requestId = null,
        string status = "New")
        => new()
        {
            RequestId = requestId ?? Guid.NewGuid(),
            Status = status,
            Prompt = "An upbeat track",
            DurationSeconds = 30,
            CreatedAt = DateTime.UtcNow,
        };

    private static MusicRequestListResponseDto BuildListResponse(int totalCount = 0, int page = 1, int pageSize = 10)
        => new()
        {
            Items = new List<MusicRequestDto>(),
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
        };

    // -------------------------------------------------------------------------
    // CreateAsync — happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #12: When IMusicService.CreateRequestAsync returns success, the controller must
    /// return 201 Created. This is the correct HTTP status for resource creation per the
    /// API contract (Decision 2 in spec).
    /// </summary>
    [Fact]
    public async Task CreateAsync_WhenServiceSucceeds_Returns201Created()
    {
        var musicServiceMock = new Mock<IMusicService>();
        var expectedResponse = BuildCreateResponse();

        musicServiceMock
            .Setup(s => s.CreateRequestAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(expectedResponse));

        var controller = BuildController(musicServiceMock);
        var request = BuildCreateRequest();

        var actionResult = await controller.CreateAsync(request);

        var createdResult = actionResult.Should().BeOfType<CreatedAtActionResult>().Subject;
        createdResult.StatusCode.Should().Be(201,
            "POST /api/music/requests must return 201 Created on success per spec Decision 2");
    }

    /// <summary>
    /// AC #12 (body): The 201 response body must be a CreateMusicRequestResponseDto with
    /// RequestId, Status, and CreatedAt. The body must not be null.
    /// </summary>
    [Fact]
    public async Task CreateAsync_WhenServiceSucceeds_ResponseBodyIsCreateMusicRequestResponseDto()
    {
        var musicServiceMock = new Mock<IMusicService>();
        var expectedRequestId = Guid.NewGuid();
        var expectedResponse = BuildCreateResponse(requestId: expectedRequestId);

        musicServiceMock
            .Setup(s => s.CreateRequestAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(expectedResponse));

        var controller = BuildController(musicServiceMock);
        var request = BuildCreateRequest();

        var actionResult = await controller.CreateAsync(request);

        var createdResult = actionResult.Should().BeOfType<CreatedAtActionResult>().Subject;
        var dto = createdResult.Value.Should().BeOfType<CreateMusicRequestResponseDto>().Subject;
        dto.RequestId.Should().Be(expectedRequestId);
        dto.Status.Should().Be("New");
    }

    /// <summary>
    /// AC #12 (CreatedAtAction): The controller must point CreatedAtAction to the GetByIdAsync
    /// action so the Location header is correctly set to the polling URL.
    /// </summary>
    [Fact]
    public async Task CreateAsync_WhenServiceSucceeds_CreatedAtActionPointsToGetById()
    {
        var musicServiceMock = new Mock<IMusicService>();
        var requestId = Guid.NewGuid();

        musicServiceMock
            .Setup(s => s.CreateRequestAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(BuildCreateResponse(requestId: requestId)));

        var controller = BuildController(musicServiceMock);
        var request = BuildCreateRequest();

        var actionResult = await controller.CreateAsync(request);

        var createdResult = actionResult.Should().BeOfType<CreatedAtActionResult>().Subject;
        createdResult.ActionName.Should().Be(nameof(MusicRequestsController.GetByIdAsync),
            "the Location header must point to the GetByIdAsync action for polling");
    }

    // -------------------------------------------------------------------------
    // CreateAsync — failure path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #14: When IMusicService.CreateRequestAsync returns a failed Result (e.g., empty
    /// prompt, invalid duration), the controller must return 400 Bad Request.
    /// </summary>
    [Fact]
    public async Task CreateAsync_WhenServiceReturnsFailed_ReturnsBadRequest()
    {
        var musicServiceMock = new Mock<IMusicService>();

        musicServiceMock
            .Setup(s => s.CreateRequestAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Fail("Prompt is required"));

        var controller = BuildController(musicServiceMock);
        var request = BuildCreateRequest(prompt: string.Empty);

        var actionResult = await controller.CreateAsync(request);

        var badRequestResult = actionResult.Should().BeOfType<BadRequestObjectResult>().Subject;
        badRequestResult.StatusCode.Should().Be(400);
    }

    /// <summary>
    /// AC #14 (body shape): The 400 response body must follow the standard error contract:
    /// an object with an "error" property.
    /// </summary>
    [Fact]
    public async Task CreateAsync_WhenServiceReturnsFailed_ResponseBodyHasErrorProperty()
    {
        const string serviceError = "Prompt is required";
        var musicServiceMock = new Mock<IMusicService>();

        musicServiceMock
            .Setup(s => s.CreateRequestAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Fail(serviceError));

        var controller = BuildController(musicServiceMock);
        var request = BuildCreateRequest(prompt: string.Empty);

        var actionResult = await controller.CreateAsync(request);

        var badRequestResult = actionResult.Should().BeOfType<BadRequestObjectResult>().Subject;
        badRequestResult.Value.Should().NotBeNull("error response body must not be null");

        var value = badRequestResult.Value!;
        var errorProperty = value.GetType().GetProperty("error") ?? value.GetType().GetProperty("Error");
        errorProperty.Should().NotBeNull("error response must have an 'error' property per the API contract");
        var errorValue = errorProperty!.GetValue(value) as string;
        errorValue.Should().NotBeNullOrEmpty();
    }

    // -------------------------------------------------------------------------
    // GetByIdAsync — happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #17: GET /api/music/requests/{id} for a request owned by the caller must return
    /// 200 OK with the MusicRequestDto as the body.
    /// </summary>
    [Fact]
    public async Task GetByIdAsync_WhenServiceSucceeds_ReturnsOkWithDto()
    {
        var requestId = Guid.NewGuid();
        var expectedDto = BuildMusicRequestDto(requestId: requestId, status: "Processing");
        var musicServiceMock = new Mock<IMusicService>();

        musicServiceMock
            .Setup(s => s.GetRequestAsync(
                It.IsAny<Guid>(),
                requestId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(expectedDto));

        var controller = BuildController(musicServiceMock);

        var actionResult = await controller.GetByIdAsync(requestId);

        var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
        okResult.StatusCode.Should().Be(200);

        var dto = okResult.Value.Should().BeOfType<MusicRequestDto>().Subject;
        dto.RequestId.Should().Be(requestId);
        dto.Status.Should().Be("Processing");
    }

    // -------------------------------------------------------------------------
    // GetByIdAsync — failure path (not found / wrong user)
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #18 + #19: When IMusicService.GetRequestAsync returns a failed Result (request
    /// doesn't exist, or belongs to another user), the controller must return 404 Not Found.
    /// Returning 404 for both cases prevents existence enumeration.
    /// </summary>
    [Fact]
    public async Task GetByIdAsync_WhenServiceReturnsFailed_ReturnsNotFound()
    {
        var musicServiceMock = new Mock<IMusicService>();

        musicServiceMock
            .Setup(s => s.GetRequestAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Fail("Not found"));

        var controller = BuildController(musicServiceMock);

        var actionResult = await controller.GetByIdAsync(Guid.NewGuid());

        actionResult.Should().BeOfType<NotFoundObjectResult>()
            .Which.StatusCode.Should().Be(404,
                "both 'not found' and 'wrong user' cases must return 404 to prevent enumeration (AC #18, #19)");
    }

    // -------------------------------------------------------------------------
    // GetListAsync — happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #26: GET /api/music/requests must return 200 OK with a MusicRequestListResponseDto
    /// containing the items, page, pageSize, and totalCount fields.
    /// </summary>
    [Fact]
    public async Task GetListAsync_WhenServiceSucceeds_ReturnsOkWithListDto()
    {
        var musicServiceMock = new Mock<IMusicService>();
        var expectedList = BuildListResponse(totalCount: 7, page: 1, pageSize: 10);

        musicServiceMock
            .Setup(s => s.GetUserRequestsAsync(
                It.IsAny<Guid>(),
                1,
                10,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(expectedList));

        var controller = BuildController(musicServiceMock);

        var actionResult = await controller.GetListAsync(page: 1, pageSize: 10);

        var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
        okResult.StatusCode.Should().Be(200);

        var dto = okResult.Value.Should().BeOfType<MusicRequestListResponseDto>().Subject;
        dto.TotalCount.Should().Be(7);
        dto.Page.Should().Be(1);
        dto.PageSize.Should().Be(10);
    }

    /// <summary>
    /// AC #26: The controller must forward the page and pageSize query parameters to the
    /// service without modification. Clamping is the service's responsibility.
    /// </summary>
    [Fact]
    public async Task GetListAsync_PassesPageAndPageSizeToService()
    {
        var musicServiceMock = new Mock<IMusicService>();

        musicServiceMock
            .Setup(s => s.GetUserRequestsAsync(
                It.IsAny<Guid>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(BuildListResponse()));

        var controller = BuildController(musicServiceMock);

        await controller.GetListAsync(page: 3, pageSize: 25);

        musicServiceMock.Verify(
            s => s.GetUserRequestsAsync(
                It.IsAny<Guid>(),
                3,
                25,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "the controller must forward page=3 and pageSize=25 to the service unchanged");
    }

    // -------------------------------------------------------------------------
    // Auth enforcement — AC #10, AC #11
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #10 + AC #11: All /api/music/* endpoints must require authentication. The enforcement
    /// mechanism in ASP.NET Core is the [Authorize] attribute applied at the controller level.
    /// A controller without [Authorize] (or [AllowAnonymous]) would allow unauthenticated
    /// access, violating the spec. This test verifies the attribute is present so that JWT
    /// middleware will return 401 for requests without a valid Bearer token.
    /// </summary>
    [Fact]
    public void MusicRequestsController_HasAuthorizeAttribute()
    {
        typeof(MusicRequestsController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .Should().NotBeEmpty(
                "all music request endpoints must require authentication per AC #10 and AC #11 — " +
                "a missing [Authorize] attribute would allow unauthenticated access to every action");
    }
}
