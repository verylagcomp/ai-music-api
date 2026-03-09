using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Moq;
using MusicGenBot.Api.Auth;
using MusicGenBot.Api.Services;
using MusicGenBot.Core.Entities;
using MusicGenBot.Core.Interfaces;

namespace MusicGenBot.Tests.Services;

/// <summary>
/// Tests for AuthService and TokenService.
///
/// Acceptance criteria covered:
///   AC #1  — RegisterAsync with valid email/password returns success Result containing a JWT token string
///   AC #2  — RegisterAsync with duplicate email returns failed Result
///   AC #3  — RegisterAsync with empty email returns failed Result
///   AC #3  — RegisterAsync with empty password returns failed Result
///   AC #4  — RegisterAsync with password shorter than 6 chars returns failed Result
///   AC #5  — RegisterAsync with password longer than 128 chars returns failed Result
///   AC #6  — LoginAsync with valid credentials returns success Result containing a JWT token string
///   AC #7  — LoginAsync with wrong password returns failed Result
///   AC #8  — LoginAsync with nonexistent email returns failed Result
///   AC #9  — The generated JWT contains a UserId claim matching the user's Id
///
/// Strategy:
///   AuthService tests mock IUserRepository and IPasswordHasher<User>; ITokenService is either
///   mocked or replaced with a real TokenService backed by known JwtOptions depending on what
///   the test needs to assert.
///   TokenService tests use a real JwtOptions instance and assert on the decoded token directly.
/// </summary>
public class AuthServiceTests
{
    // -------------------------------------------------------------------------
    // Shared helpers
    // -------------------------------------------------------------------------

    private static JwtOptions BuildJwtOptions(
        string secret = "test-secret-key-that-is-at-least-32-bytes-long!",
        string issuer = "MusicGenBot",
        string audience = "MusicGenBot.Clients",
        int expirationMinutes = 60)
        => new()
        {
            Secret = secret,
            Issuer = issuer,
            Audience = audience,
            ExpirationMinutes = expirationMinutes,
        };

    private static IOptions<JwtOptions> AsIOptions(JwtOptions options)
        => Options.Create(options);

    /// <summary>
    /// Builds a TokenService backed by real JwtOptions so tests that need to decode the
    /// token and inspect claims can do so without mocking.
    /// </summary>
    private static TokenService BuildRealTokenService(JwtOptions? options = null)
        => new(AsIOptions(options ?? BuildJwtOptions()));

    /// <summary>
    /// Decodes a raw JWT string without validating signature or expiry so tests can assert
    /// on claim values in isolation.
    /// </summary>
    private static IEnumerable<Claim> DecodeTokenClaims(string token)
    {
        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);
        return jwt.Claims;
    }

    /// <summary>
    /// Builds an AuthService with mocked dependencies. Callers configure the mocks before
    /// passing them in.
    /// </summary>
    private static AuthService BuildAuthService(
        Mock<IUserRepository> userRepositoryMock,
        ITokenService tokenService,
        Mock<IPasswordHasher<User>> passwordHasherMock)
        => new(userRepositoryMock.Object, tokenService, passwordHasherMock.Object);

    /// <summary>
    /// A User with predictable values for tests that need a stored user.
    /// </summary>
    private static User BuildStoredUser(
        Guid? id = null,
        string email = "user@example.com",
        string passwordHash = "hashed-password",
        string role = "User")
        => new()
        {
            Id = id ?? Guid.NewGuid(),
            Email = email,
            PasswordHash = passwordHash,
            Role = role,
            CreatedAt = DateTime.UtcNow,
        };

    // -------------------------------------------------------------------------
    // AuthService — RegisterAsync happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #1: Registering with a new, valid email and a valid password (>= 6 chars) must
    /// return a success Result whose value is a non-empty token string. The user must be
    /// written to the repository exactly once.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithValidEmailAndPassword_ReturnsSuccessResultWithToken()
    {
        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        userRepoMock
            .Setup(r => r.GetByEmailAsync("new@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);

        userRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((User u, CancellationToken _) => u);

        passwordHasherMock
            .Setup(h => h.HashPassword(It.IsAny<User>(), "Password123!"))
            .Returns("hashed-Password123!");

        tokenServiceMock
            .Setup(t => t.GenerateToken(It.IsAny<User>()))
            .Returns("jwt-token-value");

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.RegisterAsync("new@example.com", "Password123!");

        result.IsSuccess.Should().BeTrue("valid email and password should produce a successful registration");
        result.Value.Should().NotBeNullOrEmpty("a JWT token string must be returned on success");
    }

    /// <summary>
    /// AC #1: The token returned by RegisterAsync must be the token produced by ITokenService,
    /// confirming AuthService passes the newly created user to the token service.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithValidInputs_ReturnsTokenFromTokenService()
    {
        const string expectedToken = "expected-jwt-token-from-service";

        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        userRepoMock
            .Setup(r => r.GetByEmailAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);

        userRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((User u, CancellationToken _) => u);

        passwordHasherMock
            .Setup(h => h.HashPassword(It.IsAny<User>(), It.IsAny<string>()))
            .Returns("some-hash");

        tokenServiceMock
            .Setup(t => t.GenerateToken(It.IsAny<User>()))
            .Returns(expectedToken);

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.RegisterAsync("a@b.com", "ValidPass1");

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(expectedToken);
    }

    // -------------------------------------------------------------------------
    // AuthService — RegisterAsync failure paths
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #2: If a user with the same email already exists, RegisterAsync must return a
    /// failed Result without creating a second user.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithDuplicateEmail_ReturnsFailedResult()
    {
        var existingUser = BuildStoredUser(email: "taken@example.com");
        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        userRepoMock
            .Setup(r => r.GetByEmailAsync("taken@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existingUser);

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.RegisterAsync("taken@example.com", "Password123!");

        result.IsFailed.Should().BeTrue("registering a duplicate email must fail");
        userRepoMock.Verify(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()), Times.Never,
            "no user must be persisted when the email is already taken");
    }

    /// <summary>
    /// AC #3: An empty email string must immediately return a failed Result; no repository
    /// call should be made.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithEmptyEmail_ReturnsFailedResult()
    {
        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.RegisterAsync(string.Empty, "Password123!");

        result.IsFailed.Should().BeTrue("empty email is not a valid registration input");
        userRepoMock.Verify(r => r.GetByEmailAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
            "repository should not be queried when the email is empty");
    }

    /// <summary>
    /// AC #3: An empty password string must immediately return a failed Result.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithEmptyPassword_ReturnsFailedResult()
    {
        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.RegisterAsync("user@example.com", string.Empty);

        result.IsFailed.Should().BeTrue("empty password is not a valid registration input");
        userRepoMock.Verify(r => r.GetByEmailAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
            "repository should not be queried when the password is empty");
    }

    /// <summary>
    /// AC #4: A password of exactly 5 characters (one below the minimum of 6) must return
    /// a failed Result.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithPasswordShorterThanSixChars_ReturnsFailedResult()
    {
        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.RegisterAsync("user@example.com", "12345"); // 5 chars

        result.IsFailed.Should().BeTrue("password shorter than 6 characters must be rejected");
        userRepoMock.Verify(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// AC #4: A password of exactly 6 characters (the minimum) must be accepted (not fail
    /// on the length check).
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithPasswordOfExactlyMinimumLength_DoesNotFailOnLengthCheck()
    {
        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        userRepoMock
            .Setup(r => r.GetByEmailAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);

        userRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((User u, CancellationToken _) => u);

        passwordHasherMock
            .Setup(h => h.HashPassword(It.IsAny<User>(), It.IsAny<string>()))
            .Returns("some-hash");

        tokenServiceMock
            .Setup(t => t.GenerateToken(It.IsAny<User>()))
            .Returns("token");

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.RegisterAsync("user@example.com", "123456"); // exactly 6 chars

        result.IsSuccess.Should().BeTrue("6-character password meets the minimum length requirement");
    }

    /// <summary>
    /// AC #5: A password of 129 characters (one above the maximum of 128) must return a
    /// failed Result.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithPasswordLongerThan128Chars_ReturnsFailedResult()
    {
        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var tooLongPassword = new string('a', 129);

        var result = await authService.RegisterAsync("user@example.com", tooLongPassword);

        result.IsFailed.Should().BeTrue("password longer than 128 characters must be rejected");
        userRepoMock.Verify(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// AC #5: A password of exactly 128 characters (the maximum) must be accepted.
    /// </summary>
    [Fact]
    public async Task RegisterAsync_WithPasswordOfExactlyMaximumLength_DoesNotFailOnLengthCheck()
    {
        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        userRepoMock
            .Setup(r => r.GetByEmailAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);

        userRepoMock
            .Setup(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((User u, CancellationToken _) => u);

        passwordHasherMock
            .Setup(h => h.HashPassword(It.IsAny<User>(), It.IsAny<string>()))
            .Returns("some-hash");

        tokenServiceMock
            .Setup(t => t.GenerateToken(It.IsAny<User>()))
            .Returns("token");

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var maxPassword = new string('a', 128);

        var result = await authService.RegisterAsync("user@example.com", maxPassword);

        result.IsSuccess.Should().BeTrue("128-character password meets the maximum length requirement");
    }

    // -------------------------------------------------------------------------
    // AuthService — LoginAsync happy path
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #6: LoginAsync with a valid email/password pair must return a success Result whose
    /// value is a non-empty token string.
    /// </summary>
    [Fact]
    public async Task LoginAsync_WithValidCredentials_ReturnsSuccessResultWithToken()
    {
        const string expectedToken = "jwt-login-token";
        var storedUser = BuildStoredUser(email: "user@example.com", passwordHash: "correct-hash");

        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        userRepoMock
            .Setup(r => r.GetByEmailAsync("user@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedUser);

        passwordHasherMock
            .Setup(h => h.VerifyHashedPassword(storedUser, "correct-hash", "Password123!"))
            .Returns(PasswordVerificationResult.Success);

        tokenServiceMock
            .Setup(t => t.GenerateToken(storedUser))
            .Returns(expectedToken);

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.LoginAsync("user@example.com", "Password123!");

        result.IsSuccess.Should().BeTrue("correct credentials must produce a successful login");
        result.Value.Should().Be(expectedToken);
    }

    // -------------------------------------------------------------------------
    // AuthService — LoginAsync failure paths
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #7: LoginAsync with a wrong password must return a failed Result. The error
    /// must NOT distinguish between "wrong password" and "email not found" to prevent
    /// user enumeration attacks (spec subtask 6 description).
    /// </summary>
    [Fact]
    public async Task LoginAsync_WithWrongPassword_ReturnsFailedResult()
    {
        var storedUser = BuildStoredUser(email: "user@example.com", passwordHash: "correct-hash");

        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        userRepoMock
            .Setup(r => r.GetByEmailAsync("user@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedUser);

        passwordHasherMock
            .Setup(h => h.VerifyHashedPassword(storedUser, "correct-hash", "WrongPassword!"))
            .Returns(PasswordVerificationResult.Failed);

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.LoginAsync("user@example.com", "WrongPassword!");

        result.IsFailed.Should().BeTrue("wrong password must produce a failed login");
        tokenServiceMock.Verify(t => t.GenerateToken(It.IsAny<User>()), Times.Never,
            "no token must be generated when authentication fails");
    }

    /// <summary>
    /// AC #8: LoginAsync with an email that has no matching user must return a failed Result.
    /// The error should be the same as for wrong password to prevent user enumeration.
    /// </summary>
    [Fact]
    public async Task LoginAsync_WithNonexistentEmail_ReturnsFailedResult()
    {
        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        userRepoMock
            .Setup(r => r.GetByEmailAsync("ghost@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var result = await authService.LoginAsync("ghost@example.com", "AnyPassword!");

        result.IsFailed.Should().BeTrue("a nonexistent email must produce a failed login");
        tokenServiceMock.Verify(t => t.GenerateToken(It.IsAny<User>()), Times.Never);
    }

    /// <summary>
    /// AC #7 + #8 (enumeration prevention): The error message returned for wrong password
    /// and nonexistent email must be identical, so callers cannot distinguish between the
    /// two cases from the service layer.
    /// </summary>
    [Fact]
    public async Task LoginAsync_WrongPasswordAndNonexistentEmail_ReturnSameErrorMessage()
    {
        var storedUser = BuildStoredUser(email: "real@example.com", passwordHash: "hash");

        var userRepoMock = new Mock<IUserRepository>();
        var passwordHasherMock = new Mock<IPasswordHasher<User>>();
        var tokenServiceMock = new Mock<ITokenService>();

        userRepoMock
            .Setup(r => r.GetByEmailAsync("real@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync(storedUser);

        userRepoMock
            .Setup(r => r.GetByEmailAsync("ghost@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);

        passwordHasherMock
            .Setup(h => h.VerifyHashedPassword(storedUser, "hash", "WrongPass!"))
            .Returns(PasswordVerificationResult.Failed);

        var authService = BuildAuthService(userRepoMock, tokenServiceMock.Object, passwordHasherMock);

        var wrongPasswordResult = await authService.LoginAsync("real@example.com", "WrongPass!");
        var noUserResult = await authService.LoginAsync("ghost@example.com", "AnyPass!");

        wrongPasswordResult.IsFailed.Should().BeTrue();
        noUserResult.IsFailed.Should().BeTrue();

        var wrongPasswordError = wrongPasswordResult.Errors.Should().ContainSingle().Which.Message;
        var noUserError = noUserResult.Errors.Should().ContainSingle().Which.Message;

        wrongPasswordError.Should().Be(noUserError,
            "the error message must be the same to prevent user enumeration");
    }

    // -------------------------------------------------------------------------
    // TokenService — GenerateToken
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #9 (partial): GenerateToken must return a non-empty string. An empty or null
    /// string cannot be a valid JWT.
    /// </summary>
    [Fact]
    public void GenerateToken_WithValidUser_ReturnsNonEmptyString()
    {
        var tokenService = BuildRealTokenService();
        var user = BuildStoredUser();

        var token = tokenService.GenerateToken(user);

        token.Should().NotBeNullOrEmpty("GenerateToken must return a non-empty JWT string");
    }

    /// <summary>
    /// AC #9: The generated token must contain a UserId claim whose value matches user.Id
    /// (as a string). This is the claim that all music endpoints rely on for user
    /// identification.
    /// </summary>
    [Fact]
    public void GenerateToken_WithValidUser_TokenContainsUserIdClaim()
    {
        var userId = Guid.NewGuid();
        var user = BuildStoredUser(id: userId);
        var tokenService = BuildRealTokenService();

        var token = tokenService.GenerateToken(user);

        var claims = DecodeTokenClaims(token);
        claims.Should().Contain(c => c.Type == "UserId" && c.Value == userId.ToString(),
            "the JWT must contain a UserId claim with the user's database Id as its value");
    }

    /// <summary>
    /// AC #9: The UserId claim value must change when a different user's token is generated,
    /// confirming the claim is derived from the specific user passed to the method.
    /// </summary>
    [Fact]
    public void GenerateToken_CalledWithTwoDifferentUsers_ProducesDistinctUserIdClaims()
    {
        var userA = BuildStoredUser(id: Guid.NewGuid(), email: "a@example.com");
        var userB = BuildStoredUser(id: Guid.NewGuid(), email: "b@example.com");
        var tokenService = BuildRealTokenService();

        var tokenA = tokenService.GenerateToken(userA);
        var tokenB = tokenService.GenerateToken(userB);

        var claimsA = DecodeTokenClaims(tokenA);
        var claimsB = DecodeTokenClaims(tokenB);

        var userIdA = claimsA.Single(c => c.Type == "UserId").Value;
        var userIdB = claimsB.Single(c => c.Type == "UserId").Value;

        userIdA.Should().Be(userA.Id.ToString());
        userIdB.Should().Be(userB.Id.ToString());
        userIdA.Should().NotBe(userIdB, "each user must get a token with their own UserId claim");
    }

    /// <summary>
    /// The generated token must be a structurally valid JWT (three base64url-encoded
    /// segments separated by dots). A malformed string would cause all clients to fail
    /// on parse, not on expiry.
    /// </summary>
    [Fact]
    public void GenerateToken_WithValidUser_ReturnsWellFormedJwtString()
    {
        var tokenService = BuildRealTokenService();
        var user = BuildStoredUser();

        var token = tokenService.GenerateToken(user);

        var segments = token.Split('.');
        segments.Should().HaveCount(3,
            "a JWT must have exactly three dot-separated segments (header.payload.signature)");

        var handler = new JwtSecurityTokenHandler();
        handler.CanReadToken(token).Should().BeTrue(
            "the generated string must be parseable as a JWT by JwtSecurityTokenHandler");
    }
}
