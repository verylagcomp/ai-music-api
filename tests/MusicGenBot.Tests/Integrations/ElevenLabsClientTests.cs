using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicGenBot.Integrations.ElevenLabs;

namespace MusicGenBot.Tests.Integrations;

/// <summary>
/// Tests for ElevenLabsClient — the HTTP client that communicates with the ElevenLabs music generation API.
///
/// Acceptance criteria covered:
///   AC #37 — POST to {BaseUrl}music/generate with correct JSON body (model_id, prompt, duration)
///   AC #38 — Request includes xi-api-key header with the configured API key
///   AC #39 — On 2xx, returns Result.Ok containing the raw audio bytes
///   AC #40 — On non-2xx, returns Result.Fail containing the HTTP status code and response body
///   AC #41 — HttpClient.Timeout is configured from ElevenLabsOptions.TimeoutSeconds (verified via DI wiring;
///             the client itself reads the already-configured timeout from the injected HttpClient)
///
/// Strategy: a fake HttpMessageHandler intercepts all outbound requests so we can inspect exactly what
/// the client sends and control exactly what it receives, without making real network calls.
/// </summary>
public class ElevenLabsClientTests
{
    // -------------------------------------------------------------------------
    // Infrastructure helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// A minimal fake HttpMessageHandler. The caller supplies a factory function
    /// that receives each outgoing HttpRequestMessage and returns the HttpResponseMessage
    /// that should be returned to the client.
    /// </summary>
    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _handler;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => _handler(request);
    }

    /// <summary>
    /// Captures the last request seen by the handler so tests can assert on it.
    /// </summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly HttpResponseMessage _response;
        public HttpRequestMessage? LastRequest { get; private set; }

        public CapturingHandler(HttpResponseMessage response)
        {
            _response = response;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(_response);
        }
    }

    private static ElevenLabsOptions BuildOptions(
        string apiKey = "test-xi-api-key",
        string baseUrl = "https://api.elevenlabs.io/v1/",
        string modelId = "eleven_monolingual_v1",
        int timeoutSeconds = 120,
        int defaultDuration = 30)
        => new()
        {
            ApiKey = apiKey,
            BaseUrl = baseUrl,
            ModelId = modelId,
            TimeoutSeconds = timeoutSeconds,
            DefaultDurationSeconds = defaultDuration,
        };

    private static IOptions<ElevenLabsOptions> AsIOptions(ElevenLabsOptions options)
        => Microsoft.Extensions.Options.Options.Create(options);

    /// <summary>
    /// Builds an HttpClient with a pre-configured BaseAddress and the supplied handler.
    /// This mirrors what the DI extension (AddElevenLabsIntegration) does when wiring
    /// the typed client — the headers and base address are applied there, not inside
    /// ElevenLabsClient itself.
    /// </summary>
    private static HttpClient BuildHttpClient(HttpMessageHandler handler, ElevenLabsOptions options)
    {
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(options.BaseUrl),
            Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds),
        };
        client.DefaultRequestHeaders.Add("xi-api-key", options.ApiKey);
        return client;
    }

    // -------------------------------------------------------------------------
    // AC #37 — Request URL
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #37: The client must POST to the relative path "music/generate" resolved
    /// against the configured BaseUrl. The spec uses {BaseUrl}music/generate, so with
    /// BaseUrl "https://api.elevenlabs.io/v1/" the full URL is
    /// "https://api.elevenlabs.io/v1/music/generate".
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_WithValidPrompt_PostsToMusicGenerateEndpoint()
    {
        var options = BuildOptions();
        var capturer = new CapturingHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 0x01, 0x02, 0x03 }),
        });
        var httpClient = BuildHttpClient(capturer, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        await client.GenerateMusicAsync("jazz piano", 30, CancellationToken.None);

        capturer.LastRequest.Should().NotBeNull();
        capturer.LastRequest!.Method.Should().Be(HttpMethod.Post);
        capturer.LastRequest.RequestUri.Should().NotBeNull();
        capturer.LastRequest.RequestUri!.AbsoluteUri
            .Should().Be("https://api.elevenlabs.io/v1/music/generate");
    }

    // -------------------------------------------------------------------------
    // AC #37 — Request body shape
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #37: The JSON body must contain exactly three fields:
    ///   model_id — from ElevenLabsOptions.ModelId
    ///   prompt   — the caller-supplied prompt string
    ///   duration — the caller-supplied durationSeconds as an integer
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_WithValidPrompt_SendsCorrectJsonBody()
    {
        var options = BuildOptions(modelId: "eleven_monolingual_v1");
        var capturer = new CapturingHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 0xFF, 0xFB }),
        });
        var httpClient = BuildHttpClient(capturer, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        await client.GenerateMusicAsync("upbeat synthwave", 45, CancellationToken.None);

        capturer.LastRequest.Should().NotBeNull();
        capturer.LastRequest!.Content.Should().NotBeNull();

        var rawBody = await capturer.LastRequest.Content!.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(rawBody);
        var root = doc.RootElement;

        root.GetProperty("model_id").GetString()
            .Should().Be("eleven_monolingual_v1", "model_id must come from ElevenLabsOptions.ModelId");
        root.GetProperty("prompt").GetString()
            .Should().Be("upbeat synthwave", "prompt must be the caller-supplied value");
        root.GetProperty("duration").GetInt32()
            .Should().Be(45, "duration must be the caller-supplied durationSeconds");
    }

    /// <summary>
    /// AC #37: The model_id in the body must reflect ElevenLabsOptions.ModelId, not a
    /// hard-coded value. A different configured model must appear in the request.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_WithCustomModelId_SendsConfiguredModelIdInBody()
    {
        var options = BuildOptions(modelId: "eleven_multilingual_v2");
        var capturer = new CapturingHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 0x01 }),
        });
        var httpClient = BuildHttpClient(capturer, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        await client.GenerateMusicAsync("ambient chill", 30, CancellationToken.None);

        var rawBody = await capturer.LastRequest!.Content!.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(rawBody);
        doc.RootElement.GetProperty("model_id").GetString()
            .Should().Be("eleven_multilingual_v2");
    }

    /// <summary>
    /// AC #37: Content-Type of the request body must be application/json so ElevenLabs
    /// can parse the payload.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_WithValidPrompt_SetsContentTypeApplicationJson()
    {
        var options = BuildOptions();
        var capturer = new CapturingHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 0x01 }),
        });
        var httpClient = BuildHttpClient(capturer, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        await client.GenerateMusicAsync("classical violin", 60, CancellationToken.None);

        capturer.LastRequest!.Content.Should().NotBeNull();
        capturer.LastRequest.Content!.Headers.ContentType.Should().NotBeNull();
        capturer.LastRequest.Content.Headers.ContentType!.MediaType
            .Should().Be("application/json");
    }

    // -------------------------------------------------------------------------
    // AC #38 — xi-api-key header
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #38: Every request to ElevenLabs must include "xi-api-key" with the API key
    /// value from ElevenLabsOptions.ApiKey. The DI extension applies this header to the
    /// HttpClient.DefaultRequestHeaders before injecting it into ElevenLabsClient.
    /// This test verifies the header is present on the outgoing request.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_WithValidPrompt_IncludesXiApiKeyHeader()
    {
        var options = BuildOptions(apiKey: "xi-my-secret-key-abc123");
        var capturer = new CapturingHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 0xAB, 0xCD }),
        });
        var httpClient = BuildHttpClient(capturer, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        await client.GenerateMusicAsync("lo-fi hip hop", 30, CancellationToken.None);

        capturer.LastRequest.Should().NotBeNull();
        capturer.LastRequest!.Headers.TryGetValues("xi-api-key", out var values)
            .Should().BeTrue("the xi-api-key header must be present on every request");
        values!.Should().ContainSingle()
            .Which.Should().Be("xi-my-secret-key-abc123");
    }

    // -------------------------------------------------------------------------
    // AC #39 — Success: returns audio bytes
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #39: When ElevenLabs responds with 200 OK and a binary body, GenerateMusicAsync
    /// must return Result.Ok whose value is the exact byte array from the response body.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_On200OkResponse_ReturnsSuccessResultWithAudioBytes()
    {
        var expectedBytes = new byte[] { 0xFF, 0xFB, 0x90, 0x00, 0x11, 0x22 };
        var options = BuildOptions();
        var handler = new FakeHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedBytes),
            }));
        var httpClient = BuildHttpClient(handler, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        var result = await client.GenerateMusicAsync("test prompt", 30, CancellationToken.None);

        result.IsSuccess.Should().BeTrue("a 200 OK response is a successful generation");
        result.Value.Should().Equal(expectedBytes, "the bytes returned must be exactly those from the HTTP response body");
    }

    /// <summary>
    /// AC #39: Any 2xx status (not only 200) is treated as success. Verify 201 Created
    /// also returns Result.Ok.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_On201CreatedResponse_ReturnsSuccessResultWithAudioBytes()
    {
        var expectedBytes = new byte[] { 0x01, 0x02 };
        var options = BuildOptions();
        var handler = new FakeHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new ByteArrayContent(expectedBytes),
            }));
        var httpClient = BuildHttpClient(handler, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        var result = await client.GenerateMusicAsync("test", 10, CancellationToken.None);

        result.IsSuccess.Should().BeTrue("2xx responses are successes");
        result.Value.Should().Equal(expectedBytes);
    }

    // -------------------------------------------------------------------------
    // AC #40 — Failure: non-2xx returns failed Result with status code and body
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #40: When ElevenLabs responds with a 4xx or 5xx status, GenerateMusicAsync
    /// must return Result.Fail. The failure message must contain the HTTP status code
    /// so callers can diagnose the problem without hitting the real API again.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_On400BadRequestResponse_ReturnsFailedResult()
    {
        var options = BuildOptions();
        var handler = new FakeHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("Invalid model_id", Encoding.UTF8, "application/json"),
            }));
        var httpClient = BuildHttpClient(handler, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        var result = await client.GenerateMusicAsync("prompt", 30, CancellationToken.None);

        result.IsFailed.Should().BeTrue("a 400 response is a client error, not a success");
    }

    /// <summary>
    /// AC #40: The failed Result's error message must contain the HTTP status code (as a
    /// number or text) so the background processor can store it in MusicRequest.ErrorReason.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_On500ServerErrorResponse_FailedResultContainsStatusCode()
    {
        var options = BuildOptions();
        var handler = new FakeHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("upstream error", Encoding.UTF8, "text/plain"),
            }));
        var httpClient = BuildHttpClient(handler, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        var result = await client.GenerateMusicAsync("prompt", 30, CancellationToken.None);

        result.IsFailed.Should().BeTrue();
        var errorMessage = result.Errors.Should().ContainSingle().Which.Message;
        errorMessage.Should().Contain("500",
            "the error message must include the HTTP status code so the caller can log it");
    }

    /// <summary>
    /// AC #40: The failed Result's error message must also contain the ElevenLabs response body
    /// so the caller can surface the reason (e.g., "quota exceeded", "invalid prompt") to the user.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_OnNon2xxResponse_FailedResultContainsResponseBody()
    {
        var options = BuildOptions();
        const string errorBody = "quota exceeded for this billing period";
        var handler = new FakeHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(errorBody, Encoding.UTF8, "text/plain"),
            }));
        var httpClient = BuildHttpClient(handler, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        var result = await client.GenerateMusicAsync("prompt", 30, CancellationToken.None);

        result.IsFailed.Should().BeTrue();
        var errorMessage = result.Errors.Should().ContainSingle().Which.Message;
        errorMessage.Should().Contain(errorBody,
            "the error message must include the ElevenLabs response body verbatim");
    }

    /// <summary>
    /// AC #40: A 404 from ElevenLabs (e.g., wrong endpoint path) must also yield a failed Result,
    /// not an exception or a success. The client must handle all non-2xx codes uniformly.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_On404NotFoundResponse_ReturnsFailedResult()
    {
        var options = BuildOptions();
        var handler = new FakeHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("endpoint not found", Encoding.UTF8, "text/plain"),
            }));
        var httpClient = BuildHttpClient(handler, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        var result = await client.GenerateMusicAsync("prompt", 30, CancellationToken.None);

        result.IsFailed.Should().BeTrue();
    }

    /// <summary>
    /// AC #40: A 401 Unauthorized from ElevenLabs (bad API key) must return a failed Result
    /// that includes a recognisable indicator of the 401 status so the operator knows
    /// to check the xi-api-key configuration.
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_On401UnauthorizedResponse_FailedResultContains401()
    {
        var options = BuildOptions(apiKey: "wrong-key");
        var handler = new FakeHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("invalid_api_key", Encoding.UTF8, "application/json"),
            }));
        var httpClient = BuildHttpClient(handler, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        var result = await client.GenerateMusicAsync("prompt", 30, CancellationToken.None);

        result.IsFailed.Should().BeTrue();
        result.Errors.Should().ContainSingle()
            .Which.Message.Should().Contain("401");
    }

    // -------------------------------------------------------------------------
    // AC #41 — Timeout configured from ElevenLabsOptions.TimeoutSeconds
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #41: The DI extension (AddElevenLabsIntegration) sets HttpClient.Timeout from
    /// ElevenLabsOptions.TimeoutSeconds before injecting the client into ElevenLabsClient.
    /// This test verifies that the constructor accepts the pre-configured HttpClient without
    /// overwriting or ignoring its Timeout — the value on the HttpClient must survive the
    /// ElevenLabsClient constructor call.
    ///
    /// The ElevenLabsClient must NOT reset the HttpClient.Timeout to any other value.
    /// </summary>
    [Fact]
    public void Constructor_WithPreconfiguredHttpClient_PreservesHttpClientTimeout()
    {
        var options = BuildOptions(timeoutSeconds: 90);
        var expectedTimeout = TimeSpan.FromSeconds(90);

        var capturer = new CapturingHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Array.Empty<byte>()),
        });
        var httpClient = BuildHttpClient(capturer, options);

        // Verify precondition: the timeout was set correctly before passing in
        httpClient.Timeout.Should().Be(expectedTimeout);

        // Now construct ElevenLabsClient — it must not change the timeout
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        httpClient.Timeout.Should().Be(expectedTimeout,
            "ElevenLabsClient must not override the HttpClient.Timeout; the DI extension owns that configuration");
    }

    // -------------------------------------------------------------------------
    // Edge cases
    // -------------------------------------------------------------------------

    /// <summary>
    /// The client must forward the CancellationToken to the HTTP call. If the token is
    /// already cancelled before the call, no network request must be made and the method
    /// must throw OperationCanceledException (or return a failed result — either is
    /// acceptable; throwing is the standard HttpClient behaviour).
    /// </summary>
    [Fact]
    public async Task GenerateMusicAsync_WithCancelledToken_DoesNotSendRequest()
    {
        var options = BuildOptions();
        var requestSent = false;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            requestSent = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Array.Empty<byte>()),
            });
        });
        var httpClient = BuildHttpClient(handler, options);
        var client = new ElevenLabsClient(httpClient, AsIOptions(options), NullLogger<ElevenLabsClient>.Instance);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () =>
            await client.GenerateMusicAsync("cancelled request", 30, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "a pre-cancelled token must surface as OperationCanceledException from HttpClient");
        requestSent.Should().BeFalse("no network call should be made when the token is already cancelled");
    }
}
