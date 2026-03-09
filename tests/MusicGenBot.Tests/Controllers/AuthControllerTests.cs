using FluentAssertions;
using FluentResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MusicGenBot.Api.Controllers;
using MusicGenBot.Api.DTO;
using MusicGenBot.Api.Services;

namespace MusicGenBot.Tests.Controllers;

/// <summary>
/// Tests for AuthController — the HTTP entry point for registration and login.
///
/// Acceptance criteria covered:
///   AC #1  — POST /api/auth/register with valid input returns 200 OK with AuthResponseDto containing a token
///   AC #2  — POST /api/auth/register when AuthService returns failed Result (duplicate email) returns 400
///   AC #6  — POST /api/auth/login with valid credentials returns 200 OK with AuthResponseDto containing a token
///   AC #7  — POST /api/auth/login when AuthService returns failed Result (wrong credentials) returns 401
///   AC #8  — POST /api/auth/login with nonexistent email (AuthService failure) returns 401
///
/// Strategy:
///   AuthController is tested by constructing it directly with a mocked IAuthService.
///   DTO validation attributes ([Required], [EmailAddress], [MinLength]) are middleware concerns
///   and are NOT tested here. Each test focuses on what the controller does with the
///   Result<string> value returned by IAuthService: map success to the correct HTTP status
///   and AuthResponseDto, and map failure to the correct error status and error body.
/// </summary>
public class AuthControllerTests
{
    // -------------------------------------------------------------------------
    // Shared helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Builds a controller backed by the supplied mock. The mock is configured by the
    /// individual test before being passed here.
    /// </summary>
    private static AuthController BuildController(Mock<IAuthService> authServiceMock)
        => new(authServiceMock.Object, NullLogger<AuthController>.Instance);

    private static RegisterRequestDto BuildRegisterRequest(
        string email = "user@example.com",
        string password = "Password123!")
        => new() { Email = email, Password = password };

    private static LoginRequestDto BuildLoginRequest(
        string email = "user@example.com",
        string password = "Password123!")
        => new() { Email = email, Password = password };

    // -------------------------------------------------------------------------
    // RegisterAsync — happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #1: When AuthService.RegisterAsync returns a successful Result, the controller
    /// must return 200 OK with an AuthResponseDto body whose Token matches the value
    /// produced by the service.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithSuccessFromAuthService_ReturnsOkWithToken()
    {
        const string expectedToken = "jwt-token-from-register";
        var authServiceMock = new Mock<IAuthService>();

        authServiceMock
            .Setup(s => s.RegisterAsync(
                "user@example.com",
                "Password123!",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(expectedToken));

        var controller = BuildController(authServiceMock);
        var request = BuildRegisterRequest();

        var actionResult = await controller.RegisterAsync(request);

        var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
        okResult.StatusCode.Should().Be(200);

        var responseDto = okResult.Value.Should().BeOfType<AuthResponseDto>().Subject;
        responseDto.Token.Should().Be(expectedToken,
            "the controller must forward the token produced by the service to the response body");
    }

    // -------------------------------------------------------------------------
    // RegisterAsync — failure path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #2: When AuthService.RegisterAsync returns a failed Result (e.g., duplicate email,
    /// invalid input caught at service layer), the controller must return 400 Bad Request
    /// with an error body.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WhenAuthServiceReturnsFailed_ReturnsBadRequest()
    {
        var authServiceMock = new Mock<IAuthService>();

        authServiceMock
            .Setup(s => s.RegisterAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Fail("Email is already registered"));

        var controller = BuildController(authServiceMock);
        var request = BuildRegisterRequest(email: "taken@example.com");

        var actionResult = await controller.RegisterAsync(request);

        var badRequestResult = actionResult.Should().BeOfType<BadRequestObjectResult>().Subject;
        badRequestResult.StatusCode.Should().Be(400);
    }

    /// <summary>
    /// AC #2 (body shape): The 400 response body must conform to the standard error shape
    /// defined in the API contract: an object with an "error" property carrying a
    /// human-readable message. The controller must NOT return a raw string or null.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WhenAuthServiceReturnsFailed_ResponseBodyContainsErrorMessage()
    {
        const string serviceErrorMessage = "Email is already registered";
        var authServiceMock = new Mock<IAuthService>();

        authServiceMock
            .Setup(s => s.RegisterAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Fail(serviceErrorMessage));

        var controller = BuildController(authServiceMock);
        var request = BuildRegisterRequest();

        var actionResult = await controller.RegisterAsync(request);

        var badRequestResult = actionResult.Should().BeOfType<BadRequestObjectResult>().Subject;
        badRequestResult.Value.Should().NotBeNull("error response body must not be null");

        // The error property on the response object must contain a non-empty message
        var value = badRequestResult.Value!;
        var errorProperty = value.GetType().GetProperty("error") ?? value.GetType().GetProperty("Error");
        errorProperty.Should().NotBeNull("error response must have an 'error' property per the API contract");
        var errorValue = errorProperty!.GetValue(value) as string;
        errorValue.Should().NotBeNullOrEmpty(
            "the 'error' property must be a non-empty string describing what went wrong");
    }

    // -------------------------------------------------------------------------
    // LoginAsync — happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #6: When AuthService.LoginAsync returns a successful Result, the controller must
    /// return 200 OK with an AuthResponseDto body whose Token matches the value from the service.
    /// </summary>
    [Fact]
    public async Task LoginAsync_WithSuccessFromAuthService_ReturnsOkWithToken()
    {
        const string expectedToken = "jwt-token-from-login";
        var authServiceMock = new Mock<IAuthService>();

        authServiceMock
            .Setup(s => s.LoginAsync(
                "user@example.com",
                "Password123!",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(expectedToken));

        var controller = BuildController(authServiceMock);
        var request = BuildLoginRequest();

        var actionResult = await controller.LoginAsync(request);

        var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
        okResult.StatusCode.Should().Be(200);

        var responseDto = okResult.Value.Should().BeOfType<AuthResponseDto>().Subject;
        responseDto.Token.Should().Be(expectedToken,
            "the controller must forward the token produced by the service to the response body");
    }

    // -------------------------------------------------------------------------
    // LoginAsync — failure paths (wrong password + nonexistent email → both 401)
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #7: When AuthService.LoginAsync returns a failed Result (wrong password), the
    /// controller must return 401 Unauthorized — NOT 400. This matches the API contract:
    /// login failures are authentication failures, not validation failures.
    /// </summary>
    [Fact]
    public async Task LoginAsync_WhenAuthServiceReturnsFailedForWrongPassword_ReturnsUnauthorized()
    {
        var authServiceMock = new Mock<IAuthService>();

        authServiceMock
            .Setup(s => s.LoginAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Fail("Invalid credentials"));

        var controller = BuildController(authServiceMock);
        var request = BuildLoginRequest(password: "WrongPassword!");

        var actionResult = await controller.LoginAsync(request);

        var unauthorizedResult = actionResult.Should().BeOfType<UnauthorizedObjectResult>().Subject;
        unauthorizedResult.StatusCode.Should().Be(401);
    }

    /// <summary>
    /// AC #8: When AuthService.LoginAsync returns a failed Result because the email does not
    /// exist (same result as wrong password — service must not distinguish to prevent
    /// enumeration), the controller must return 401 Unauthorized.
    /// </summary>
    [Fact]
    public async Task LoginAsync_WhenAuthServiceReturnsFailedForNonexistentEmail_ReturnsUnauthorized()
    {
        var authServiceMock = new Mock<IAuthService>();

        authServiceMock
            .Setup(s => s.LoginAsync(
                "ghost@example.com",
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Fail("Invalid credentials"));

        var controller = BuildController(authServiceMock);
        var request = BuildLoginRequest(email: "ghost@example.com");

        var actionResult = await controller.LoginAsync(request);

        var unauthorizedResult = actionResult.Should().BeOfType<UnauthorizedObjectResult>().Subject;
        unauthorizedResult.StatusCode.Should().Be(401);
    }

    /// <summary>
    /// AC #7 + #8 (body shape): The 401 response body must conform to the standard error shape:
    /// an object with an "error" property. The body must not be null or a bare string.
    /// </summary>
    [Fact]
    public async Task LoginAsync_WhenAuthServiceReturnsFailed_ResponseBodyContainsErrorMessage()
    {
        const string serviceErrorMessage = "Invalid credentials";
        var authServiceMock = new Mock<IAuthService>();

        authServiceMock
            .Setup(s => s.LoginAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Fail(serviceErrorMessage));

        var controller = BuildController(authServiceMock);
        var request = BuildLoginRequest();

        var actionResult = await controller.LoginAsync(request);

        var unauthorizedResult = actionResult.Should().BeOfType<UnauthorizedObjectResult>().Subject;
        unauthorizedResult.Value.Should().NotBeNull("error response body must not be null");

        var value = unauthorizedResult.Value!;
        var errorProperty = value.GetType().GetProperty("error") ?? value.GetType().GetProperty("Error");
        errorProperty.Should().NotBeNull("error response must have an 'error' property per the API contract");
        var errorValue = errorProperty!.GetValue(value) as string;
        errorValue.Should().NotBeNullOrEmpty(
            "the 'error' property must be a non-empty string describing what went wrong");
    }
}
