using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SjolystInnovation.AppKit.Auth;

namespace SjolystInnovation.AppKit.GitHub;

/// <summary>Gives a GitHub access token that is still valid, for code that acts as a signed-in user.</summary>
public interface IGitHubUserTokens
{
    /// <summary>
    /// Returns the GitHub access token of the user, valid for at least five more minutes. An access token that
    /// is close to expiry is refreshed first. Returns null when the user has no token, when the token cannot be
    /// read, when <see cref="GitHubSignInOptions.TokenMaxAge"/> has passed since the sign-in, when the linked GitHub
    /// user is no longer in <see cref="GitHubSignInOptions.AllowedUserIds"/> (in both cases the tokens are then
    /// removed), or when GitHub refuses the refresh. A failure on the GitHub side never throws. Only a cancelled
    /// <paramref name="cancellationToken"/> does.
    /// </summary>
    /// <param name="userId">The ID of the app's user, not the GitHub user ID.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<string?> GetAccessTokenAsync(string userId, CancellationToken cancellationToken);

    /// <summary>
    /// Removes every stored GitHub token of the user. A user without stored tokens is left as it is. The sign-out endpoint of SjolystInnovation.AppKit.Auth already
    /// calls it, so call it yourself only when your app ends the user's GitHub access another way.
    /// </summary>
    /// <param name="userId">The ID of the app's user, not the GitHub user ID.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task RemoveTokensAsync(string userId, CancellationToken cancellationToken);
}

// Removes the GitHub tokens when the user signs out of the app.
internal sealed class GitHubSignedOutHandler(IGitHubUserTokens tokens) : ISignedOutHandler
{
    public Task OnSignedOutAsync(string userId, CancellationToken cancellationToken) => tokens.RemoveTokensAsync(userId, cancellationToken);
}

// Why the stored tokens were removed, for the log.
internal enum TokenRemovalReason
{
    MaxAge,
    Rejected,
    SignOut,
    NotAllowed,
}

internal sealed partial class GitHubUserTokens<TUser>(
    GitHubOAuthClient client,
    UserManager<TUser> users,
    IDataProtectionProvider dataProtection,
    TimeProvider time,
    IOptions<GitHubSignInOptions> options,
    IServiceScopeFactory scopes,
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
            // A user without stored tokens, such as one who signs in with a password, has nothing to check or remove.
            if (user is null || (await StoredNamesAsync(users, user)).Count == 0)
                return null;
            if (!await IsAllowedAsync(user))
            {
                await RemoveAllAsync(users, user, TokenRemovalReason.NotAllowed);
                return null;
            }
            if (await IsPastMaxAgeAsync(user))
            {
                await RemoveAllAsync(users, user, TokenRemovalReason.MaxAge);
                return null;
            }
            return await GetOrRefreshAsync(user, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RemoveTokensAsync(string userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        var gate = Locks.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (await users.FindByIdAsync(userId) is { } user)
                await RemoveAllAsync(users, user, TokenRemovalReason.SignOut);
        }
        finally
        {
            gate.Release();
        }
    }

    // A GitHub user taken off the allowlist loses the stored access, like at sign-in.
    private async Task<bool> IsAllowedAsync(TUser user)
    {
        var login = (await users.GetLoginsAsync(user)).FirstOrDefault(l => l.LoginProvider == GitHubSignIn.LoginProvider);
        return login is not null
            && long.TryParse(login.ProviderKey, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && options.Value.AllowedUserIds.Contains(id);
    }

    // With a cap, a missing sign-in time counts as passed.
    private async Task<bool> IsPastMaxAgeAsync(TUser user)
    {
        if (options.Value.TokenMaxAge is not { } maxAge)
            return false;
        var signedIn = ParseTime(await users.GetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, GitHubSignIn.SignedInAtName));
        return signedIn is null || signedIn.Value + maxAge <= time.GetUtcNow();
    }

    private async Task<string?> GetOrRefreshAsync(TUser user, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var access = await ReadAsync(users, user, GitHubSignIn.AccessTokenName);
        if (access is not null && await IsFreshAsync(users, user, now))
            return access;

        var refresh = await ReadAsync(users, user, GitHubSignIn.RefreshTokenName);
        if (refresh is null)
            return null;
        var refreshExpires = ParseTime(await users.GetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, GitHubSignIn.RefreshTokenExpiresAtName));
        if (refreshExpires is not null && refreshExpires.Value <= now)
        {
            Log.RefreshTokenExpired(logger);
            return null;
        }

        var result = await client.RefreshAsync(refresh, cancellationToken);
        if (result.Tokens is { } tokens)
        {
            if (!await StoreAsync(user, tokens, time.GetUtcNow()))
                Log.StoreFailed(logger);
            return tokens.AccessToken;
        }
        // A timeout or a 5xx leaves everything as it was, so the next call tries again.
        return result.Rejected ? await HandleRejectionAsync(user.Id, refresh) : null;
    }

    // Another process may have refreshed in the meantime and rotated the refresh token, so the tokens are read
    // again in a new scope, which does not share cached rows with this one.
    private async Task<string?> HandleRejectionAsync(string userId, string usedRefreshToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var fresh = scope.ServiceProvider.GetRequiredService<UserManager<TUser>>();
        var user = await fresh.FindByIdAsync(userId);
        if (user is null)
            return null;
        var stored = await ReadAsync(fresh, user, GitHubSignIn.RefreshTokenName);
        if (stored is not null && stored != usedRefreshToken)
        {
            var access = await ReadAsync(fresh, user, GitHubSignIn.AccessTokenName);
            return access is not null && await IsFreshAsync(fresh, user, time.GetUtcNow()) ? access : null;
        }
        await RemoveAllAsync(fresh, user, TokenRemovalReason.Rejected);
        return null;
    }

    // A token without a stored expiry does not expire. A stored expiry that cannot be read counts as expired.
    private static async Task<bool> IsFreshAsync(UserManager<TUser> manager, TUser user, DateTimeOffset now)
    {
        var stored = await manager.GetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, GitHubSignIn.AccessTokenExpiresAtName);
        if (string.IsNullOrEmpty(stored))
            return true;
        var expires = ParseTime(stored);
        return expires is not null && expires.Value - now >= MinimumLifetime;
    }

    // Each removal saves the user row, so only the tokens that are stored are removed.
    private async Task RemoveAllAsync(UserManager<TUser> manager, TUser user, TokenRemovalReason reason)
    {
        var stored = await StoredNamesAsync(manager, user);
        if (stored.Count == 0)
            return;
        var removed = true;
        foreach (var name in stored)
        {
            var result = await manager.RemoveAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, name);
            if (!result.Succeeded)
            {
                removed = false;
                Log.RemoveFailed(logger, name, user.Id, string.Join(", ", result.Errors.Select(e => e.Code)));
            }
        }
        if (removed)
            Log.Removed(logger, user.Id, reason);
    }

    private static async Task<List<string>> StoredNamesAsync(UserManager<TUser> manager, TUser user)
    {
        var stored = new List<string>();
        foreach (var name in GitHubSignIn.AllTokenNames)
        {
            if (!string.IsNullOrEmpty(await manager.GetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, name)))
                stored.Add(name);
        }
        return stored;
    }

    private async Task<string?> ReadAsync(UserManager<TUser> manager, TUser user, string name)
    {
        var stored = await manager.GetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, name);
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

        [LoggerMessage(Level = LogLevel.Information, Message = "Removed the GitHub tokens of user {UserId}. Reason: {Reason}.")]
        public static partial void Removed(ILogger logger, string userId, TokenRemovalReason reason);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The GitHub token {Name} of user {UserId} could not be removed: {Errors}.")]
        public static partial void RemoveFailed(ILogger logger, string name, string userId, string errors);
    }
}
