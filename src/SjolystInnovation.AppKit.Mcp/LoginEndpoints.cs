using System.Collections.Immutable;
using System.Security.Claims;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using SjolystInnovation.AppKit.Auth;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace SjolystInnovation.AppKit.Mcp;

public static partial class AppKitMcpOAuthEndpoints
{
    /// <summary>
    /// The cookie scheme that remembers, for 15 minutes, who signed in on the login page while a client connects.
    /// It holds only the user id and the security stamp, and is sent only to paths under <c>/oauth</c>.
    /// </summary>
    public const string FlowScheme = "AppKitMcp.Flow";

    internal const string FlowCookiePath = "/oauth";

    private const string ReturnUrlField = "ReturnUrl";
    private const string DecisionField = "decision";

    /// <summary>
    /// Whether <paramref name="returnUrl"/> is a local URL of the authorize endpoint with a query, the only place
    /// the login page sends anyone. Anything else, such as an absolute URL, <c>//host</c> or a backslash, is refused.
    /// </summary>
    internal static bool IsAuthorizeReturnUrl(PathString pathBase, string? returnUrl)
    {
        if (string.IsNullOrEmpty(returnUrl))
        {
            return false;
        }

        foreach (var c in returnUrl)
        {
            // Printable ASCII only. A URL this server builds is percent-encoded, so this refuses nothing it made.
            if (c is <= ' ' or >= '\u007f' or '\\')
            {
                return false;
            }
        }

        return returnUrl.StartsWith((pathBase + new PathString(AuthorizePath)).ToUriComponent() + "?", StringComparison.Ordinal);
    }

    private static async Task<IResult> AuthorizeAsync(HttpContext http, IOptions<AppKitMcpOptions> options, IMcpInteraction interaction)
    {
        if (http.GetOpenIddictServerRequest() is null)
        {
            return Results.BadRequest();
        }

        var query = await RequestQueryAsync(http).ConfigureAwait(false);
        if (await interaction.FlowUserAsync(http).ConfigureAwait(false) is null)
        {
            return Results.Redirect(LoginUrl(http, options.Value, query));
        }

        return Results.Redirect(http.Request.PathBase + options.Value.ConsentPath + query);
    }

    private static McpPageResult LoginPage(HttpContext http, IOptions<AppKitMcpOptions> options, IAntiforgery antiforgery)
    {
        var settings = options.Value;
        var texts = Texts(http, settings);
        var returnUrl = Single(http.Request.Query[ReturnUrlField]);
        if (!IsAuthorizeReturnUrl(http.Request.PathBase, returnUrl))
        {
            return McpPages.BadRequest(texts, SiteName(settings));
        }

        return LoginPageWith(http, settings, antiforgery, texts, returnUrl!);
    }

    private static async Task<IResult> LoginAsync(
        HttpContext http, IOptions<AppKitMcpOptions> options, IAntiforgery antiforgery, IMcpInteraction interaction)
    {
        var settings = options.Value;
        var texts = Texts(http, settings);
        var site = SiteName(settings);
        var form = await ReadVerifiedFormAsync(http, antiforgery).ConfigureAwait(false);
        if (form is null)
        {
            return McpPages.BadRequest(texts, site);
        }

        var returnUrl = Single(form[ReturnUrlField]);
        if (!IsAuthorizeReturnUrl(http.Request.PathBase, returnUrl))
        {
            return McpPages.BadRequest(texts, site);
        }

        var email = Single(form["Email"])?.Trim() ?? "";
        var outcome = await interaction.PasswordSignInAsync(http, email, Single(form["Password"]) ?? "").ConfigureAwait(false);
        return outcome switch
        {
            McpLoginOutcome.SignedIn => Results.Redirect(returnUrl!),
            McpLoginOutcome.NotAllowed => McpPages.NotAllowed(texts, site),
            McpLoginOutcome.TwoFactorEnabled => McpPages.TwoFactorNotSupported(texts, site),
            _ => LoginPageWith(http, settings, antiforgery, texts, returnUrl!,
                outcome == McpLoginOutcome.LockedOut ? texts.Locked : texts[McpTexts.LoginError], email),
        };
    }

    private static async Task<IResult> ConsentPageAsync(
        HttpContext http, IOptions<AppKitMcpOptions> options, IAntiforgery antiforgery, IMcpInteraction interaction)
    {
        var settings = options.Value;
        var request = http.GetOpenIddictServerRequest();
        if (request is null)
        {
            return McpPages.BadRequest(Texts(http, settings), SiteName(settings));
        }

        var fields = RequestFields(http.Request.Query);
        if (await interaction.FlowUserAsync(http).ConfigureAwait(false) is null)
        {
            return Results.Redirect(LoginUrl(http, settings, QueryString.Create(fields)));
        }

        // OpenIddict has checked the request, so the redirect URI is one the client registered and the allowlist holds.
        var redirect = new Uri(request.RedirectUri!, UriKind.Absolute);
        var authority = redirect.HostNameType == UriHostNameType.IPv6 ? redirect.Host : redirect.IdnHost;
        var hostAndPort = redirect.IsDefaultPort ? authority : authority + ":" + redirect.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var origin = redirect.Scheme + "://" + hostAndPort;

        // A loopback redirect goes to a random port that tells the user nothing, so the page names the host alone.
        var host = McpRedirectUris.TrySplitLoopback(request.RedirectUri!, out var loopbackHost, out _) ? loopbackHost : hostAndPort;
        return McpPages.Consent(
            Texts(http, settings),
            SiteName(settings),
            http.Request.PathBase + settings.ConsentPath,
            await interaction.ClientNameAsync(request.ClientId!, http.RequestAborted).ConfigureAwait(false),
            host,
            McpInteractionScopes.Granted(request).Contains(AppKitMcpScopes.ContentWrite),
            fields,
            antiforgery.GetAndStoreTokens(http),
            IsCspSource(origin) ? origin : null);
    }

    /// <summary>
    /// Validates the antiforgery token and reads the posted form. Returns null when the token is missing or
    /// wrong, or when the body is not a form, so the caller answers with the bad request page.
    /// </summary>
    private static async Task<IFormCollection?> ReadVerifiedFormAsync(HttpContext http, IAntiforgery antiforgery)
    {
        try
        {
            await antiforgery.ValidateRequestAsync(http).ConfigureAwait(false);
            return await http.Request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AntiforgeryValidationException or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    private static async Task<IResult> ConsentAsync(
        HttpContext http, IOptions<AppKitMcpOptions> options, IAntiforgery antiforgery, IMcpInteraction interaction)
    {
        var settings = options.Value;
        var request = http.GetOpenIddictServerRequest();
        var form = await ReadVerifiedFormAsync(http, antiforgery).ConfigureAwait(false);
        if (form is null || request is null)
        {
            return McpPages.BadRequest(Texts(http, settings), SiteName(settings));
        }

        var decision = Single(form[DecisionField]);
        if (decision is not ("allow" or "deny"))
        {
            return McpPages.BadRequest(Texts(http, settings), SiteName(settings));
        }

        var userId = await interaction.FlowUserAsync(http).ConfigureAwait(false);
        if (userId is null)
        {
            return Results.Redirect(LoginUrl(http, settings, QueryString.Create(RequestFields(form))));
        }

        // The flow ends here either way, so the cookie cannot approve a second request.
        await http.SignOutAsync(FlowScheme).ConfigureAwait(false);
        if (decision == "deny")
        {
            // OpenIddict answers access_denied on the client's redirect URI, with state and iss.
            return Results.Forbid(authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
        }

        var principal = await interaction.GrantAsync(userId, request, http.RequestAborted).ConfigureAwait(false);
        return Results.SignIn(principal, authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>The authorize request as a query: the query of a GET, or the form of a POST.</summary>
    private static async Task<QueryString> RequestQueryAsync(HttpContext http)
    {
        var request = http.Request;
        return HttpMethods.IsPost(request.Method) && request.HasFormContentType
            ? QueryString.Create(RequestFields(await request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false)))
            : QueryString.Create(RequestFields(request.Query));
    }

    /// <summary>The parameters of an authorize request, without the fields the pages add to their forms.</summary>
    private static List<KeyValuePair<string, string?>> RequestFields(IEnumerable<KeyValuePair<string, StringValues>> parameters) =>
    [
        .. parameters
            .Where(p => p.Key is not (ReturnUrlField or DecisionField) && !p.Key.StartsWith("__", StringComparison.Ordinal))
            .SelectMany(p => p.Value.Select(v => new KeyValuePair<string, string?>(p.Key, v))),
    ];

    private static string LoginUrl(HttpContext http, AppKitMcpOptions settings, QueryString query)
    {
        var returnUrl = http.Request.PathBase + new PathString(AuthorizePath) + query;
        return http.Request.PathBase + settings.LoginPath + QueryString.Create(ReturnUrlField, returnUrl);
    }

    private static McpTexts Texts(HttpContext http, AppKitMcpOptions settings) =>
        McpTexts.For(http, settings, SiteName(settings),
            http.RequestServices.GetRequiredService<IOptions<IdentityOptions>>().Value.Lockout.DefaultLockoutTimeSpan);

    private static string? Single(StringValues values) => values.Count == 1 ? values[0] : null;

    internal static string SiteName(AppKitMcpOptions settings) =>
        string.IsNullOrWhiteSpace(settings.SiteName) ? new Uri(settings.Issuer, UriKind.Absolute).IdnHost : settings.SiteName;

    private static bool IsCspSource(string origin) =>
        origin.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '/' or '[' or ']');
}

/// <summary>The result of a password check on the login page.</summary>
internal enum McpLoginOutcome
{
    SignedIn,
    WrongCredentials,
    LockedOut,
    NotAllowed,
    TwoFactorEnabled,
}

/// <summary>The scopes a consent can grant.</summary>
internal static class McpInteractionScopes
{
    private static readonly ImmutableArray<string> s_allowed = [AppKitMcpScopes.ContentRead, AppKitMcpScopes.ContentWrite];

    /// <summary>The requested scopes that the server grants, in a fixed order.</summary>
    public static ImmutableArray<string> Granted(OpenIddictRequest request)
    {
        var requested = request.GetScopes();
        return [.. s_allowed.Where(requested.Contains)];
    }
}

/// <summary>The user-specific steps of the login and consent pages. The endpoints are not generic, so they use this.</summary>
internal interface IMcpInteraction
{
    /// <summary>Checks the password with lockout, and on success signs in to the flow cookie when the user may connect.</summary>
    Task<McpLoginOutcome> PasswordSignInAsync(HttpContext http, string email, string password);

    /// <summary>
    /// Signs in through <paramref name="provider"/>. A user who is locked out, may not sign in or may not connect is
    /// refused before the provider's completion runs. After the completion, signs in to the flow cookie.
    /// </summary>
    Task<McpExternalOutcome> ExternalSignInAsync(HttpContext http, string provider, ExternalSignInRequest request);

    /// <summary>
    /// The id of the user in the flow cookie, after the same checks as the token endpoint, or null. A cookie
    /// that fails them is removed.
    /// </summary>
    Task<string?> FlowUserAsync(HttpContext http);

    Task<string> ClientNameAsync(string clientId, CancellationToken ct);

    /// <summary>The principal to sign in to OpenIddict, with a permanent authorization for the granted scopes.</summary>
    Task<ClaimsPrincipal> GrantAsync(string userId, OpenIddictRequest request, CancellationToken ct);
}

internal sealed partial class McpInteraction<TUser>(
    UserManager<TUser> users,
    SignInManager<TUser> signIn,
    McpUserVerifier<TUser> verifier,
    McpDummyPassword<TUser> dummy,
    IOpenIddictApplicationManager applications,
    IOpenIddictAuthorizationManager authorizations,
    ILogger<McpInteraction<TUser>> logger) : IMcpInteraction
    where TUser : IdentityUser
{
    public async Task<McpLoginOutcome> PasswordSignInAsync(HttpContext http, string email, string password)
    {
        var user = email.Length == 0 ? null : await users.FindByEmailAsync(email).ConfigureAwait(false);
        if (user is null)
        {
            dummy.Verify(users.PasswordHasher, password);
            LogLogin(logger, "unknown email");
            return McpLoginOutcome.WrongCredentials;
        }

        var result = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true).ConfigureAwait(false);
        if (result.IsLockedOut)
        {
            LogLogin(logger, "locked out");
            return McpLoginOutcome.LockedOut;
        }

        if (!result.Succeeded)
        {
            // IsNotAllowed (such as an unconfirmed email) is decided before the password is checked, so it gets the
            // same answer as a wrong password and tells nothing about the account.
            LogLogin(logger, result.IsNotAllowed ? "sign-in not allowed" : "wrong password");
            return McpLoginOutcome.WrongCredentials;
        }

        // The pages have no second step, so an account that uses two-step sign-in may not connect a client with its
        // password alone.
        if (users.SupportsUserTwoFactor && await users.GetTwoFactorEnabledAsync(user).ConfigureAwait(false))
        {
            LogLogin(logger, "two-step sign-in enabled");
            return McpLoginOutcome.TwoFactorEnabled;
        }

        if (await verifier.CheckAllowedAsync(user).ConfigureAwait(false) is { } reason)
        {
            LogLogin(logger, reason);
            return McpLoginOutcome.NotAllowed;
        }

        await SignInFlowAsync(http, user).ConfigureAwait(false);
        LogLogin(logger, "signed in");
        return McpLoginOutcome.SignedIn;
    }

    public async Task<McpExternalOutcome> ExternalSignInAsync(HttpContext http, string provider, ExternalSignInRequest request)
    {
        var handler = http.RequestServices.GetServices<IAppKitExternalSignIn<TUser>>()
            .First(p => string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase));
        ExternalSignInResult<TUser> result;
        try
        {
            result = await handler.SignInAsync(request, http.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !http.RequestAborted.IsCancellationRequested)
        {
            // The callback answers with the login page, so the state cookie it removes stays removed.
            if (logger.IsEnabled(LogLevel.Warning))
            {
                LogProviderThrew(logger, provider, ex.GetType().Name);
            }
            return McpExternalOutcome.Failed;
        }

        if (result.User is not { } user)
        {
            LogExternal(logger, provider, "refused by the provider with " + result.ErrorCode);
            return result.ErrorCode == AuthErrorCodes.NotAllowed ? McpExternalOutcome.NotAllowed : McpExternalOutcome.Failed;
        }

        // Any lockout counts here, as on Auth's own external sign-in, so the provider is no way around one.
        var reason = await ExternalSignInChecks.CheckUserAsync(users, signIn, user).ConfigureAwait(false) switch
        {
            null => await verifier.CheckAllowedAsync(user).ConfigureAwait(false),
            ExternalSignInRefusal.LockedOut => "locked out",
            _ => "sign-in not allowed",
        };
        if (reason is not null)
        {
            LogExternal(logger, provider, reason);
            return McpExternalOutcome.NotAllowed;
        }

        if (await ExternalSignInChecks.CompleteAsync(result, http.RequestAborted).ConfigureAwait(false) is { } failure)
        {
            LogCompleteFailed(logger, failure, provider);
            return McpExternalOutcome.Failed;
        }

        await SignInFlowAsync(http, user).ConfigureAwait(false);
        LogExternal(logger, provider, "signed in");
        return McpExternalOutcome.SignedIn;
    }

    /// <summary>Signs <paramref name="user"/> in to the flow cookie with the user id and, when the store keeps it, the security stamp.</summary>
    private async Task SignInFlowAsync(HttpContext http, TUser user)
    {
        var identity = new ClaimsIdentity(AppKitMcpOAuthEndpoints.FlowScheme);
        identity.AddClaim(new Claim(Claims.Subject, await users.GetUserIdAsync(user).ConfigureAwait(false)));
        if (users.SupportsUserSecurityStamp)
        {
            identity.AddClaim(new Claim(users.Options.ClaimsIdentity.SecurityStampClaimType,
                await users.GetSecurityStampAsync(user).ConfigureAwait(false)));
        }

        await http.SignInAsync(AppKitMcpOAuthEndpoints.FlowScheme, new ClaimsPrincipal(identity)).ConfigureAwait(false);
    }

    public async Task<string?> FlowUserAsync(HttpContext http)
    {
        var result = await http.AuthenticateAsync(AppKitMcpOAuthEndpoints.FlowScheme).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return null;
        }

        var (user, reason) = await verifier.CheckAsync(result.Principal).ConfigureAwait(false);
        if (user is null)
        {
            LogFlowEnded(logger, reason!);
            await http.SignOutAsync(AppKitMcpOAuthEndpoints.FlowScheme).ConfigureAwait(false);
            return null;
        }

        return await users.GetUserIdAsync(user).ConfigureAwait(false);
    }

    public async Task<string> ClientNameAsync(string clientId, CancellationToken ct)
    {
        var application = await applications.FindByClientIdAsync(clientId, ct).ConfigureAwait(false);
        var name = application is null ? null : await applications.GetLocalizedDisplayNameAsync(application, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(name) ? new Uri(clientId, UriKind.Absolute).IdnHost : name;
    }

    public async Task<ClaimsPrincipal> GrantAsync(string userId, OpenIddictRequest request, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(userId).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The user was checked a moment ago and is gone.");
        var application = await applications.FindByClientIdAsync(request.ClientId!, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("OpenIddict validated the client, so it is stored.");
        var applicationId = await applications.GetIdAsync(application, ct).ConfigureAwait(false);
        var scopes = McpInteractionScopes.Granted(request);

        // Only sub, name and roles. The server adds the resource, offline_access and the security stamp itself.
        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, userId)
            .SetClaim(Claims.Name, await users.GetUserNameAsync(user).ConfigureAwait(false))
            .SetClaims(Claims.Role, [.. await users.GetRolesAsync(user).ConfigureAwait(false)]);
        identity.SetScopes(scopes);

        // Each consented scope set is its own connection. A valid permanent authorization is reused only when its
        // scopes are exactly these, otherwise a new one is created. Tokens are tied to it, so revoking it ends only
        // that connection. An authorization without stored scopes reads as an empty set and is never reused, because a
        // consent always includes content:read. When several match, the oldest is reused, with the id breaking a tie,
        // and one without a creation date counts as newest.
        // The list is read in full first, because the stores share one DbContext, which runs one query at a time.
        var candidates = new List<object>();
        await foreach (var existing in authorizations.FindAsync(userId, applicationId, Statuses.Valid, AuthorizationTypes.Permanent, scopes: null, ct)
            .ConfigureAwait(false))
        {
            candidates.Add(existing);
        }

        var matches = new List<(object Authorization, DateTimeOffset Created, string Id)>();
        foreach (var candidate in candidates)
        {
            var granted = await authorizations.GetScopesAsync(candidate, ct).ConfigureAwait(false);
            if (new HashSet<string>(granted, StringComparer.Ordinal).SetEquals(scopes))
            {
                matches.Add((
                    candidate,
                    await authorizations.GetCreationDateAsync(candidate, ct).ConfigureAwait(false) ?? DateTimeOffset.MaxValue,
                    (await authorizations.GetIdAsync(candidate, ct).ConfigureAwait(false))!));
            }
        }

        var authorization = matches
            .OrderBy(m => m.Created)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .Select(m => m.Authorization)
            .FirstOrDefault();

        authorization ??= await authorizations.CreateAsync(identity, userId, applicationId!, AuthorizationTypes.Permanent, scopes, ct)
            .ConfigureAwait(false);
        identity.SetAuthorizationId(await authorizations.GetIdAsync(authorization, ct).ConfigureAwait(false));
        identity.SetDestinations(claim => claim.Type is Claims.Subject or Claims.Name or Claims.Role
            ? [Destinations.AccessToken]
            : []);
        return new ClaimsPrincipal(identity);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP login: {Outcome}")]
    private static partial void LogLogin(ILogger logger, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP login with {Provider}: {Outcome}")]
    private static partial void LogExternal(ILogger logger, string provider, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP login with {Provider} failed: the provider threw {ExceptionType}")]
    private static partial void LogProviderThrew(ILogger logger, string provider, string exceptionType);

    [LoggerMessage(Level = LogLevel.Error, Message = "MCP login with {Provider} could not be completed")]
    private static partial void LogCompleteFailed(ILogger logger, Exception exception, string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP connect flow ended: {Reason}")]
    private static partial void LogFlowEnded(ILogger logger, string reason);
}

/// <summary>Forces a singleton to be built when the endpoints are mapped.</summary>
internal interface IMcpStartupWork;

/// <summary>
/// A password hash to check a password against when the email is unknown, so such an attempt takes about as long as
/// one for a real account. It is made with the app's own password hasher when the endpoints are mapped, so the first
/// unknown email takes as long as later ones. Without a parameterless <typeparamref name="TUser"/> constructor there
/// is no dummy user, and the check is skipped.
/// </summary>
internal sealed class McpDummyPassword<TUser> : IMcpStartupWork
    where TUser : IdentityUser
{
    private readonly TUser? _user;
    private readonly string? _hash;

    public McpDummyPassword(IServiceScopeFactory scopes)
    {
        _user = NewUser();
        if (_user is null)
        {
            return;
        }

        using var scope = scopes.CreateScope();
        _hash = scope.ServiceProvider.GetRequiredService<IPasswordHasher<TUser>>()
            .HashPassword(_user, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)));
    }

    public void Verify(IPasswordHasher<TUser> hasher, string password)
    {
        if (_user is not null && _hash is not null)
        {
            hasher.VerifyHashedPassword(_user, _hash, password);
        }
    }

    private static TUser? NewUser()
    {
        try
        {
            return Activator.CreateInstance<TUser>();
        }
        catch (MissingMethodException)
        {
            return null;
        }
    }
}

/// <summary>
/// The user checks shared by the token endpoint, the MCP endpoint and the login and consent pages: the user must
/// exist, not be locked out for good, be active, have <see cref="AppKitMcpOptions.RequiredRole"/> unless
/// <see cref="AppKitMcpOptions.AllowAnyActiveUser"/> is set and, when the store keeps security stamps, still have the stamp
/// the principal carries.
/// </summary>
internal sealed class McpUserVerifier<TUser>(
    UserManager<TUser> users,
    McpUserCheckOptions<TUser> check,
    IOptions<AppKitMcpOptions> options)
    where TUser : IdentityUser
{
    /// <summary>The user named by the principal's <c>sub</c>, or null and the reason it was refused.</summary>
    public async Task<(TUser? User, string? Reason)> CheckAsync(ClaimsPrincipal? principal)
    {
        var subject = principal?.GetClaim(Claims.Subject);
        if (string.IsNullOrEmpty(subject))
        {
            return (null, "no subject");
        }

        var user = await users.FindByIdAsync(subject).ConfigureAwait(false);
        if (user is null)
        {
            return (null, "user not found");
        }

        if (await CheckAllowedAsync(user).ConfigureAwait(false) is { } reason)
        {
            return (null, reason);
        }

        if (users.SupportsUserSecurityStamp)
        {
            var stamp = principal!.GetClaim(users.Options.ClaimsIdentity.SecurityStampClaimType);
            if (stamp is null)
            {
                return (null, "no security stamp in the grant");
            }

            if (!string.Equals(stamp, await users.GetSecurityStampAsync(user).ConfigureAwait(false), StringComparison.Ordinal))
            {
                return (null, "security stamp changed");
            }
        }

        return (user, null);
    }

    /// <summary>
    /// Null when the user is not locked out for good, is active and has the required role, or else the reason. With
    /// <see cref="AppKitMcpOptions.AllowAnyActiveUser"/> the role is not checked.
    /// Only a lockout that ends at <see cref="DateTimeOffset.MaxValue"/> counts. AppKit's account deletion sets it, and
    /// an app that deactivates users with a lockout uses it too. A lockout after wrong passwords blocks only sign-in on
    /// the login page, so locking the account from outside cannot end the user's connections.
    /// </summary>
    public async Task<string?> CheckAllowedAsync(TUser user)
    {
        if (users.SupportsUserLockout
            && await users.GetLockoutEndDateAsync(user).ConfigureAwait(false) == DateTimeOffset.MaxValue)
        {
            return "user locked out for good";
        }

        if (check.IsActive is { } isActive && !isActive(user))
        {
            return "user not active";
        }

        if (!options.Value.AllowAnyActiveUser
            && !await users.IsInRoleAsync(user, options.Value.RequiredRole).ConfigureAwait(false))
        {
            return "user not in the required role";
        }

        return null;
    }
}

/// <summary>Settings for the flow cookie that depend on the environment and the request's path base.</summary>
internal sealed class McpFlowCookieSetup(IHostEnvironment environment) : IConfigureNamedOptions<CookieAuthenticationOptions>
{
    public void Configure(string? name, CookieAuthenticationOptions options)
    {
        if (name == AppKitMcpOAuthEndpoints.FlowScheme)
        {
            Configure(options);
        }
    }

    public void Configure(CookieAuthenticationOptions options)
    {
        options.Cookie.Name = ".AppKitMcp.Flow";
        options.Cookie.Path = AppKitMcpOAuthEndpoints.FlowCookiePath;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        options.Cookie.IsEssential = true;
        options.ExpireTimeSpan = TimeSpan.FromMinutes(15);
        options.SlidingExpiration = false;
        options.Events.OnSigningIn = context =>
        {
            context.CookieOptions.Path = context.Request.PathBase + AppKitMcpOAuthEndpoints.FlowCookiePath;
            return Task.CompletedTask;
        };
        options.Events.OnSigningOut = context =>
        {
            context.CookieOptions.Path = context.Request.PathBase + AppKitMcpOAuthEndpoints.FlowCookiePath;
            return Task.CompletedTask;
        };

        // Nothing challenges this scheme. If something did, it gets a status code, never a redirect.
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    }
}

internal static class McpInteractionServices
{
    public static void AddMcpInteraction<TUser>(this IServiceCollection services)
        where TUser : IdentityUser
    {
        services.AddAntiforgery();
        services.AddScoped<McpUserVerifier<TUser>>();
        services.AddSingleton<McpDummyPassword<TUser>>();
        services.AddSingleton<IMcpStartupWork>(sp => sp.GetRequiredService<McpDummyPassword<TUser>>());
        services.AddScoped<IMcpInteraction, McpInteraction<TUser>>();
        services.AddSingleton<IConfigureOptions<CookieAuthenticationOptions>, McpFlowCookieSetup>();

        // Adding a scheme leaves the default schemes as they are.
        services.AddAuthentication().AddCookie(AppKitMcpOAuthEndpoints.FlowScheme);
    }
}
