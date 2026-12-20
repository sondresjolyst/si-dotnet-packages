using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace SjolystInnovation.AppKit.Auth;

/// <summary>
/// Signs a person in with an outside provider such as GitHub. Register one for each provider.
/// <see cref="ExternalSignInEndpointsExtensions.MapAppKitExternalSignIn{TUser, TContext}"/> picks the one whose
/// <see cref="Provider"/> matches the route.
/// </summary>
public interface IAppKitExternalSignIn<TUser> where TUser : IdentityUser
{
    /// <summary>The name in the route, such as <c>github</c>. The match ignores case.</summary>
    string Provider { get; }

    /// <summary>
    /// Trades the code for the person and finds or creates their account. Return <see cref="ExternalSignInResult{TUser}.Failure"/>
    /// for a refusal, and the endpoint answers with its code and status.
    /// </summary>
    Task<ExternalSignInResult<TUser>> SignInAsync(ExternalSignInRequest request, CancellationToken cancellationToken);
}

/// <summary>What the client sent to sign in with a provider.</summary>
/// <param name="Code">The code the provider gave the client.</param>
/// <param name="CodeVerifier">The PKCE verifier for the code, if the client used PKCE.</param>
/// <param name="RedirectUri">The redirect URI the client gave the provider.</param>
public sealed record ExternalSignInRequest(string Code, string? CodeVerifier, string RedirectUri);

/// <summary>The answer of an <see cref="IAppKitExternalSignIn{TUser}"/>, either the user or a refusal.</summary>
/// <typeparam name="TUser">The user type.</typeparam>
public sealed record ExternalSignInResult<TUser> where TUser : IdentityUser
{
    private ExternalSignInResult()
    {
    }

    /// <summary>The user who signed in, or null for a refusal.</summary>
    public TUser? User { get; private init; }

    /// <summary>The <see cref="AuthErrorCodes"/> code of a refusal, or null when the user signed in.</summary>
    public string? ErrorCode { get; private init; }

    /// <summary>The HTTP status of a refusal.</summary>
    public int Status { get; private init; }

    /// <summary>The person signed in as <paramref name="user"/>.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types",
        Justification = "ExternalSignInResult<TUser>.Success reads best at the call site, and the type argument is inferred from the user.")]
    public static ExternalSignInResult<TUser> Success(TUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new() { User = user, Status = StatusCodes.Status200OK };
    }

    /// <summary>The sign-in is refused with <paramref name="errorCode"/> and <paramref name="status"/>.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types",
        Justification = "A refusal needs the same type as a success, so the factory stays next to Success.")]
    public static ExternalSignInResult<TUser> Failure(string errorCode, int status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        return new() { ErrorCode = errorCode, Status = status };
    }
}

internal sealed record ExternalSignInBody(string? Code, string? CodeVerifier, string? RedirectUri);

/// <summary>Maps the external sign-in endpoint.</summary>
public static class ExternalSignInEndpointsExtensions
{
    /// <summary>
    /// Maps <c>POST external/{provider}</c> on the group <see cref="AuthEndpointsExtensions.MapAppKitAuth{TUser, TContext}"/>
    /// returns. The body is <c>code</c>, <c>codeVerifier</c>, and <c>redirectUri</c>. The endpoint finds the registered
    /// <see cref="IAppKitExternalSignIn{TUser}"/> for the provider and answers <c>200 { token, refreshToken }</c> for a user
    /// who may sign in. A provider that is not registered answers 404 <c>unknownProvider</c>, a missing <c>code</c> or
    /// <c>redirectUri</c> answers a validation problem, and a refusal from the provider answers its code and status. A user
    /// that <see cref="AppKitAuthEndpointOptions{TUser}.IsActive"/> refuses answers 403 <c>inactiveAccount</c>.
    /// </summary>
    public static RouteHandlerBuilder MapAppKitExternalSignIn<TUser, TContext>(this RouteGroupBuilder group,
        Action<AppKitAuthEndpointOptions<TUser>>? configure = null)
        where TUser : IdentityUser
        where TContext : DbContext, IAuthDbContext
    {
        ArgumentNullException.ThrowIfNull(group);
        var options = new AppKitAuthEndpointOptions<TUser>();
        configure?.Invoke(options);
        return group.MapPost("external/{provider}", (string provider, ExternalSignInBody body, HttpContext http) =>
            SignInAsync<TUser, TContext>(provider, body, http, options));
    }

    private static async Task<IResult> SignInAsync<TUser, TContext>(string provider, ExternalSignInBody body, HttpContext http,
        AppKitAuthEndpointOptions<TUser> options)
        where TUser : IdentityUser
        where TContext : DbContext, IAuthDbContext
    {
        var services = http.RequestServices;
        var handler = services.GetServices<IAppKitExternalSignIn<TUser>>()
            .FirstOrDefault(p => string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase));
        if (handler is null)
            return AuthResults.Error(AuthErrorCodes.UnknownProvider, "Unknown sign-in provider.", StatusCodes.Status404NotFound);

        var errors = new AuthFieldErrors();
        if (string.IsNullOrWhiteSpace(body.Code))
            errors.Required("Code");
        if (string.IsNullOrWhiteSpace(body.RedirectUri))
            errors.Required("RedirectUri");
        if (errors.Any)
            return errors.ToResult();

        var result = await handler.SignInAsync(new ExternalSignInRequest(body.Code!, body.CodeVerifier, body.RedirectUri!), http.RequestAborted);
        if (result.User is not { } user)
            return AuthResults.Error(result.ErrorCode ?? AuthErrorCodes.ExternalSignInFailed, "Sign-in with the provider failed.",
                result.ErrorCode is null ? StatusCodes.Status400BadRequest : result.Status);
        if (options.IsActive is not null && !options.IsActive(user))
            return AuthResults.Error(AuthErrorCodes.InactiveAccount, "This account is not active.", StatusCodes.Status403Forbidden);

        var users = services.GetRequiredService<UserManager<TUser>>();
        if (await users.IsLockedOutAsync(user))
            return AuthResults.Error(AuthErrorCodes.LockedOut, "Too many failed attempts. This login is temporarily locked, try again later.", StatusCodes.Status401Unauthorized);
        if (!await services.GetRequiredService<SignInManager<TUser>>().CanSignInAsync(user))
            return AuthResults.Error(AuthErrorCodes.InactiveAccount, "This account cannot sign in.", StatusCodes.Status403Forbidden);
        var token = services.GetRequiredService<IJwtTokenService>().Build(user, await users.GetRolesAsync(user));
        var refreshToken = await services.GetRequiredService<IRefreshTokenService>().IssueAsync(user.Id, http.RequestAborted);
        await services.GetRequiredService<TContext>().SaveChangesAsync(http.RequestAborted);
        return TypedResults.Ok(new TokenResponse(token, refreshToken));
    }
}
