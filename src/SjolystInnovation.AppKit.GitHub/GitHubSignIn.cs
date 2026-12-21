using System.Globalization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using SjolystInnovation.AppKit.Auth;

namespace SjolystInnovation.AppKit.GitHub;

/// <summary>The names the GitHub sign-in stores under in the user's login and token tables.</summary>
public static class GitHubSignIn
{
    /// <summary>The login provider of the linked GitHub account. Its key is the GitHub user ID.</summary>
    public const string LoginProvider = "GitHub";

    /// <summary>The route name, so the endpoint is <c>POST /api/auth/external/github</c>.</summary>
    public const string ProviderName = "github";

    /// <summary>The token name of the encrypted access token.</summary>
    public const string AccessTokenName = "access_token";

    /// <summary>The token name of the encrypted refresh token.</summary>
    public const string RefreshTokenName = "refresh_token";

    /// <summary>The token name of the access token expiry, an ISO 8601 UTC time.</summary>
    public const string AccessTokenExpiresAtName = "access_token_expires_at";

    /// <summary>The token name of the refresh token expiry, an ISO 8601 UTC time.</summary>
    public const string RefreshTokenExpiresAtName = "refresh_token_expires_at";

    /// <summary>The token name of the sign-in time, an ISO 8601 UTC time. It is not encrypted.</summary>
    public const string SignedInAtName = "signed_in_at";

    /// <summary>Every token name the package stores.</summary>
    internal static readonly string[] AllTokenNames =
    [
        AccessTokenName, RefreshTokenName, AccessTokenExpiresAtName, RefreshTokenExpiresAtName, SignedInAtName,
    ];

    /// <summary>The Data Protection purpose of the stored tokens.</summary>
    public const string ProtectorPurpose = "SjolystInnovation.AppKit.GitHub.Tokens";
}

/// <summary>The GitHub user who signed in, as <c>newUser</c> and <c>updateUser</c> get it.</summary>
/// <param name="Id">The GitHub user ID.</param>
/// <param name="Login">The GitHub user name.</param>
/// <param name="Name">The display name, or null when the profile has none.</param>
/// <param name="Email">The primary verified email address when the account is created. On later sign-ins it is the email of the account.</param>
public sealed record GitHubUser(long Id, string Login, string? Name, string Email);

internal sealed class GitHubSignInProvider<TUser>(
    GitHubOAuthClient client,
    UserManager<TUser> users,
    IDataProtectionProvider dataProtection,
    IOptions<GitHubSignInOptions> options,
    Func<GitHubUser, TUser> newUser,
    Action<TUser, GitHubUser>? updateUser,
    TimeProvider time) : IAppKitExternalSignIn<TUser>
    where TUser : IdentityUser
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector(GitHubSignIn.ProtectorPurpose);

    public string Provider => GitHubSignIn.ProviderName;

    public async Task<ExternalSignInResult<TUser>> SignInAsync(ExternalSignInRequest request, CancellationToken cancellationToken)
    {
        var tokens = await client.ExchangeCodeAsync(request.Code, request.CodeVerifier, request.RedirectUri, cancellationToken);
        if (tokens is null)
            return Fail(AuthErrorCodes.ExternalSignInFailed, StatusCodes.Status400BadRequest);
        var profile = await client.GetProfileAsync(tokens.AccessToken, cancellationToken);
        if (profile is null)
            return Fail(AuthErrorCodes.ExternalSignInFailed, StatusCodes.Status400BadRequest);
        if (!options.Value.AllowedUserIds.Contains(profile.Id))
            return Fail(AuthErrorCodes.NotAllowed, StatusCodes.Status403Forbidden);

        var key = profile.Id.ToString(CultureInfo.InvariantCulture);
        var user = await users.FindByLoginAsync(GitHubSignIn.LoginProvider, key);
        GitHubUser gitHubUser;
        if (user is null)
        {
            // The public profile email is not used. Only the primary verified address sets a confirmed email.
            var email = await client.GetPrimaryVerifiedEmailAsync(tokens.AccessToken, cancellationToken);
            if (string.IsNullOrWhiteSpace(email))
                return Fail(AuthErrorCodes.EmailUnavailable, StatusCodes.Status400BadRequest);
            if (await users.FindByEmailAsync(email) is not null)
                return Fail(AuthErrorCodes.EmailTaken, StatusCodes.Status409Conflict);

            gitHubUser = new GitHubUser(profile.Id, profile.Login, profile.Name, email);
            user = newUser(gitHubUser);
            user.UserName = email;
            user.Email = email;
            user.EmailConfirmed = true;
            var created = await users.CreateAsync(user);
            if (!created.Succeeded)
            {
                var taken = created.Errors.Any(e => e.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName));
                return taken
                    ? Fail(AuthErrorCodes.EmailTaken, StatusCodes.Status409Conflict)
                    : Fail(AuthErrorCodes.ExternalSignInFailed, StatusCodes.Status400BadRequest);
            }
            var linked = await users.AddLoginAsync(user, new UserLoginInfo(GitHubSignIn.LoginProvider, key, "GitHub"));
            if (!linked.Succeeded)
            {
                await users.DeleteAsync(user);
                return Fail(AuthErrorCodes.ExternalSignInFailed, StatusCodes.Status400BadRequest);
            }
        }
        else
        {
            // A returning user keeps the email of the account. GitHub is not asked for it again.
            gitHubUser = new GitHubUser(profile.Id, profile.Login, profile.Name, user.Email ?? string.Empty);
        }

        // The profile and the tokens are stored only once the endpoint has checked the user.
        return ExternalSignInResult<TUser>.Success(user, async (signedIn, _) =>
        {
            if (updateUser is not null)
            {
                updateUser(signedIn, gitHubUser);
                if (!(await users.UpdateAsync(signedIn)).Succeeded)
                    throw new InvalidOperationException("The user could not be updated from the GitHub profile.");
            }
            if (!await StoreTokensAsync(signedIn, tokens))
                throw new InvalidOperationException("The GitHub tokens could not be stored.");
        });
    }

    private async Task<bool> StoreTokensAsync(TUser user, GitHubTokens tokens)
    {
        var now = time.GetUtcNow();
        var results = new[]
        {
            await SetAsync(user, GitHubSignIn.AccessTokenName, _protector.Protect(tokens.AccessToken)),
            await SetAsync(user, GitHubSignIn.RefreshTokenName, tokens.RefreshToken is null ? null : _protector.Protect(tokens.RefreshToken)),
            await SetAsync(user, GitHubSignIn.AccessTokenExpiresAtName, At(now, tokens.ExpiresIn)),
            await SetAsync(user, GitHubSignIn.RefreshTokenExpiresAtName, At(now, tokens.RefreshTokenExpiresIn)),
            await SetAsync(user, GitHubSignIn.SignedInAtName, At(now, 0)),
        };
        return results.All(r => r.Succeeded);
    }

    private static string? At(DateTimeOffset now, int? seconds) =>
        seconds is { } s ? now.AddSeconds(s).UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : null;

    private Task<IdentityResult> SetAsync(TUser user, string name, string? value) =>
        value is null
            ? users.RemoveAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, name)
            : users.SetAuthenticationTokenAsync(user, GitHubSignIn.LoginProvider, name, value);

    private static ExternalSignInResult<TUser> Fail(string code, int status) => ExternalSignInResult<TUser>.Failure(code, status);
}
