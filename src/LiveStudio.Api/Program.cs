
using LiveStudio.Application.Abstractions;
using LiveStudio.Infrastructure;
using LiveStudio.Infrastructure.Persistence;
using LiveStudio.Infrastructure.YouTube;

var builder = WebApplication.CreateBuilder(args);

// --------------------------------------------------
// Services
// --------------------------------------------------

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

builder.Services.AddInfrastructure(builder.Configuration);

// CORS
var allowedOrigins =
    builder.Configuration.GetSection("Cors:Origins").Get<string[]>()
    ?? ["http://localhost:5200"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("Dashboard", policy =>
    {
        policy
            .WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

// --------------------------------------------------
// Build Application
// --------------------------------------------------

var app = builder.Build();

// --------------------------------------------------
// Database Initialization
// --------------------------------------------------

try
{
    using var scope = app.Services.CreateScope();

    var db = scope.ServiceProvider
        .GetRequiredService<LiveStudioDbContext>();

    await db.Database.EnsureCreatedAsync();

    app.Logger.LogInformation(
        "SQLite database initialized successfully.");
}
catch (Exception ex)
{
    app.Logger.LogCritical(
        ex,
        "Failed to initialize SQLite database.");

    throw;
}

// --------------------------------------------------
// Middleware
// --------------------------------------------------

app.UseExceptionHandler();
app.UseCors("Dashboard");

// OpenAPI
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// --------------------------------------------------
// Health Check
// --------------------------------------------------

app.MapHealthChecks("/health");

// --------------------------------------------------
// System Status
// --------------------------------------------------

app.MapGet("/api/v1/system/status", () =>
{
    return Results.Ok(new
    {
        application = "LiveStudio",
        version = "0.1.0",
        environment = app.Environment.EnvironmentName,
        database = "SQLite",
        utcNow = DateTimeOffset.UtcNow
    });
});

// --------------------------------------------------
// YouTube OAuth - Start
// --------------------------------------------------

app.MapGet("/api/v1/youtube/oauth/start",
    (YouTubeLiveService youtube) =>
    {
        try
        {
            return Results.Redirect(
                youtube.CreateAuthorizationUrl());
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(
                ex.Message,
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    });

// --------------------------------------------------
// YouTube OAuth - Callback
// --------------------------------------------------

app.MapGet("/api/v1/youtube/oauth/callback",
    async (
        string? code,
        string? state,
        string? error,
        YouTubeLiveService youtube,
        CancellationToken ct) =>
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            return Results.Problem(
                $"Google authorization was not completed: {error}",
                statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            await youtube.CompleteAuthorizationAsync(
                code ?? string.Empty,
                state ?? string.Empty,
                ct);

            return Results.Ok(new
            {
                connected = true,
                message = "YouTube channel connected successfully."
            });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(
                ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }
    });

// --------------------------------------------------
// YouTube Connection Status
// --------------------------------------------------

app.MapGet("/api/v1/youtube/connection",
    async (
        IYouTubeLiveService youtube,
        CancellationToken ct) =>
    {
        return Results.Ok(
            await youtube.GetConnectionStatusAsync(ct));
    });

// --------------------------------------------------
// YouTube Channel Details
// --------------------------------------------------

app.MapGet("/api/v1/youtube/channel",
    async (IYouTubeLiveService youtube, CancellationToken ct) =>
    {
        try
        {
            return Results.Ok(await youtube.GetChannelDetailsAsync(ct));
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(
                ex.Message,
                statusCode: StatusCodes.Status409Conflict);
        }
    });

// --------------------------------------------------
// YouTube Broadcasts - List
// --------------------------------------------------

app.MapGet("/api/v1/youtube/broadcasts",
    async (
        IYouTubeLiveService youtube,
        CancellationToken ct) =>
    {
        try
        {
            return Results.Ok(await youtube.GetBroadcastsAsync(ct));
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(
                ex.Message,
                statusCode: StatusCodes.Status409Conflict);
        }
    });

// --------------------------------------------------
// YouTube Broadcasts - Create
// --------------------------------------------------

app.MapPost("/api/v1/youtube/broadcasts",
    async (
        CreateBroadcastRequest request,
        IYouTubeLiveService youtube,
        CancellationToken ct) =>
    {
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            return Results.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    ["title"] = ["Title is required."]
                });
        }

        try
        {
            var result = await youtube.CreateBroadcastAsync(
                request,
                ct);

            return Results.Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(
                ex.Message,
                statusCode: StatusCodes.Status409Conflict);
        }
    });

// --------------------------------------------------
// Run
// --------------------------------------------------

app.Run();

public partial class Program;
