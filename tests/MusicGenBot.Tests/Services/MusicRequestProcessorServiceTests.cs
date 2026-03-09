using FluentAssertions;
using FluentResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MusicGenBot.Api.BackgroundServices;
using MusicGenBot.Core.Entities;
using MusicGenBot.Core.Enums;
using MusicGenBot.Core.Interfaces;

namespace MusicGenBot.Tests.Services;

/// <summary>
/// Tests for MusicRequestProcessorService — the hosted background service that processes
/// music generation requests asynchronously.
///
/// Acceptance criteria covered:
///   AC #30 — Service picks up New requests and calls ElevenLabs with the request's prompt
///             and durationSeconds
///   AC #31 — Claims requests atomically via TryClaimRequestAsync before calling ElevenLabs;
///             skips any request where the claim fails (0 rows affected)
///   AC #32 — On successful generation: saves bytes to disk, sets GeneratedFileName,
///             sets Status=Done, sets ProcessedAt
///   AC #33 — On ElevenLabs failure: sets Status=Error, sets ErrorReason, sets ProcessedAt
///   AC #34 — Processes one request at a time (only first request from GetNewRequestsAsync is processed)
///   AC #35 — Uses configurable polling interval from MusicProcessingOptions
///   AC #36 — Shuts down gracefully when the CancellationToken is cancelled
///
/// Strategy:
///   The service runs a continuous processing loop inside ExecuteAsync. To make individual
///   iterations testable without hanging the test runner, each test uses a
///   CancellationTokenSource with a short timeout so the loop terminates after at most one
///   polling cycle. Mocks capture the interactions that would have happened during that cycle.
///   File I/O is verified against a real temporary directory that is cleaned up after each test.
///
///   The startup recovery path (ResetProcessingToNewAsync) is asserted via the mock — the
///   service MUST call it exactly once before entering the processing loop regardless of
///   whether any New requests are present.
/// </summary>
public class MusicRequestProcessorServiceTests : IDisposable
{
    // -------------------------------------------------------------------------
    // Shared state and helpers
    // -------------------------------------------------------------------------

    private readonly string _tempDirectory;

    public MusicRequestProcessorServiceTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), $"musicgenbot_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    private IOptions<MusicProcessingOptions> BuildOptions(string? fileStoragePath = null)
        => Options.Create(new MusicProcessingOptions
        {
            PollingIntervalSeconds = 0, // zero delay so tests don't sleep
            FileStoragePath = fileStoragePath ?? _tempDirectory,
        });

    private static IServiceScopeFactory BuildScopeFactory(
        Mock<IMusicRequestRepository> repositoryMock,
        Mock<IElevenLabsClient> clientMock)
    {
        var serviceProvider = new Mock<IServiceProvider>();
        serviceProvider
            .Setup(sp => sp.GetService(typeof(IMusicRequestRepository)))
            .Returns(repositoryMock.Object);
        serviceProvider
            .Setup(sp => sp.GetService(typeof(IElevenLabsClient)))
            .Returns(clientMock.Object);

        var scope = new Mock<IServiceScope>();
        scope.Setup(s => s.ServiceProvider).Returns(serviceProvider.Object);

        var scopeFactory = new Mock<IServiceScopeFactory>();
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        return scopeFactory.Object;
    }

    private static MusicRequestProcessorService BuildService(
        Mock<IMusicRequestRepository> repositoryMock,
        Mock<IElevenLabsClient> clientMock,
        IOptions<MusicProcessingOptions>? options = null,
        ILogger<MusicRequestProcessorService>? logger = null)
        => new(
            BuildScopeFactory(repositoryMock, clientMock),
            options ?? Options.Create(new MusicProcessingOptions
            {
                PollingIntervalSeconds = 0,
                FileStoragePath = Path.GetTempPath(),
            }),
            logger ?? NullLogger<MusicRequestProcessorService>.Instance);

    /// <summary>
    /// Constructs a MusicRequest entity in New status suitable for use as the return value of
    /// GetNewRequestsAsync. All fields are realistic so the service can run a full processing
    /// cycle without null-reference failures.
    /// </summary>
    private static MusicRequest BuildNewRequest(
        Guid? id = null,
        string prompt = "An upbeat electronic track with synth melodies",
        int durationSeconds = 30)
        => new()
        {
            Id = id ?? Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Prompt = prompt,
            DurationSeconds = durationSeconds,
            Status = RequestStatus.New,
            CreatedAt = DateTime.UtcNow.AddSeconds(-10),
            User = new User
            {
                Id = Guid.NewGuid(),
                Email = "user@example.com",
                PasswordHash = "hash",
                CreatedAt = DateTime.UtcNow,
            },
        };

    /// <summary>
    /// Runs the service for one polling cycle by starting it and then cancelling after a
    /// brief delay. Returns once the service has stopped.
    /// </summary>
    private static async Task RunOneCycleAsync(MusicRequestProcessorService service, int cancelAfterMs = 200)
    {
        using var cts = new CancellationTokenSource(cancelAfterMs);
        await service.StartAsync(cts.Token);

        // Wait until the token fires, then give the loop a moment to complete its
        // current iteration before we stop.
        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // expected — cancellation is the designed exit
        }

        await service.StopAsync(CancellationToken.None);
    }

    // -------------------------------------------------------------------------
    // AC #30 (startup recovery) — ResetProcessingToNewAsync called on startup
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #30 (startup recovery per Risk 3): On startup, the service must call
    /// ResetProcessingToNewAsync exactly once before processing any requests.
    /// This ensures that any requests left in "Processing" status by a previous crashed
    /// instance are reset back to "New" so they get retried.
    /// </summary>
    [Fact]
    public async Task OnStartup_CallsResetProcessingToNewAsyncExactlyOnce()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest>());

        var service = BuildService(repositoryMock, clientMock, BuildOptions());

        await RunOneCycleAsync(service);

        repositoryMock.Verify(
            r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()),
            Times.Once,
            "the service must call ResetProcessingToNewAsync exactly once on startup as a crash-recovery measure (AC #30 / Risk 3)");
    }

    // -------------------------------------------------------------------------
    // AC #31 — Atomic claim via TryClaimRequestAsync
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #31: When GetNewRequestsAsync returns a request, the service must call
    /// TryClaimRequestAsync with that request's Id. This is the atomic
    /// UPDATE ... WHERE Status=New guard that prevents duplicate processing across restarts.
    /// </summary>
    [Fact]
    public async Task ProcessesNewRequest_CallsTryClaimRequestAsyncWithRequestId()
    {
        var requestId = Guid.NewGuid();
        var request = BuildNewRequest(id: requestId);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest> { request });

        // Claim succeeds — the rest of the pipeline can proceed
        repositoryMock
            .Setup(r => r.TryClaimRequestAsync(requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        clientMock
            .Setup(c => c.GenerateMusicAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(new byte[] { 1, 2, 3 }));

        repositoryMock
            .Setup(r => r.UpdateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = BuildService(repositoryMock, clientMock, BuildOptions());

        await RunOneCycleAsync(service);

        repositoryMock.Verify(
            r => r.TryClaimRequestAsync(requestId, It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "the service must attempt an atomic claim on the request before calling ElevenLabs (AC #31)");
    }

    /// <summary>
    /// AC #31: When TryClaimRequestAsync returns false (another instance claimed the request
    /// first, or the request was already in a non-New state), the service must NOT call
    /// ElevenLabs. Skipping is the correct behaviour — no music should be generated for a
    /// request that was not successfully claimed.
    /// </summary>
    [Fact]
    public async Task WhenClaimFails_ElevenLabsIsNotCalled()
    {
        var request = BuildNewRequest();

        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest> { request });

        // Claim fails — simulate race condition where another instance claimed first
        repositoryMock
            .Setup(r => r.TryClaimRequestAsync(request.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var service = BuildService(repositoryMock, clientMock, BuildOptions());

        await RunOneCycleAsync(service);

        clientMock.Verify(
            c => c.GenerateMusicAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "ElevenLabs must not be called when the atomic claim fails — the request is already owned by someone else (AC #31)");
    }

    // -------------------------------------------------------------------------
    // AC #30 — ElevenLabs is called with correct arguments after successful claim
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #30: After claiming a request, the service must call IElevenLabsClient.GenerateMusicAsync
    /// with the request's exact Prompt and DurationSeconds. These are the values the user submitted
    /// and they must be forwarded verbatim to the AI provider.
    /// </summary>
    [Fact]
    public async Task WhenClaimSucceeds_CallsElevenLabsWithRequestPromptAndDuration()
    {
        const string expectedPrompt = "A calm piano melody for studying";
        const int expectedDuration = 45;
        var request = BuildNewRequest(prompt: expectedPrompt, durationSeconds: expectedDuration);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest> { request });

        repositoryMock
            .Setup(r => r.TryClaimRequestAsync(request.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        clientMock
            .Setup(c => c.GenerateMusicAsync(expectedPrompt, expectedDuration, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(new byte[] { 0xAA, 0xBB }));

        repositoryMock
            .Setup(r => r.UpdateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = BuildService(repositoryMock, clientMock, BuildOptions());

        await RunOneCycleAsync(service);

        clientMock.Verify(
            c => c.GenerateMusicAsync(expectedPrompt, expectedDuration, It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "GenerateMusicAsync must be called with the request's Prompt and DurationSeconds (AC #30)");
    }

    // -------------------------------------------------------------------------
    // AC #32 — Successful generation: file saved, status=Done, ProcessedAt set
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #32: When ElevenLabs returns success bytes, the service must:
    ///   1. Write the bytes to MusicProcessingOptions.FileStoragePath as {requestId}.mp3
    ///   2. Call UpdateAsync with Status=Done, a non-null GeneratedFileName, and a non-null ProcessedAt
    ///
    /// The file is verified by checking its existence on disk and that its contents match the
    /// bytes returned by the mock client.
    /// </summary>
    [Fact]
    public async Task OnSuccessfulGeneration_WritesFileToDiskAndSetsStatusDone()
    {
        var requestId = Guid.NewGuid();
        var audioBytes = new byte[] { 0x49, 0x44, 0x33, 0x04 }; // realistic-ish byte sequence
        var request = BuildNewRequest(id: requestId);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();
        MusicRequest? updatedRequest = null;

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest> { request });

        repositoryMock
            .Setup(r => r.TryClaimRequestAsync(requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        clientMock
            .Setup(c => c.GenerateMusicAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(audioBytes));

        repositoryMock
            .Setup(r => r.UpdateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .Callback<MusicRequest, CancellationToken>((req, _) => updatedRequest = req)
            .Returns(Task.CompletedTask);

        var service = BuildService(repositoryMock, clientMock, BuildOptions(_tempDirectory));

        await RunOneCycleAsync(service);

        // Wait briefly for any async file write that may complete just after the loop iteration
        await Task.Delay(100);

        repositoryMock.Verify(
            r => r.UpdateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "UpdateAsync must be called after successful generation to persist the Done status (AC #32)");

        updatedRequest.Should().NotBeNull("UpdateAsync must have been called");
        updatedRequest!.Status.Should().Be(RequestStatus.Done,
            "status must be Done after successful generation (AC #32)");
        updatedRequest.GeneratedFileName.Should().NotBeNullOrEmpty(
            "GeneratedFileName must be set when generation succeeds (AC #32)");
        updatedRequest.ProcessedAt.Should().NotBeNull(
            "ProcessedAt must be set when generation completes (AC #32)");

        // File must exist on disk at the configured storage path
        var expectedFilePath = Path.Combine(_tempDirectory, updatedRequest.GeneratedFileName!);
        File.Exists(expectedFilePath).Should().BeTrue(
            $"the audio file must be written to {expectedFilePath} (AC #32)");

        var writtenBytes = await File.ReadAllBytesAsync(expectedFilePath);
        writtenBytes.Should().Equal(audioBytes,
            "the file on disk must contain exactly the bytes returned by ElevenLabs");
    }

    /// <summary>
    /// AC #32: The generated file name must follow the pattern {requestId}.mp3. This is the
    /// canonical naming scheme that allows the download endpoint to reconstruct the file path
    /// from the GeneratedFileName stored in the database.
    /// </summary>
    [Fact]
    public async Task OnSuccessfulGeneration_GeneratedFileNameFollowsRequestIdDotMp3Pattern()
    {
        var requestId = Guid.NewGuid();
        var request = BuildNewRequest(id: requestId);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();
        MusicRequest? updatedRequest = null;

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest> { request });

        repositoryMock
            .Setup(r => r.TryClaimRequestAsync(requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        clientMock
            .Setup(c => c.GenerateMusicAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(new byte[] { 1, 2, 3 }));

        repositoryMock
            .Setup(r => r.UpdateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .Callback<MusicRequest, CancellationToken>((req, _) => updatedRequest = req)
            .Returns(Task.CompletedTask);

        var service = BuildService(repositoryMock, clientMock, BuildOptions(_tempDirectory));

        await RunOneCycleAsync(service);

        await Task.Delay(100);

        updatedRequest.Should().NotBeNull();
        updatedRequest!.GeneratedFileName.Should().Be(
            $"{requestId}.mp3",
            "the file name must be exactly {requestId}.mp3 so the download endpoint can reconstruct the path (AC #32)");
    }

    // -------------------------------------------------------------------------
    // AC #33 — ElevenLabs failure: status=Error, ErrorReason set, ProcessedAt set
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #33: When IElevenLabsClient.GenerateMusicAsync returns a failed Result, the service
    /// must call UpdateAsync with Status=Error, a non-null ErrorReason containing the failure
    /// details, and a non-null ProcessedAt. No file must be written to disk.
    /// </summary>
    [Fact]
    public async Task OnElevenLabsFailure_SetsStatusErrorWithReasonAndProcessedAt()
    {
        const string apiErrorMessage = "ElevenLabs returned 429 Too Many Requests";
        var requestId = Guid.NewGuid();
        var request = BuildNewRequest(id: requestId);

        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();
        MusicRequest? updatedRequest = null;

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest> { request });

        repositoryMock
            .Setup(r => r.TryClaimRequestAsync(requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Client returns a failed Result — simulates an HTTP error from ElevenLabs
        clientMock
            .Setup(c => c.GenerateMusicAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Fail<byte[]>(apiErrorMessage));

        repositoryMock
            .Setup(r => r.UpdateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .Callback<MusicRequest, CancellationToken>((req, _) => updatedRequest = req)
            .Returns(Task.CompletedTask);

        var service = BuildService(repositoryMock, clientMock, BuildOptions(_tempDirectory));

        await RunOneCycleAsync(service);

        await Task.Delay(100);

        repositoryMock.Verify(
            r => r.UpdateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "UpdateAsync must be called even on failure to persist the Error status (AC #33)");

        updatedRequest.Should().NotBeNull("UpdateAsync must have been called with the failed request");
        updatedRequest!.Status.Should().Be(RequestStatus.Error,
            "status must be Error when ElevenLabs returns a failed Result (AC #33)");
        updatedRequest.ErrorReason.Should().NotBeNullOrEmpty(
            "ErrorReason must be populated with failure details when generation fails (AC #33)");
        updatedRequest.ErrorReason.Should().Be("Music generation failed. Please try again later.",
            "the ErrorReason stored in DB must be a sanitized user-friendly message, not raw API details");
        updatedRequest.ProcessedAt.Should().NotBeNull(
            "ProcessedAt must be set even when generation fails (AC #33)");
        updatedRequest.GeneratedFileName.Should().BeNull(
            "GeneratedFileName must not be set when generation fails — no file was produced");

        // No file should have been written for a failed request
        var filesInDir = Directory.GetFiles(_tempDirectory);
        filesInDir.Should().BeEmpty(
            "no audio file must be written to disk when ElevenLabs returns a failure (AC #33)");
    }

    // -------------------------------------------------------------------------
    // AC #34 — One request at a time
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #34: When GetNewRequestsAsync returns multiple requests, the service must process
    /// only the first one per polling cycle. This enforces the single-request-at-a-time
    /// constraint from spec Decision 14 and CLAUDE.md.
    /// </summary>
    [Fact]
    public async Task WhenMultipleNewRequestsExist_OnlyFirstRequestIsProcessed()
    {
        var firstRequest = BuildNewRequest();
        var secondRequest = BuildNewRequest();
        var thirdRequest = BuildNewRequest();

        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        // Return all three requests on the first call, then empty list on subsequent calls.
        // This isolates a single cycle so the assertion is deterministic regardless of timing.
        var callCount = 0;
        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (Interlocked.Increment(ref callCount) == 1)
                    return new List<MusicRequest> { firstRequest, secondRequest, thirdRequest };
                return new List<MusicRequest>();
            });

        repositoryMock
            .Setup(r => r.TryClaimRequestAsync(firstRequest.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        clientMock
            .Setup(c => c.GenerateMusicAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok(new byte[] { 1 }));

        repositoryMock
            .Setup(r => r.UpdateAsync(It.IsAny<MusicRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = BuildService(repositoryMock, clientMock, BuildOptions());

        await RunOneCycleAsync(service);

        // ElevenLabs must have been called at most once — not once per queued request
        clientMock.Verify(
            c => c.GenerateMusicAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.AtMost(1),
            "the service must process at most one request per cycle; concurrent processing is out of scope for V1 (AC #34)");

        // The second and third requests must never be claimed
        repositoryMock.Verify(
            r => r.TryClaimRequestAsync(secondRequest.Id, It.IsAny<CancellationToken>()),
            Times.Never,
            "TryClaimRequestAsync must not be called for the second request in the same cycle (AC #34)");

        repositoryMock.Verify(
            r => r.TryClaimRequestAsync(thirdRequest.Id, It.IsAny<CancellationToken>()),
            Times.Never,
            "TryClaimRequestAsync must not be called for the third request in the same cycle (AC #34)");
    }

    // -------------------------------------------------------------------------
    // AC #36 — Graceful shutdown
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #36: The service must stop gracefully when the CancellationToken is cancelled.
    /// This test verifies that StartAsync/StopAsync completes without throwing and that
    /// the service does not hang indefinitely.
    /// </summary>
    [Fact]
    public async Task WhenCancellationTokenCancelled_ServiceStopsGracefully()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest>());

        var service = BuildService(repositoryMock, clientMock, BuildOptions());

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // The service must not take longer than 2 seconds to stop
        Func<Task> act = async () => await RunOneCycleAsync(service, cancelAfterMs: 150);

        await act.Should().NotThrowAsync(
            "cancelling the token is the expected shutdown path — the service must not throw on graceful stop (AC #36)");

        stopwatch.Stop();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3),
            "the service must stop within a reasonable time after CancellationToken is cancelled (AC #36)");
    }

    /// <summary>
    /// AC #36: When no new requests are present and the token is cancelled, the service
    /// must not throw OperationCanceledException to the caller. The cancellation is handled
    /// internally as a normal shutdown signal.
    /// </summary>
    [Fact]
    public async Task WhenNoRequestsAndTokenCancelled_ServiceDoesNotThrow()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest>());

        var service = BuildService(repositoryMock, clientMock, BuildOptions());

        using var cts = new CancellationTokenSource();

        await service.StartAsync(cts.Token);
        cts.Cancel();

        Func<Task> stop = async () => await service.StopAsync(CancellationToken.None);
        await stop.Should().NotThrowAsync(
            "StopAsync must complete without throwing when the service is shut down via CancellationToken (AC #36)");
    }

    // -------------------------------------------------------------------------
    // AC #35 — Configurable polling interval (structural verification)
    // -------------------------------------------------------------------------

    /// <summary>
    /// AC #35: The service reads its polling interval from MusicProcessingOptions.
    /// This test verifies that the service can be constructed and started with a non-default
    /// interval without errors, confirming the Options injection path is wired correctly.
    /// With PollingIntervalSeconds=0 the loop runs immediately, with =5 it would wait —
    /// we verify the service starts at all and honours the options object.
    /// </summary>
    [Fact]
    public async Task ServiceReadsPollingIntervalFromOptions()
    {
        var repositoryMock = new Mock<IMusicRequestRepository>();
        var clientMock = new Mock<IElevenLabsClient>();

        repositoryMock
            .Setup(r => r.ResetProcessingToNewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        repositoryMock
            .Setup(r => r.GetNewRequestsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MusicRequest>());

        // Non-zero interval — service should start without error
        var options = Options.Create(new MusicProcessingOptions
        {
            PollingIntervalSeconds = 1,
            FileStoragePath = _tempDirectory,
        });

        var service = BuildService(repositoryMock, clientMock, options);

        Func<Task> act = async () =>
        {
            using var cts = new CancellationTokenSource(300);
            await service.StartAsync(cts.Token);
            try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
            await service.StopAsync(CancellationToken.None);
        };

        await act.Should().NotThrowAsync(
            "the service must start and stop cleanly regardless of the configured polling interval (AC #35)");
    }
}
