# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

**MusicGenBot** is an ASP.NET Core 8.0 REST API that generates music using ElevenLabs AI. It serves as a backend for multiple clients (web app, Telegram bot, mobile app) and uses an async request-response pattern with polling for long-running music generation tasks.

---

## Build and Run Commands

```bash
# Restore dependencies
dotnet restore

# Build the solution
dotnet build MusicGenBot.sln

# Run the API (from repository root)
dotnet run --project src/MusicGenBot.Api

# Run tests
dotnet test tests/MusicGenBot.Tests

# Apply EF Core migrations (usually auto-applied on startup)
dotnet ef database update --project src/MusicGenBot.DAL --startup-project src/MusicGenBot.Api

# Create a new EF Core migration
dotnet ef migrations add <MigrationName> --project src/MusicGenBot.DAL --startup-project src/MusicGenBot.Api

# Docker build
docker build -f deploy/Dockerfile -t musicgenbot-api .

# Docker run (dev)
docker run -p 5000:8080 --env-file .env musicgenbot-api
```

The API runs with Swagger enabled at `/swagger` in Development environment.

---

## Tech Stack

| Component | Technology |
|-----------|-----------|
| Framework | ASP.NET Core 8.0 |
| ORM | Entity Framework Core 8.x with SQL Server |
| Auth | JWT Bearer tokens (Microsoft.AspNetCore.Authentication.JwtBearer) |
| Error Handling | FluentResults |
| Logging | NLog |
| API Docs | Swagger / OpenAPI (Swashbuckle) |
| Music AI | ElevenLabs API |
| Testing | xUnit + Moq + FluentAssertions |
| Deploy | Docker + Azure App Service |

---

## Project Structure

```
/
├── _tasks/                                    # Task descriptions and tracking
├── deploy/                                    # Docker, Azure deployment configs
│   ├── Dockerfile
│   └── azure/
├── src/
│   ├── MusicGenBot.Api/                       # Web API layer (entry point)
│   │   ├── Controllers/                       # REST API endpoints
│   │   ├── BackgroundServices/                # Hosted services for async processing
│   │   ├── DTO/                               # API request/response models
│   │   ├── Services/                          # Application services (thin orchestrators)
│   │   ├── Auth/                              # JWT configuration, token service
│   │   ├── Middleware/                         # Global exception handler, logging
│   │   └── Program.cs                         # DI, middleware, startup
│   ├── MusicGenBot.Core/                      # Domain layer
│   │   ├── Entities/                          # Domain models (MusicRequest, User, etc.)
│   │   ├── Enums/                             # RequestStatus, UserRole, etc.
│   │   ├── Interfaces/                        # Repository and service contracts
│   │   └── Results/                           # FluentResults wrappers if needed
│   ├── MusicGenBot.DAL/                       # Data Access Layer
│   │   ├── MusicGenBotDbContext.cs
│   │   ├── Migrations/
│   │   └── Repositories/                      # Repository implementations
│   └── MusicGenBot.Integrations.ElevenLabs/   # ElevenLabs API client
│       ├── IElevenLabsClient.cs
│       ├── ElevenLabsClient.cs
│       ├── ElevenLabsOptions.cs
│       └── DependencyInjection/               # AddElevenLabsIntegration() extension
├── tests/
│   └── MusicGenBot.Tests/                     # xUnit test project
├── CLAUDE.md
└── MusicGenBot.sln
```

### Project Dependencies

```
MusicGenBot.Api
  ├── MusicGenBot.Core
  ├── MusicGenBot.DAL
  └── MusicGenBot.Integrations.ElevenLabs

MusicGenBot.DAL
  └── MusicGenBot.Core

MusicGenBot.Integrations.ElevenLabs
  └── (standalone — no project references, communicates via interfaces in Core)

MusicGenBot.Tests
  ├── MusicGenBot.Api
  ├── MusicGenBot.Core
  └── MusicGenBot.Integrations.ElevenLabs
```

---

## Architecture Decisions & Patterns

### 1. Async Request-Response (Polling Pattern)

Music generation is a long-running operation. The API uses a submit-then-poll pattern:

```
Client                    API                     BackgroundService          ElevenLabs
  │                        │                            │                        │
  ├──POST /api/music/requests──>│                       │                        │
  │<──201 {requestId, status:New}│                      │                        │
  │                        │   (DB: Status=New)         │                        │
  │                        │                            │                        │
  │                        │<──Poll DB for New──────────┤                        │
  │                        │                            ├──Generate music───────>│
  │                        │   (DB: Status=Processing)  │                        │
  │                        │                            │<──audio/mpeg──────────┤
  │                        │   (DB: Status=Done)        │                        │
  │                        │                            │                        │
  ├──GET /api/music/requests/{id}─>│                    │                        │
  │<──200 {status:Done, downloadUrl}│                   │                        │
  │                        │                            │                        │
  ├──GET /api/music/files/{name}──>│                    │                        │
  │<──200 audio/mpeg───────┤                            │                        │
```

**Request statuses:** New(0) -> Processing(1) -> Done(2) | Error(3)

### 2. Background Service Processing

A `MusicRequestProcessorService` (IHostedService) runs on a timer:
- Polls the database for requests with `Status = New`
- Sends them to ElevenLabs via `IElevenLabsClient`
- Saves the generated audio file to disk
- Updates the request status to Done or Error

Design considerations:
- Only one request processed at a time to respect API rate limits
- Configurable polling interval via Options pattern
- Graceful shutdown via CancellationToken

### 3. Options Pattern

All configuration uses strongly-typed options classes bound from `appsettings.json`:

```csharp
// In Program.cs
services.Configure<ElevenLabsOptions>(configuration.GetSection("ElevenLabs"));
services.Configure<JwtOptions>(configuration.GetSection("Jwt"));
services.Configure<MusicProcessingOptions>(configuration.GetSection("MusicProcessing"));
```

Options classes:
- `ElevenLabsOptions` — API key, base URL, timeout, default duration, output path
- `JwtOptions` — Secret, Issuer, Audience, ExpirationMinutes
- `MusicProcessingOptions` — polling interval, max retries, file storage path

### 4. FluentResults for Error Handling

Use `FluentResults` for service-layer operations instead of throwing exceptions:

```csharp
public async Task<Result<MusicGenerationResult>> GenerateMusicAsync(...)
{
    if (string.IsNullOrWhiteSpace(prompt))
        return Result.Fail("Prompt is required");

    // ... generation logic
    return Result.Ok(new MusicGenerationResult { ... });
}
```

Controllers translate `Result` objects to HTTP responses:
- `result.IsSuccess` -> 200/201
- `result.IsFailed` -> 400/500 depending on error type

### 5. Integration Registration Pattern

Each integration exposes an `IServiceCollection` extension method:

```csharp
// In Program.cs
services.AddElevenLabsIntegration(configuration);  // Registers client + options
```

Named `HttpClient` configured inside the extension:
```csharp
services.AddHttpClient<IElevenLabsClient, ElevenLabsClient>((sp, client) => {
    var options = sp.GetRequiredService<IOptions<ElevenLabsOptions>>().Value;
    client.BaseAddress = new Uri(options.BaseUrl);
    client.DefaultRequestHeaders.Add("xi-api-key", options.ApiKey);
    client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
});
```

---

## Authentication: JWT Bearer

The API uses JWT Bearer tokens. All clients (web app, Telegram bot, mobile) authenticate the same way.

### Flow
1. Client calls `POST /api/auth/login` with credentials
2. API validates credentials, returns JWT access token (+ optional refresh token)
3. Client includes `Authorization: Bearer {token}` on all subsequent requests

### Configuration (`appsettings.json`)
```json
{
  "Jwt": {
    "Secret": "...",
    "Issuer": "MusicGenBot",
    "Audience": "MusicGenBot.Clients",
    "ExpirationMinutes": 60
  }
}
```

### Auth Middleware
- `[Authorize]` attribute on controllers/actions requiring auth
- `[AllowAnonymous]` for public endpoints (health check, auth endpoints)
- Claims-based user identification (`UserId` claim in JWT)

---

## API Endpoints

### Authentication
| Method | Route | Description | Auth |
|--------|-------|-------------|------|
| POST | `/api/auth/register` | Register new user | No |
| POST | `/api/auth/login` | Login, get JWT token | No |
| POST | `/api/auth/refresh` | Refresh expired token | No |

### Music Generation
| Method | Route | Description | Auth |
|--------|-------|-------------|------|
| POST | `/api/music/requests` | Submit music generation request | Yes |
| GET | `/api/music/requests/{id}` | Poll request status | Yes |
| GET | `/api/music/files/{fileName}` | Download generated audio file | Yes |
| GET | `/api/music/requests` | List user's requests (paginated) | Yes |

### System
| Method | Route | Description | Auth |
|--------|-------|-------------|------|
| GET | `/health` | Health check | No |
| GET | `/swagger` | API documentation (Dev only) | No |

### Request/Response Examples

**Create request:**
```
POST /api/music/requests
Authorization: Bearer {token}
Content-Type: application/json

{
  "prompt": "An upbeat electronic track with synth melodies",
  "durationSeconds": 30
}

Response 201:
{
  "requestId": "guid",
  "status": "New",
  "createdAt": "2026-01-01T00:00:00Z"
}
```

**Poll status:**
```
GET /api/music/requests/{id}
Authorization: Bearer {token}

Response 200 (processing):
{
  "requestId": "guid",
  "status": "Processing"
}

Response 200 (done):
{
  "requestId": "guid",
  "status": "Done",
  "downloadUrl": "https://host/api/music/files/abc123.mp3",
  "generatedAt": "2026-01-01T00:01:30Z"
}
```

---

## ElevenLabs Integration Details

### API Communication
- Base URL: `https://api.elevenlabs.io/v1/`
- Authentication: `xi-api-key` header
- Endpoint: `POST /music/generate`
- Request body: JSON with `model_id`, `prompt`, `duration`
- Response: binary `audio/mpeg` or `multipart` response containing audio

### Response Parsing
ElevenLabs may return:
1. **Direct `audio/mpeg`** — save bytes directly
2. **Multipart response** — parse boundary, extract audio part, save bytes

The `ElevenLabsClient` handles both formats transparently.

### Configuration (`appsettings.json`)
```json
{
  "ElevenLabs": {
    "ApiKey": "xi-...",
    "BaseUrl": "https://api.elevenlabs.io/v1/",
    "TimeoutSeconds": 120,
    "DefaultOutputPath": "generated/music",
    "DefaultDurationSeconds": 30
  }
}
```

### Error Handling
- HTTP errors logged with status code and response body
- Errors stored in `MusicRequest.ErrorReason` for client visibility
- No automatic retries (to avoid duplicate API credit consumption)

---

## Development Guidelines

### Coding Style
- File-scoped namespaces: `namespace MusicGenBot.Core.Entities;`
- Nullable reference types enabled across all projects
- `async/await` everywhere — no `.Result` or `.Wait()`
- Use `CancellationToken` on all async methods
- Constructor injection for all dependencies
- No `static` service classes
- DTOs separate from domain entities (never expose EF entities in API responses)

### Naming Conventions
| Item | Convention | Example |
|------|-----------|---------|
| Interfaces | `I` prefix | `IElevenLabsClient` |
| Options classes | `*Options` suffix | `ElevenLabsOptions` |
| DTOs | `*Dto` suffix | `MusicGenerationRequestDto` |
| Background services | `*ProcessorService` | `MusicRequestProcessorService` |
| Async methods | `*Async` suffix | `GenerateMusicAsync` |
| DB context | `*DbContext` | `MusicGenBotDbContext` |
| DI extensions | `Add*` / `Use*` | `AddElevenLabsIntegration()` |
| Test classes | `*Tests` suffix | `MusicGenerationControllerTests` |

### Project Conventions
- All source projects under `src/`
- All test projects under `tests/`
- Each integration gets its own project: `MusicGenBot.Integrations.{Provider}`
- Each integration exposes a `DependencyInjection/` folder with `IServiceCollection` extension
- Domain entities live in `MusicGenBot.Core/Entities/`
- Interfaces live in `MusicGenBot.Core/Interfaces/`
- EF migrations auto-applied on startup in Development

### Error Handling
- Use `FluentResults` in service layer
- Use `GlobalExceptionHandler` middleware for unhandled exceptions
- Never swallow exceptions silently — always log
- Return meaningful error messages in API responses (but no stack traces in Production)

### Logging
- NLog configured in `nlog.config`
- Use structured logging: `_logger.LogInformation("Processing request {RequestId}", id)`
- Log levels: Debug for detailed flow, Information for key events, Warning for recoverable issues, Error for failures
- Never log sensitive data (API keys, tokens, passwords)

---

## Configuration

`appsettings.json` sections:

| Section | Purpose |
|---------|---------|
| `ConnectionStrings:DefaultConnection` | SQL Server connection string |
| `Jwt` | JWT auth settings (Secret, Issuer, Audience, Expiration) |
| `ElevenLabs` | ElevenLabs API key, URL, timeout, output settings |
| `MusicProcessing` | Background service polling interval, file storage |
| `NLog` | Logging configuration |

**Never commit secrets.** Use:
- `appsettings.Development.json` (gitignored) for local dev
- Environment variables or Azure Key Vault for production

---

## Testing Approach

- **xUnit** as the test framework
- **Moq** for mocking interfaces
- **FluentAssertions** for readable assertions
- Test project: `tests/MusicGenBot.Tests/`

### Test Structure
```
tests/MusicGenBot.Tests/
├── Controllers/           # Controller tests (mock services)
├── Services/              # Service-layer tests (mock repos + clients)
├── Integrations/          # Integration client tests (mock HttpClient)
└── Helpers/               # Test utilities, fixtures
```

### What to Test
- Controller action return types and status codes
- Service-layer business logic and FluentResults outcomes
- Background service processing logic
- ElevenLabs client request formatting and response parsing
- JWT token generation and validation

### What NOT to Test (Unless Asked)
- EF Core migrations
- Startup/DI registration
- Third-party library internals

---

## Deployment

### Docker
- `deploy/Dockerfile` — multi-stage build (restore -> build -> publish -> runtime)
- Base image: `mcr.microsoft.com/dotnet/aspnet:8.0`
- Build image: `mcr.microsoft.com/dotnet/sdk:8.0`
- Exposed port: 8080

### Azure
- Azure App Service (Linux container)
- Azure SQL Database
- Azure Key Vault for secrets
- Azure Blob Storage for generated audio files (production alternative to local disk)

### Environment Variables (Production)
```
ConnectionStrings__DefaultConnection=...
Jwt__Secret=...
ElevenLabs__ApiKey=...
ASPNETCORE_ENVIRONMENT=Production
```

---

## Database Schema (Key Tables)

| Table | Key Fields |
|-------|------------|
| `Users` | Id, Email, PasswordHash, Role, CreatedAt |
| `MusicRequests` | Id (Guid), UserId, Prompt, DurationSeconds, Status, GeneratedFileName, ErrorReason, CreatedAt, ProcessedAt |
| `RefreshTokens` | Id, UserId, Token, ExpiresAt, IsRevoked |

---

## Key Commands Quick Reference

```bash
# Development
dotnet restore                                    # Restore NuGet packages
dotnet build MusicGenBot.sln                      # Build solution
dotnet run --project src/MusicGenBot.Api           # Run API locally
dotnet watch --project src/MusicGenBot.Api         # Run with hot reload
dotnet test tests/MusicGenBot.Tests               # Run all tests
dotnet test --filter "ClassName~Controller"        # Run specific tests

# EF Core Migrations
dotnet ef migrations add <Name> --project src/MusicGenBot.DAL --startup-project src/MusicGenBot.Api
dotnet ef database update --project src/MusicGenBot.DAL --startup-project src/MusicGenBot.Api
dotnet ef migrations remove --project src/MusicGenBot.DAL --startup-project src/MusicGenBot.Api

# Docker
docker build -f deploy/Dockerfile -t musicgenbot-api .
docker run -p 5000:8080 --env-file .env musicgenbot-api

# Swagger
# Navigate to http://localhost:5000/swagger after starting the API
```

---

## Scope Control

- Only modify code directly requested
- Do not add "nice to have" features
- Do not refactor adjacent code unless asked
- Keep changes focused on a single concern

## Decision Rules

1. **User decides** scope, priorities, and timing
2. **Claude proposes** options with trade-offs
3. **When uncertain** — ask rather than assume
4. **No time estimates** — focus on what, not when
