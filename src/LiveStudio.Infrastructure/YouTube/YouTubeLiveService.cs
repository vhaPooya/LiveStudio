using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LiveStudio.Application.Abstractions;
using LiveStudio.Domain.Entities;
using LiveStudio.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Memory;

namespace LiveStudio.Infrastructure.YouTube;

public sealed class YouTubeLiveService : IYouTubeLiveService
{
    private const string CredentialKey = "default";
    private const string CredentialPurpose = "LiveStudio.GoogleOAuth.Token.v1";
    private static readonly string[] Scopes =
    [
        "openid", "email", "profile",
        "https://www.googleapis.com/auth/youtube.readonly",
        "https://www.googleapis.com/auth/youtube"
    ];

    private readonly IConfiguration _configuration;
    private readonly LiveStudioDbContext _db;
    private readonly IDataProtector _protector;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IMemoryCache _cache;

    public YouTubeLiveService(IConfiguration configuration, LiveStudioDbContext db,
        IDataProtectionProvider protectionProvider, IHttpClientFactory httpFactory, IMemoryCache cache)
    {
        _configuration = configuration;
        _db = db;
        _protector = protectionProvider.CreateProtector(CredentialPurpose);
        _httpFactory = httpFactory;
        _cache = cache;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_configuration["GoogleOAuth:ClientId"])
        && !string.IsNullOrWhiteSpace(_configuration["GoogleOAuth:ClientSecret"])
        && !string.IsNullOrWhiteSpace(_configuration["GoogleOAuth:RedirectUri"]);

    public string CreateAuthorizationUrl()
    {
        EnsureConfigured();
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        _cache.Set($"google-oauth:{state}", verifier, TimeSpan.FromMinutes(10));

        var query = new Dictionary<string, string?>
        {
            ["client_id"] = _configuration["GoogleOAuth:ClientId"],
            ["redirect_uri"] = _configuration["GoogleOAuth:RedirectUri"],
            ["response_type"] = "code",
            ["scope"] = string.Join(' ', Scopes),
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["include_granted_scopes"] = "true",
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256"
        };
        return "https://accounts.google.com/o/oauth2/v2/auth?" + string.Join("&", query.Select(x =>
            $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value ?? string.Empty)}"));
    }

    public async Task CompleteAuthorizationAsync(string code, string state, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state)
            || !_cache.TryGetValue<string>($"google-oauth:{state}", out var verifier) || verifier is null)
            throw new InvalidOperationException("OAuth state is invalid or expired. Start the connection process again.");
        _cache.Remove($"google-oauth:{state}");

        var tokenResponse = await ExchangeCodeAsync(code, verifier, ct);
        var previous = await LoadTokensAsync(ct);
        if (string.IsNullOrWhiteSpace(tokenResponse.RefreshToken) && previous is not null)
            tokenResponse.RefreshToken = previous.RefreshToken;
        if (string.IsNullOrWhiteSpace(tokenResponse.RefreshToken))
            throw new InvalidOperationException("Google did not return a refresh token. Revoke the app's access in your Google Account and reconnect with consent.");

        var user = await GetUserInfoAsync(tokenResponse.AccessToken, ct);
        var channel = await GetMyChannelAsync(tokenResponse.AccessToken, ct);
        var tokens = new StoredTokens(tokenResponse.AccessToken, tokenResponse.RefreshToken!,
            DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, tokenResponse.ExpiresIn)), user.Sub, channel.Id, channel.Title,
            channel.ThumbnailUrl);
        await SaveTokensAsync(tokens, ct);

        var existing = await _db.Channels.FirstOrDefaultAsync(x => x.ChannelId == channel.Id, ct);
        if (existing is null)
        {
            _db.Channels.Add(new YouTubeChannel
            {
                GoogleSubject = user.Sub, ChannelId = channel.Id, Title = channel.Title,
                ThumbnailUrl = channel.ThumbnailUrl, ConnectedAt = DateTimeOffset.UtcNow, IsActive = true
            });
        }
        else
        {
            existing.GoogleSubject = user.Sub;
            existing.Title = channel.Title;
            existing.ThumbnailUrl = channel.ThumbnailUrl;
            existing.IsActive = true;
        }
        await _db.SaveChangesAsync(ct);
    }

    public async Task<YouTubeConnectionStatus> GetConnectionStatusAsync(CancellationToken ct)
    {
        if (!IsConfigured) return new(false, false, null);
        var tokens = await LoadTokensAsync(ct);
        return new(true, tokens is not null, tokens?.ChannelTitle);
    }

    public async Task<YouTubeChannelDetails> GetChannelDetailsAsync(CancellationToken ct)
    {
        var token = await GetValidAccessTokenAsync(ct);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://www.googleapis.com/youtube/v3/channels?part=snippet%2Cstatistics&mine=true");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _httpFactory.CreateClient("YouTube").SendAsync(request, ct);
        await EnsureYouTubeSuccess(response, ct);

        var payload = await response.Content.ReadFromJsonAsync<ChannelListResponse>(cancellationToken: ct)
            ?? new ChannelListResponse();
        var channel = payload.Items.FirstOrDefault()
            ?? throw new InvalidOperationException("No YouTube channel was found for the connected Google account.");

        return new YouTubeChannelDetails(
            channel.Id,
            channel.Snippet.Title,
            channel.Snippet.Description,
            channel.Snippet.CustomUrl,
            channel.Snippet.Thumbnails?.High?.Url
                ?? channel.Snippet.Thumbnails?.Medium?.Url
                ?? channel.Snippet.Thumbnails?.Default?.Url,
            ParseDate(channel.Snippet.PublishedAt),
            channel.Snippet.Country,
            ParseCount(channel.Statistics.SubscriberCount),
            channel.Statistics.HiddenSubscriberCount,
            ParseCount(channel.Statistics.ViewCount),
            ParseCount(channel.Statistics.VideoCount));
    }

    public async Task<IReadOnlyList<BroadcastSummary>> GetBroadcastsAsync(CancellationToken ct)
    {
        var token = await GetValidAccessTokenAsync(ct);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://www.googleapis.com/youtube/v3/liveBroadcasts?part=snippet%2Cstatus%2CcontentDetails&broadcastStatus=all&maxResults=50");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _httpFactory.CreateClient("YouTube").SendAsync(request, ct);
        await EnsureYouTubeSuccess(response, ct);
        var payload = await response.Content.ReadFromJsonAsync<BroadcastListResponse>(cancellationToken: ct)
            ?? new BroadcastListResponse();
        return payload.Items.Select(x => new BroadcastSummary(x.Id, x.Snippet.Title,
            x.Status.LifeCycleStatus, ParseDate(x.Snippet.ScheduledStartTime))).ToArray();
    }

    public async Task<BroadcastSummary> CreateBroadcastAsync(CreateBroadcastRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 100)
            throw new ArgumentException("Broadcast title must contain 1 to 100 characters.", nameof(request));
        if (request.Description?.Length > 5000)
            throw new ArgumentException("Broadcast description cannot exceed 5000 characters.", nameof(request));
        var token = await GetValidAccessTokenAsync(ct);
        var body = new
        {
            snippet = new
            {
                title = request.Title.Trim(),
                description = request.Description ?? string.Empty,
                scheduledStartTime = (request.ScheduledStartAt ?? DateTimeOffset.UtcNow.AddMinutes(5)).ToUniversalTime().ToString("O")
            },
            status = new { privacyStatus = "private", selfDeclaredMadeForKids = false },
            contentDetails = new { enableAutoStart = false, enableAutoStop = false, latencyPreference = "normal" }
        };
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post,
            "https://www.googleapis.com/youtube/v3/liveBroadcasts?part=snippet%2Cstatus%2CcontentDetails")
        {
            Content = JsonContent.Create(body)
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _httpFactory.CreateClient("YouTube").SendAsync(httpRequest, ct);
        await EnsureYouTubeSuccess(response, ct);
        var item = await response.Content.ReadFromJsonAsync<BroadcastItem>(cancellationToken: ct)
            ?? throw new InvalidOperationException("YouTube returned an empty broadcast response.");
        var channel = await _db.Channels.FirstOrDefaultAsync(x => x.IsActive, ct);
        if (channel is not null)
        {
            _db.Broadcasts.Add(new LiveBroadcast
            {
                ChannelId = channel.Id, YouTubeBroadcastId = item.Id, Title = item.Snippet.Title,
                Description = request.Description, ScheduledStartAt = ParseDate(item.Snippet.ScheduledStartTime),
                Status = BroadcastStatus.Created
            });
            await _db.SaveChangesAsync(ct);
        }
        return new BroadcastSummary(item.Id, item.Snippet.Title, item.Status.LifeCycleStatus,
            ParseDate(item.Snippet.ScheduledStartTime));
    }

    private async Task<string> GetValidAccessTokenAsync(CancellationToken ct)
    {
        EnsureConfigured();
        var tokens = await LoadTokensAsync(ct) ?? throw new InvalidOperationException("YouTube is not connected. Start OAuth at /api/v1/youtube/oauth/start.");
        if (tokens.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2)) return tokens.AccessToken;
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://oauth2.googleapis.com/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _configuration["GoogleOAuth:ClientId"]!,
                ["client_secret"] = _configuration["GoogleOAuth:ClientSecret"]!,
                ["refresh_token"] = tokens.RefreshToken,
                ["grant_type"] = "refresh_token"
            })
        };
        using var response = await _httpFactory.CreateClient("GoogleOAuth").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Google token refresh failed ({(int)response.StatusCode}): {SafeError(error)}");
        }
        var refreshed = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Google returned an invalid token refresh response.");
        tokens = tokens with { AccessToken = refreshed.AccessToken, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(refreshed.ExpiresIn) };
        await SaveTokensAsync(tokens, ct);
        return tokens.AccessToken;
    }

    private async Task<TokenResponse> ExchangeCodeAsync(string code, string verifier, CancellationToken ct)
    {
        using var response = await _httpFactory.CreateClient("GoogleOAuth").PostAsync("https://oauth2.googleapis.com/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = code, ["client_id"] = _configuration["GoogleOAuth:ClientId"]!,
                ["client_secret"] = _configuration["GoogleOAuth:ClientSecret"]!,
                ["redirect_uri"] = _configuration["GoogleOAuth:RedirectUri"]!, ["grant_type"] = "authorization_code",
                ["code_verifier"] = verifier
            }), ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Google authorization exchange failed ({(int)response.StatusCode}): {SafeError(await response.Content.ReadAsStringAsync(ct))}");
        return await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Google returned an invalid token response.");
    }

    private async Task<(string Sub, string Email)> GetUserInfoAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpFactory.CreateClient("GoogleOAuth").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Could not retrieve the authorized Google account profile.");
        var info = await response.Content.ReadFromJsonAsync<UserInfo>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Google returned an invalid user profile.");
        return (info.Sub, info.Email ?? string.Empty);
    }

    private async Task<ChannelItem> GetMyChannelAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://www.googleapis.com/youtube/v3/channels?part=snippet%2Cid&mine=true");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpFactory.CreateClient("YouTube").SendAsync(request, ct);
        await EnsureYouTubeSuccess(response, ct);
        var data = await response.Content.ReadFromJsonAsync<ChannelListResponse>(cancellationToken: ct)
            ?? new ChannelListResponse();
        return data.Items.FirstOrDefault() ?? throw new InvalidOperationException("No YouTube channel was found for this Google account.");
    }

    private async Task<StoredTokens?> LoadTokensAsync(CancellationToken ct)
    {
        var row = await _db.GoogleCredentials.AsNoTracking().FirstOrDefaultAsync(x => x.Key == CredentialKey, ct);
        if (row is null) return null;
        try { return JsonSerializer.Deserialize<StoredTokens>(_protector.Unprotect(row.ProtectedTokenPayload)); }
        catch (CryptographicException) { throw new InvalidOperationException("Stored Google credentials cannot be decrypted. Check that ASP.NET Data Protection keys are persistent."); }
    }

    private async Task SaveTokensAsync(StoredTokens tokens, CancellationToken ct)
    {
        var protectedPayload = _protector.Protect(JsonSerializer.Serialize(tokens));
        var row = await _db.GoogleCredentials.FirstOrDefaultAsync(x => x.Key == CredentialKey, ct);
        if (row is null) _db.GoogleCredentials.Add(new GoogleOAuthCredential { Key = CredentialKey, ProtectedTokenPayload = protectedPayload });
        else { row.ProtectedTokenPayload = protectedPayload; row.UpdatedAt = DateTimeOffset.UtcNow; }
        await _db.SaveChangesAsync(ct);
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured) throw new InvalidOperationException("Configure GoogleOAuth:ClientId, ClientSecret and RedirectUri before connecting YouTube.");
    }

    private static async Task EnsureYouTubeSuccess(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var content = await response.Content.ReadAsStringAsync(ct);
        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "YouTube authorization expired or was revoked. Reconnect the channel.",
            HttpStatusCode.Forbidden => "YouTube denied this operation. Check OAuth scopes, channel permissions and API quota.",
            HttpStatusCode.NotFound => "The requested YouTube resource was not found.",
            HttpStatusCode.TooManyRequests => "YouTube rate limit reached. Retry later.",
            _ => $"YouTube API request failed ({(int)response.StatusCode}): {SafeError(content)}"
        };
        throw new InvalidOperationException(message);
    }

    private static string SafeError(string value) => value.Length > 700 ? value[..700] : value;
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static DateTimeOffset? ParseDate(string? value) => DateTimeOffset.TryParse(value, out var result) ? result : null;
    private static long? ParseCount(string? value) => long.TryParse(value, System.Globalization.NumberStyles.Integer,
        System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : null;

    private sealed record StoredTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt,
        string GoogleSubject, string ChannelId, string ChannelTitle, string? ThumbnailUrl);
    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = string.Empty;
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    }
    private sealed class UserInfo { [JsonPropertyName("sub")] public string Sub { get; set; } = string.Empty; [JsonPropertyName("email")] public string? Email { get; set; } }
    private sealed class ChannelListResponse { [JsonPropertyName("items")] public List<ChannelItem> Items { get; set; } = []; }
    private sealed class ChannelItem
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("snippet")] public ChannelSnippet Snippet { get; set; } = new();
        [JsonPropertyName("statistics")] public ChannelStatistics Statistics { get; set; } = new();
        [JsonIgnore] public string Title => Snippet.Title;
        [JsonIgnore] public string? ThumbnailUrl => Snippet.Thumbnails?.Default?.Url;
    }
    private sealed class ChannelSnippet
    {
        [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("customUrl")] public string? CustomUrl { get; set; }
        [JsonPropertyName("publishedAt")] public string? PublishedAt { get; set; }
        [JsonPropertyName("country")] public string? Country { get; set; }
        [JsonPropertyName("thumbnails")] public ThumbnailSet? Thumbnails { get; set; }
    }
    private sealed class ChannelStatistics
    {
        [JsonPropertyName("subscriberCount")] public string? SubscriberCount { get; set; }
        [JsonPropertyName("hiddenSubscriberCount")] public bool HiddenSubscriberCount { get; set; }
        [JsonPropertyName("viewCount")] public string? ViewCount { get; set; }
        [JsonPropertyName("videoCount")] public string? VideoCount { get; set; }
    }
    private sealed class ThumbnailSet
    {
        [JsonPropertyName("default")] public Thumbnail? Default { get; set; }
        [JsonPropertyName("medium")] public Thumbnail? Medium { get; set; }
        [JsonPropertyName("high")] public Thumbnail? High { get; set; }
    }
    private sealed class Thumbnail { [JsonPropertyName("url")] public string? Url { get; set; } }
    private sealed class BroadcastListResponse { [JsonPropertyName("items")] public List<BroadcastItem> Items { get; set; } = []; }
    private sealed class BroadcastItem
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("snippet")] public BroadcastSnippet Snippet { get; set; } = new();
        [JsonPropertyName("status")] public BroadcastStatusResponse Status { get; set; } = new();
    }
    private sealed class BroadcastSnippet { [JsonPropertyName("title")] public string Title { get; set; } = string.Empty; [JsonPropertyName("scheduledStartTime")] public string? ScheduledStartTime { get; set; } }
    private sealed class BroadcastStatusResponse { [JsonPropertyName("lifeCycleStatus")] public string LifeCycleStatus { get; set; } = "unknown"; }
}
