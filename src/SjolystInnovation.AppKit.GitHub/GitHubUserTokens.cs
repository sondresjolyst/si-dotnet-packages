using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace SjolystInnovation.AppKit.GitHub;

/// <summary>Gives a GitHub access token that is still valid, for code that acts as a signed-in user.</summary>
public interface IGitHubUserTokens
{
    /// <summary>
    /// Returns the GitHub access token of the user, valid for at least five more minutes. An access token that
    /// is close to expiry is refreshed first. Returns null when the user has no token, when the token cannot be
    /// read, or when GitHub refuses the refresh. A failure on the GitHub side never throws. Only a cancelled
    /// <paramref name="cancellationToken"/> does.
    /// </summary>
    /// <param name="userId">The ID of the app's user, not the GitHub user ID.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<string?> GetAccessTokenAsync(string userId, CancellationToken cancellationToken);
}

internal sealed partial class GitHubUserTokens<TUser>(
    GitHubOAuthClient client,
    UserManager<TUser> users,
    IDataProtectionProvider dataProtection,
    TimeProvider time,
    ILogger<GitHubUserTokens<TUser>> logger) : IGitHubUserTokens
    where TUser : IdentityUser
{
    private static readonly TimeSpan MinimumLifetime = TimeSpan.FromMinutes(5);

    // One lock per user, so parallel calls for one user share one refresh. The map holds one small entry per user.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private readonly IDataProtector _protector = dataProtection.CreateProtector(GitHubSignIn.ProtectorPurpose);

    public async Task<string?> GetAccessTokenAsync(string userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        var gate = Locks.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var user = await users.FindByIdAsync(userId);
            if (user is null)
                return null;
            return await GetOrRefreshAsync(user, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string?> GetOrRefreshAsync(TUser user, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var access = await ReadAsync(user, GitHubSignIn.AccessTokenName);
        if (access is null)
            return null;
        var accessExpires = ParseTime(await users.GetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, GitHubSignIn.AccessTokenExpiresAtName));
        // A token without a stored expiry does not expire.
        if (accessExpires is null || accessExpires.Value - now >= MinimumLifetime)
            return access;

        var refresh = await ReadAsync(user, GitHubSignIn.RefreshTokenName);
        if (refresh is null)
            return null;
        var refreshExpires = ParseTime(await users.GetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, GitHubSignIn.RefreshTokenExpiresAtName));
        if (refreshExpires is not null && refreshExpires.Value <= now)
        {
            Log.RefreshTokenExpired(logger);
            return null;
        }

        var tokens = await client.RefreshAsync(refresh, cancellationToken);
        if (tokens is null)
        {
            // The old access token is close to expiry and must not be used again.
            await users.RemoveAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, GitHubSignIn.AccessTokenName);
            await users.RemoveAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, GitHubSignIn.AccessTokenExpiresAtName);
            return null;
        }
        if (!await StoreAsync(user, tokens, time.GetUtcNow()))
            Log.StoreFailed(logger);
        return tokens.AccessToken;
    }

    private async Task<string?> ReadAsync(TUser user, string name)
    {
        var stored = await users.GetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, name);
        if (string.IsNullOrEmpty(stored))
            return null;
        try
        {
            return _protector.Unprotect(stored);
        }
        catch (CryptographicException)
        {
            Log.Unreadable(logger, name);
            return null;
        }
    }

    private async Task<bool> StoreAsync(TUser user, GitHubTokens tokens, DateTimeOffset now)
    {
        var results = new[]
        {
            await SetAsync(user, GitHubSignIn.AccessTokenName, _protector.Protect(tokens.AccessToken)),
            await SetAsync(user, GitHubSignIn.RefreshTokenName, tokens.RefreshToken is null ? null : _protector.Protect(tokens.RefreshToken)),
            await SetAsync(user, GitHubSignIn.AccessTokenExpiresAtName, At(now, tokens.ExpiresIn)),
            await SetAsync(user, GitHubSignIn.RefreshTokenExpiresAtName, At(now, tokens.RefreshTokenExpiresIn)),
        };
        return results.All(r => r.Succeeded);
    }

    private Task<IdentityResult> SetAsync(TUser user, string name, string? value) =>
        value is null
            ? users.RemoveAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, name)
            : users.SetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, name, value);

    private static string? At(DateTimeOffset now, int? seconds) =>
        seconds is { } s ? now.AddSeconds(s).UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : null;

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;

    // The messages never carry a token.
    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "The stored GitHub refresh token has expired. The user must sign in again.")]
        public static partial void RefreshTokenExpired(ILogger logger);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The stored GitHub token {Name} cannot be decrypted. Check that the Data Protection keys are kept.")]
        public static partial void Unreadable(ILogger logger, string name);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The refreshed GitHub tokens could not be stored.")]
        public static partial void StoreFailed(ILogger logger);
    }
}
