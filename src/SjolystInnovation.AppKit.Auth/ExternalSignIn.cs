using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
    /// for a refusal, and the endpoint answers with its code and status. The endpoint may still refuse the user, so pass
    /// what must only be stored for a user who gets in, such as the provider's tokens, as the completion of
    /// <see cref="ExternalSignInResult{TUser}.Success"/>.
    /// </summary>
    Task<ExternalSignInResult<TUser>> SignInAsync(ExternalSignInRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Builds the URL that sends a person to an outside provider to sign in. A host that runs the sign-in itself, such as
/// the sign-in page of AppKit.Mcp, uses it to start the flow. The challenge method is always S256.
/// </summary>
public interface IAppKitExternalAuthorizeUrl
{
    /// <summary>The name of the provider. It matches <see cref="IAppKitExternalSignIn{TUser}.Provider"/>, ignoring case.</summary>
    string Provider { get; }

    /// <summary>The name shown to people, such as <c>GitHub</c>.</summary>
    string DisplayName { get; }

    /// <summary>Builds the provider's authorize URL for <paramref name="request"/>.</summary>
    Uri Build(ExternalAuthorizeRequest request);
}

/// <summary>What the provider needs to start a sign-in.</summary>
/// <param name="RedirectUri">Where the provider sends the person back with the code.</param>
/// <param name="State">The CSRF value the provider returns unchanged.</param>
/// <param name="CodeChallenge">The S256 PKCE challenge for the code verifier.</param>
public sealed record ExternalAuthorizeRequest(string RedirectUri, string State, string CodeChallenge);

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

    /// <summary>The completion of a success, or null. See <see cref="Success"/>.</summary>
    public Func<TUser, CancellationToken, Task>? Complete { get; private init; }

    /// <summary>
    /// The person signed in as <paramref name="user"/>. The endpoint runs <paramref name="complete"/> after the user passed
    /// its checks, right before it issues tokens, so store what belongs to the sign-in there. If it throws, the endpoint
    /// answers 400 <c>externalSignInFailed</c> and issues no tokens, unless the request was aborted.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types",
        Justification = "ExternalSignInResult<TUser>.Success reads best at the call site, and the type argument is inferred from the user.")]
    public static ExternalSignInResult<TUser> Success(TUser user, Func<TUser, CancellationToken, Task>? complete = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new() { User = user, Status = StatusCodes.Status200OK, Complete = complete };
    }

    /// <summary>
    /// The sign-in is refused with <paramref name="errorCode"/> and <paramref name="status"/>, which must be from 400 to 599.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types",
        Justification = "A refusal needs the same type as a success, so the factory stays next to Success.")]
    public static ExternalSignInResult<TUser> Failure(string errorCode, int status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ArgumentOutOfRangeException.ThrowIfLessThan(status, StatusCodes.Status400BadRequest);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(status, 599);
        return new() { ErrorCode = errorCode, Status = status };
    }
}

internal sealed record ExternalSignInBody(string? Code, string? CodeVerifier, string? RedirectUri);

/// <summary>Maps the external sign-in endpoint.</summary>
public static partial class ExternalSignInEndpointsExtensions
{
    /// <summary>
    /// Maps <c>POST external/{provider}</c> on the group <see cref="AuthEndpointsExtensions.MapAppKitAuth{TUser, TContext}"/>
    /// returns. The body is <c>code</c>, <c>codeVerifier</c>, and <c>redirectUri</c>. The endpoint finds the registered
    /// <see cref="IAppKitExternalSignIn{TUser}"/> for the provider and answers <c>200 { token, refreshToken }</c> for a user
    /// who may sign in. A provider that is not registered answers 404 <c>unknownProvider</c>, a missing <c>code</c> or
    /// <c>redirectUri</c> answers a validation problem, and a refusal from the provider answers its code and status. A
    /// provider that throws answers 400 <c>externalSignInFailed</c>, unless the request was aborted. A user
    /// that <see cref="AppKitAuthEndpointOptions{TUser}.IsActive"/> refuses answers 403 <c>inactiveAccount</c>. A locked
    /// user answers 401 <c>lockedOut</c>, and a user that <see cref="SignInManager{TUser}.CanSignInAsync"/> refuses, for
    /// example one with an unconfirmed email when the app requires a confirmed one, answers 403 <c>inactiveAccount</c>.
    /// Without <paramref name="configure"/>, the endpoint uses the options given to
    /// <see cref="AuthEndpointsExtensions.MapAppKitAuth{TUser, TContext}"/>.
    /// </summary>
    public static RouteHandlerBuilder MapAppKitExternalSignIn<TUser, TContext>(this RouteGroupBuilder group,
        Action<AppKitAuthEndpointOptions<TUser>>? configure = null)
        where TUser : IdentityUser
        where TContext : DbContext, IAuthDbContext
    {
        ArgumentNullException.ThrowIfNull(group);
        AppKitAuthEndpointOptions<TUser>? options = null;
        if (configure is not null)
        {
            options = new AppKitAuthEndpointOptions<TUser>();
            configure(options);
        }
        var logger = ((IEndpointRouteBuilder)group).ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("SjolystInnovation.AppKit.Auth.Endpoints");
        return group.MapPost("external/{provider}", (string provider, ExternalSignInBody body, HttpContext http) =>
            SignInAsync<TUser, TContext>(provider, body, http,
                options ?? http.GetEndpoint()?.Metadata.GetMetadata<AppKitAuthEndpointOptions<TUser>>() ?? new AppKitAuthEndpointOptions<TUser>(),
                logger));
    }

    private static async Task<IResult> SignInAsync<TUser, TContext>(string provider, ExternalSignInBody body, HttpContext http,
        AppKitAuthEndpointOptions<TUser> options, ILogger logger)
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

        ExternalSignInResult<TUser> result;
        try
        {
            result = await handler.SignInAsync(new ExternalSignInRequest(body.Code!, body.CodeVerifier, body.RedirectUri!), http.RequestAborted);
        }
        catch (Exception e) when (e is not OperationCanceledException || !http.RequestAborted.IsCancellationRequested)
        {
            Log.ProviderThrew(logger, handler.Provider, e.GetType().Name);
            return AuthResults.Error(AuthErrorCodes.ExternalSignInFailed, "Sign-in with the provider failed.", StatusCodes.Status400BadRequest);
        }
        if (result.User is not { } user)
        {
            var code = result.ErrorCode ?? AuthErrorCodes.ExternalSignInFailed;
            Log.ProviderRefused(logger, handler.Provider, code);
            return AuthResults.Error(code, "Sign-in with the provider failed.",
                result.ErrorCode is null ? StatusCodes.Status400BadRequest : result.Status);
        }
        if (options.IsActive is not null && !options.IsActive(user))
        {
            Log.Inactive(logger, user.Id, handler.Provider);
            return AuthResults.Error(AuthErrorCodes.InactiveAccount, "This account is not active.", StatusCodes.Status403Forbidden);
        }

        var users = services.GetRequiredService<UserManager<TUser>>();
        if (await ExternalSignInChecks.CheckUserAsync(users, services.GetRequiredService<SignInManager<TUser>>(), user) is { } refusal)
        {
            if (refusal == ExternalSignInRefusal.LockedOut)
            {
                AuthEndpointsExtensions.Log.LockedOut(logger, user.Id);
                return AuthResults.Error(AuthErrorCodes.LockedOut, AuthResults.LockedOutMessage, StatusCodes.Status401Unauthorized);
            }
            Log.Inactive(logger, user.Id, handler.Provider);
            return AuthResults.Error(AuthErrorCodes.InactiveAccount, "This account cannot sign in.", StatusCodes.Status403Forbidden);
        }

        if (await ExternalSignInChecks.CompleteAsync(result, http.RequestAborted) is { } failure)
        {
            Log.CompleteFailed(logger, failure, user.Id, handler.Provider);
            return AuthResults.Error(AuthErrorCodes.ExternalSignInFailed, "Sign-in with the provider failed.", StatusCodes.Status400BadRequest);
        }

        var token = services.GetRequiredService<IJwtTokenService>().Build(user, await users.GetRolesAsync(user));
        var refreshToken = await services.GetRequiredService<IRefreshTokenService>().IssueAsync(user.Id, http.RequestAborted);
        await services.GetRequiredService<TContext>().SaveChangesAsync(http.RequestAborted);
        Log.SignedIn(logger, user.Id, handler.Provider);
        return await AuthResults.TokensAsync(http, user, token, refreshToken);
    }

    // The messages carry user IDs, provider names, and error codes, never tokens or codes from the request.
    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} signed in with {Provider}.")]
        public static partial void SignedIn(ILogger logger, string userId, string provider);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in with {Provider} refused: {Code}.")]
        public static partial void ProviderRefused(ILogger logger, string provider, string code);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in with {Provider} failed: the provider threw {ExceptionType}.")]
        public static partial void ProviderThrew(ILogger logger, string provider, string exceptionType);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in with {Provider} refused for inactive user {UserId}.")]
        public static partial void Inactive(ILogger logger, string userId, string provider);

        [LoggerMessage(Level = LogLevel.Error, Message = "Sign-in with {Provider} could not be completed for user {UserId}.")]
        public static partial void CompleteFailed(ILogger logger, Exception exception, string userId, string provider);
    }
}
