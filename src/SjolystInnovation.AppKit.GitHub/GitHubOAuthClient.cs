using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SjolystInnovation.AppKit.GitHub;

/// <summary>The tokens GitHub gave for a code.</summary>
internal sealed record GitHubTokens(string AccessToken, string? RefreshToken, int? ExpiresIn, int? RefreshTokenExpiresIn);

/// <summary>The answer to a refresh. Both fields are empty when the call failed in a way that may pass, such as a timeout or a 5xx.</summary>
/// <param name="Tokens">The new tokens, or null.</param>
/// <param name="Rejected">True when GitHub said that the refresh token is no good, so it can never work again.</param>
internal sealed record GitHubRefreshResult(GitHubTokens? Tokens, bool Rejected);

/// <summary>The profile of the GitHub user.</summary>
internal sealed record GitHubProfile(long Id, string Login, string? Name);

internal sealed partial class GitHubOAuthClient
{
    private readonly HttpClient _http;
    private readonly IOptions<GitHubSignInOptions> _options;
    private readonly ILogger<GitHubOAuthClient> _logger;

    public GitHubOAuthClient(HttpClient http, IOptions<GitHubSignInOptions> options, ILogger<GitHubOAuthClient> logger)
    {
        _http = http;
        _options = options;
        _logger = logger;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SjolystInnovation.AppKit.GitHub");
        _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    /// <summary>Trades the code for tokens. Returns null when GitHub refuses, also when it refuses with status 200.</summary>
    public async Task<GitHubTokens?> ExchangeCodeAsync(string code, string? codeVerifier, string redirectUri, CancellationToken cancellationToken)
    {
        var o = _options.Value;
        var form = new Dictionary<string, string>
        {
            ["client_id"] = o.ClientId,
            ["client_secret"] = o.ClientSecret,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
        };
        if (!string.IsNullOrWhiteSpace(codeVerifier))
            form["code_verifier"] = codeVerifier;
        return (await PostTokenRequestAsync(form, "the code exchange", cancellationToken)).Tokens;
    }

    /// <summary>Trades a refresh token for new tokens. GitHub can refuse with status 200 and an error in the body.</summary>
    public async Task<GitHubRefreshResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var o = _options.Value;
        var form = new Dictionary<string, string>
        {
            ["client_id"] = o.ClientId,
            ["client_secret"] = o.ClientSecret,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        };
        var (tokens, error) = await PostTokenRequestAsync(form, "the token refresh", cancellationToken);
        return new GitHubRefreshResult(tokens, error == "bad_refresh_token");
    }

    private async Task<(GitHubTokens? Tokens, string? Error)> PostTokenRequestAsync(Dictionary<string, string> form, string what, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.Value.WebUrl, "/login/oauth/access_token"))
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var body = await SendAsync(request, what, cancellationToken);
        if (body is not { ValueKind: JsonValueKind.Object } json)
            return (null, null);
        if (json.TryGetProperty("error", out var error))
        {
            var code = error.ValueKind == JsonValueKind.String ? error.GetString() ?? "unknown" : "unknown";
            Log.Refused(_logger, what, code);
            return (null, code);
        }
        var accessToken = Text(json, "access_token");
        if (string.IsNullOrEmpty(accessToken))
        {
            Log.Refused(_logger, what, "no access token");
            return (null, null);
        }
        return (new GitHubTokens(accessToken, Text(json, "refresh_token"), Number(json, "expires_in"), Number(json, "refresh_token_expires_in")), null);
    }

    public async Task<GitHubProfile?> GetProfileAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var request = ApiRequest("user", accessToken);
        var body = await SendAsync(request, "the profile request", cancellationToken);
        if (body is not { ValueKind: JsonValueKind.Object } json
            || !json.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var userId)
            || Text(json, "login") is not { Length: > 0 } login)
            return null;
        return new GitHubProfile(userId, login, Text(json, "name"));
    }

    /// <summary>The primary and verified address, or null when there is none.</summary>
    public async Task<string?> GetPrimaryVerifiedEmailAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var request = ApiRequest("user/emails", accessToken);
        var body = await SendAsync(request, "the email request", cancellationToken);
        if (body is not { ValueKind: JsonValueKind.Array } list)
            return null;
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object
                && Flag(entry, "primary") && Flag(entry, "verified")
                && Text(entry, "email") is { Length: > 0 } email)
                return email;
        }
        return null;
    }

    private HttpRequestMessage ApiRequest(string path, string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_options.Value.ApiUrl, path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private async Task<JsonElement?> SendAsync(HttpRequestMessage request, string what, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                Log.Refused(_logger, what, ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                return null;
            }
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            return document.RootElement.Clone();
        }
        catch (Exception e) when (e is HttpRequestException or JsonException
            || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            Log.Failed(_logger, what, e.GetType().Name);
            return null;
        }
    }

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;

    private static bool Flag(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    // The messages carry a status or an error code and never a token, a code, or an address.
    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "GitHub refused {What}: {Reason}")]
        public static partial void Refused(ILogger logger, string what, string reason);

        [LoggerMessage(Level = LogLevel.Warning, Message = "{What} to GitHub failed with {ExceptionType}.")]
        public static partial void Failed(ILogger logger, string what, string exceptionType);
    }
}
