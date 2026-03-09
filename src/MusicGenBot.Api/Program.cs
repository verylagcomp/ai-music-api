using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using MusicGenBot.Api.Auth;
using MusicGenBot.Api.BackgroundServices;
using MusicGenBot.Api.Middleware;
using MusicGenBot.Api.Services;
using MusicGenBot.Core.Entities;
using MusicGenBot.Core.Interfaces;
using MusicGenBot.DAL;
using MusicGenBot.DAL.Repositories;
using MusicGenBot.Integrations.ElevenLabs.DependencyInjection;
using NLog;
using NLog.Web;

var logger = LogManager.Setup().LoadConfigurationFromFile("nlog.config").GetCurrentClassLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Logging.ClearProviders();
    builder.Host.UseNLog();

    var configuration = builder.Configuration;

    builder.Services.AddDbContext<MusicGenBotDbContext>(options =>
        options.UseSqlServer(configuration.GetConnectionString("DefaultConnection")));

    builder.Services.AddScoped<IUserRepository, UserRepository>();
    builder.Services.AddScoped<IMusicRequestRepository, MusicRequestRepository>();
    builder.Services.AddScoped<IAuthService, AuthService>();
    builder.Services.AddScoped<IMusicService, MusicService>();
    builder.Services.AddScoped<ITokenService, TokenService>();
    builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();

    builder.Services.AddElevenLabsIntegration(configuration);

    builder.Services.Configure<JwtOptions>(configuration.GetSection("Jwt"));
    builder.Services.Configure<MusicProcessingOptions>(configuration.GetSection("MusicProcessing"));

    builder.Services.AddHostedService<MusicRequestProcessorService>();

    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddProblemDetails();

    var jwtOptions = configuration.GetSection("Jwt").Get<JwtOptions>()!;
    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = jwtOptions.Issuer,
                ValidAudience = jwtOptions.Audience,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.Secret)),
            };
        });

    builder.Services.AddAuthorization();

    builder.Services.AddControllers();
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();

    builder.Services.AddHealthChecks()
        .AddSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")!);

    var app = builder.Build();

    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<MusicGenBotDbContext>();
        var startupLogger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
        startupLogger.LogInformation("Applying database migrations...");
        db.Database.Migrate();
        startupLogger.LogInformation("Database migrations applied successfully");
    }

    app.UseExceptionHandler();

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }

    app.UseAuthentication();
    app.UseAuthorization();

    app.MapControllers();

    app.MapHealthChecks("/health", new HealthCheckOptions
    {
        ResponseWriter = async (context, _) =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"status\":\"Healthy\"}");
        },
    });

    app.Run();
}
catch (Exception ex)
{
    logger.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    LogManager.Shutdown();
}
