using System.Security.Cryptography;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Core;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>The scopes an MCP client can ask for.</summary>
public static class AppKitMcpScopes
{
    /// <summary>Read the app's content.</summary>
    public const string ContentRead = "content:read";

    /// <summary>Create and change drafts.</summary>
    public const string ContentWrite = "content:write";
}

/// <summary>Maps the endpoints of the MCP authorization server.</summary>
public static partial class AppKitMcpOAuthEndpoints
{
    /// <summary>The authorize endpoint. OpenIddict validates the request before the mapped endpoint runs.</summary>
    public const string AuthorizePath = "/oauth/authorize";

    /// <summary>The token endpoint. OpenIddict handles it in full.</summary>
    public const string TokenPath = "/oauth/token";

    /// <summary>
    /// The base of the external sign-in routes. <c>GET {ExternalPath}/{provider}</c> sends the user to the provider, and
    /// <c>GET {ExternalPath}/{provider}/callback</c> is the redirect URI to register with it. Both are mapped when
    /// <see cref="AppKitMcpOptions.ExternalProviders"/> names a provider. The login and consent pages may not be at
    /// this path or under it.
    /// </summary>
    public const string ExternalPath = "/oauth/external";

    /// <summary>
    /// Maps the authorize endpoint and the login and consent pages at <see cref="AppKitMcpOptions.LoginPath"/> and
    /// <see cref="AppKitMcpOptions.ConsentPath"/>. OpenIddict has already refused an invalid request, so the
    /// authorize endpoint only sees requests from an allowed client with S256 PKCE, an allowed redirect URI, known
    /// scopes and the MCP resource. Without a valid flow cookie it sends the user to the login page with the whole
    /// request in <c>ReturnUrl</c>, and with one to the consent page. The consent path is an authorization endpoint
    /// too, so OpenIddict checks the request again there before the user decides. With external providers it also
    /// maps the start and callback routes under <see cref="ExternalPath"/>, and it fails when a named provider has
    /// no registered sign-in or authorize URL. The endpoints allow anonymous users. Returns their group, so the host
    /// can add conventions such as <c>RequireRateLimiting</c>.
    /// </summary>
    public static RouteGroupBuilder MapAppKitMcpOAuth(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = endpoints.ServiceProvider.GetRequiredService<IOptions<AppKitMcpOptions>>().Value;
        _ = endpoints.ServiceProvider.GetServices<IMcpStartupWork>().ToList();

        // Every page here is for a user who is not signed in to the app, so a fallback policy must not apply.
        var group = endpoints.MapGroup("");
        group.AllowAnonymous().ExcludeFromDescription();
        group.MapGet(options.LoginPath, LoginPage);
        if (options.PasswordSignIn)
        {
            group.MapPost(options.LoginPath, LoginAsync);
        }

        if (options.ExternalProviders.Count > 0)
        {
            group.MapGet(ExternalPath + "/{provider}", ExternalStart);
            group.MapGet(ExternalPath + "/{provider}/callback", ExternalCallbackAsync);
        }

        group.MapGet(options.ConsentPath, ConsentPageAsync);
        group.MapPost(options.ConsentPath, ConsentAsync);
        group.MapMethods(AuthorizePath, [HttpMethods.Get, HttpMethods.Post], AuthorizeAsync);
        return group;
    }
}

/// <summary>Settings for OpenIddict that come from <see cref="AppKitMcpOptions"/> and the environment.</summary>
internal sealed class McpServerOptionsSetup(IOptions<AppKitMcpOptions> mcp, IHostEnvironment environment)
    : IConfigureOptions<OpenIddictServerOptions>
{
    public void Configure(OpenIddictServerOptions options)
    {
        var settings = mcp.Value;
        options.Issuer = new Uri(settings.Issuer, UriKind.Absolute);
        options.AccessTokenLifetime = settings.AccessTokenLifetime;
        options.RefreshTokenLifetime = settings.RefreshTokenLifetime;
        options.Resources.Add(new Uri(settings.ResourceUrl, UriKind.Absolute));
        options.CodeChallengeMethods.Clear();
        options.CodeChallengeMethods.Add(CodeChallengeMethods.Sha256);

        // This is an OAuth server for one resource, not an OpenID provider. Without openid in the scope list,
        // it is neither advertised nor accepted.
        options.Scopes.Remove(Scopes.OpenId);

        // The consent page is an authorization endpoint as well, so its GET and its POST carry a request that
        // OpenIddict has validated, and the POST can sign in or refuse. Metadata names the first one.
        options.AuthorizationEndpointUris.Clear();
        options.AuthorizationEndpointUris.Add(new Uri(AppKitMcpOAuthEndpoints.AuthorizePath.TrimStart('/'), UriKind.Relative));
        options.AuthorizationEndpointUris.Add(new Uri(settings.ConsentPath.TrimStart('/'), UriKind.Relative));

        if (environment.IsDevelopment())
        {
            // Keys that live as long as the process. Tokens stop working on restart, which is fine in development.
            options.SigningCredentials.Add(new SigningCredentials(
                new RsaSecurityKey(RSA.Create(2048)), SecurityAlgorithms.RsaSha256));
            options.EncryptionCredentials.Add(new EncryptingCredentials(
                new RsaSecurityKey(RSA.Create(2048)), SecurityAlgorithms.RsaOAEP, SecurityAlgorithms.Aes256CbcHmacSha512));
            return;
        }

        // Options validation on start has already checked that both load.
        options.SigningCredentials.Add(new SigningCredentials(
            new X509SecurityKey(AppKitMcpOptions.LoadCertificate(settings.SigningCertificate!)), SecurityAlgorithms.RsaSha256));
        options.EncryptionCredentials.Add(new EncryptingCredentials(
            new X509SecurityKey(AppKitMcpOptions.LoadCertificate(settings.EncryptionCertificate!)),
            SecurityAlgorithms.RsaOAEP, SecurityAlgorithms.Aes256CbcHmacSha512));
    }
}

/// <summary>Whether <c>AddAppKitMcp</c> got an <c>isActive</c> check.</summary>
internal sealed record McpActiveCheck(bool Present);

/// <summary>
/// Runs <see cref="AppKitMcpOptions.Validate"/> for the current environment. <see cref="AppKitMcpOptions.AllowAnyActiveUser"/>
/// also needs the <c>isActive</c> check, since that check then decides alone who may connect.
/// </summary>
internal sealed class McpOptionsValidator(IHostEnvironment environment, McpActiveCheck active) : IValidateOptions<AppKitMcpOptions>
{
    public ValidateOptionsResult Validate(string? name, AppKitMcpOptions options)
    {
        var problems = AppKitMcpOptions.Validate(options, environment.IsDevelopment()).ToList();
        if (options.AllowAnyActiveUser && !active.Present)
        {
            problems.Add("AllowAnyActiveUser needs the isActive check passed to AddAppKitMcp.");
        }

        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}

/// <summary>
/// Resolves the client_id of every authorize and token request through <see cref="IMcpClientResolver"/>, before
/// OpenIddict looks the client up. A refused client is refused here, even when an application was stored for it
/// before. An allowed client gets an OpenIddict application that matches its metadata document now.
/// </summary>
internal sealed partial class McpClientRegistration<TContext>(
    IMcpClientResolver resolver,
    OpenIddictApplicationManager<OpenIddictEntityFrameworkCoreApplication> applications,
    IOpenIddictApplicationCache<OpenIddictEntityFrameworkCoreApplication> cache,
    TContext db,
    IOptions<AppKitMcpOptions> options,
    ILogger<McpClientRegistration<TContext>> logger,
    TimeProvider? timeProvider = null) : IOpenIddictServerHandler<ProcessAuthenticationContext>
    where TContext : DbContext
{
    /// <summary>The application property that holds when the client's metadata document last resolved, in ISO 8601 UTC.</summary>
    public const string ConfirmedAtProperty = "appkit_mcp_confirmed_at";

    /// <summary>A successful resolve rewrites <see cref="ConfirmedAtProperty"/> at most this often.</summary>
    public static readonly TimeSpan ConfirmedAtRefresh = TimeSpan.FromHours(1);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async ValueTask HandleAsync(ProcessAuthenticationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.EndpointType is not (OpenIddictServerEndpointType.Authorization or OpenIddictServerEndpointType.Token)
            || string.IsNullOrEmpty(context.ClientId))
        {
            // OpenIddict refuses a request without a client_id itself.
            return;
        }

        var result = await resolver.ResolveAsync(context.ClientId, context.CancellationToken).ConfigureAwait(false);
        var token = context.EndpointType is OpenIddictServerEndpointType.Token;
        if (result.Client is null && result.Unavailable && token
            && await applications.FindByClientIdAsync(context.ClientId, context.CancellationToken).ConfigureAwait(false) is { } stored)
        {
            await UseStoredClientAsync(context, stored).ConfigureAwait(false);
            return;
        }

        if (result.Client is null)
        {
            LogRefused(logger, context.EndpointType, result.Unavailable);
            if (result.Unavailable && !token)
            {
                // No redirect: the redirect URI is not trusted yet, so OpenIddict shows the error itself.
                context.Reject(
                    error: Errors.TemporarilyUnavailable,
                    description: "The client's metadata document could not be loaded. Try again later.");
                return;
            }

            context.Reject(
                error: token ? Errors.InvalidClient : Errors.InvalidRequest,
                description: "The client_id is not an allowed client.");
            return;
        }

        await SyncAsync(Describe(result.Client, options.Value.ResourceUrl), context.CancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The metadata document could not be loaded for now, but the client_id passed the local checks and has a
    /// stored application. That application stands in, so a short outage does not end the connection, as long
    /// as every redirect URI on it is still allowed and the last successful check is within
    /// <see cref="AppKitMcpOptions.StoredClientGrace"/>.
    /// </summary>
    private async Task UseStoredClientAsync(ProcessAuthenticationContext context, OpenIddictEntityFrameworkCoreApplication stored)
    {
        var settings = options.Value;
        var current = new OpenIddictApplicationDescriptor();
        await applications.PopulateAsync(current, stored, context.CancellationToken).ConfigureAwait(false);

        if (!current.RedirectUris.All(u => McpRedirectUris.MatchesAny(u.OriginalString, settings.AllowedRedirectUris)))
        {
            LogRefused(logger, context.EndpointType, unavailable: true);
            context.Reject(error: Errors.InvalidClient, description: "The client_id is not an allowed client.");
            return;
        }

        // A confirmation time in the future cannot come from this server's clock, so it counts as stale.
        var confirmedAt = ConfirmedAt(current);
        var now = _time.GetUtcNow();
        if (confirmedAt is null || confirmedAt.Value > now || now - confirmedAt.Value > settings.StoredClientGrace)
        {
            // RFC 6749 lists no "try again later" error for the token endpoint. temporarily_unavailable is the
            // registered OAuth error with that meaning, so a client keeps its refresh token and retries, where
            // invalid_client or invalid_grant would tell it the connection is gone. McpTokenResponseStatus
            // sends it with 503 and Retry-After.
            LogStaleStoredClient(logger);
            context.Reject(
                error: Errors.TemporarilyUnavailable,
                description: "The client's metadata document could not be loaded. Try again later.");
            return;
        }

        LogStoredClientUsed(logger);
    }

    private static DateTimeOffset? ConfirmedAt(OpenIddictApplicationDescriptor descriptor) =>
        descriptor.Properties.TryGetValue(ConfirmedAtProperty, out var value)
        && value.ValueKind == System.Text.Json.JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    private System.Text.Json.JsonElement ConfirmedNow() =>
        System.Text.Json.JsonSerializer.SerializeToElement(
            _time.GetUtcNow().UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    internal static OpenIddictApplicationDescriptor Describe(McpClientDocument client, string resourceUrl)
    {
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = client.ClientId,
            DisplayName = client.ClientName,
            ClientType = ClientTypes.Public,
            ConsentType = ConsentTypes.Explicit,
        };
        foreach (var uri in client.RedirectUris)
        {
            descriptor.RedirectUris.Add(new Uri(uri, UriKind.Absolute));
        }

        descriptor.Permissions.UnionWith(
        [
            Permissions.Endpoints.Authorization,
            Permissions.Endpoints.Token,
            Permissions.GrantTypes.AuthorizationCode,
            Permissions.GrantTypes.RefreshToken,
            Permissions.ResponseTypes.Code,
            Permissions.Prefixes.Scope + AppKitMcpScopes.ContentRead,
            Permissions.Prefixes.Scope + AppKitMcpScopes.ContentWrite,
            Permissions.Prefixes.Resource + resourceUrl,
        ]);
        descriptor.Requirements.Add(Requirements.Features.ProofKeyForCodeExchange);
        return descriptor;
    }

    private async Task SyncAsync(OpenIddictApplicationDescriptor desired, CancellationToken ct)
    {
        // A second attempt covers another request that created or changed the same application in between.
        for (var attempt = 0; ; attempt++)
        {
            var application = await applications.FindByClientIdAsync(desired.ClientId!, ct).ConfigureAwait(false);
            var created = application is null;
            application ??= new OpenIddictEntityFrameworkCoreApplication();
            try
            {
                if (created)
                {
                    desired.Properties[ConfirmedAtProperty] = ConfirmedNow();
                    await applications.PopulateAsync(application, desired, ct).ConfigureAwait(false);
                    await applications.CreateAsync(application, ct).ConfigureAwait(false);
                    return;
                }

                var current = new OpenIddictApplicationDescriptor();
                await applications.PopulateAsync(current, application, ct).ConfigureAwait(false);

                // Keep the stored time while it is less than an hour old, so a successful resolve does not write
                // the row on every request. Same then sees no difference.
                var confirmedAt = ConfirmedAt(current);
                var now = _time.GetUtcNow();
                desired.Properties[ConfirmedAtProperty] =
                    confirmedAt is not null && confirmedAt.Value <= now && now - confirmedAt.Value < ConfirmedAtRefresh
                        ? current.Properties[ConfirmedAtProperty]
                        : ConfirmedNow();
                if (!Same(current, desired))
                {
                    await applications.UpdateAsync(application, desired, ct).ConfigureAwait(false);
                }

                return;
            }
            catch (Exception ex) when (attempt == 0
                && ex is DbUpdateException or OpenIddictExceptions.ConcurrencyException or OpenIddictExceptions.ValidationException)
            {
                // Another request created or changed the row in between. A ValidationException is OpenIddict
                // finding the client_id taken before the insert. Forget this copy, read the row again and put it
                // in OpenIddict's per-request cache, which still holds the first lookup (possibly a cached miss)
                // that the next lookup and OpenIddict's own client checks would otherwise return.
                db.Entry(application).State = EntityState.Detached;
                var stored = await db.Set<OpenIddictEntityFrameworkCoreApplication>()
                    .FirstOrDefaultAsync(a => a.ClientId == desired.ClientId, ct).ConfigureAwait(false);
                if (stored is not null)
                {
                    await cache.AddAsync(stored, ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Whether the stored application <paramref name="a"/> already matches <paramref name="b"/>, field by field.
    /// Properties are compared by their JSON text.
    /// </summary>
    private static bool Same(OpenIddictApplicationDescriptor a, OpenIddictApplicationDescriptor b) =>
        a.ApplicationType == b.ApplicationType
        && a.ClientType == b.ClientType
        && a.ClientSecret == b.ClientSecret
        && a.ConsentType == b.ConsentType
        && a.DisplayName == b.DisplayName
        && a.DisplayNames.Count == b.DisplayNames.Count
        && a.DisplayNames.All(n => b.DisplayNames.TryGetValue(n.Key, out var name) && name == n.Value)
        && a.JsonWebKeySet is null && b.JsonWebKeySet is null
        && a.RedirectUris.Select(u => u.OriginalString).ToHashSet(StringComparer.Ordinal)
            .SetEquals(b.RedirectUris.Select(u => u.OriginalString))
        && a.PostLogoutRedirectUris.Select(u => u.OriginalString).ToHashSet(StringComparer.Ordinal)
            .SetEquals(b.PostLogoutRedirectUris.Select(u => u.OriginalString))
        && a.Permissions.SetEquals(b.Permissions)
        && a.Requirements.SetEquals(b.Requirements)
        && a.Settings.Count == b.Settings.Count
        && a.Settings.All(n => b.Settings.TryGetValue(n.Key, out var value) && value == n.Value)
        && a.Properties.Count == b.Properties.Count
        && a.Properties.All(n => b.Properties.TryGetValue(n.Key, out var value) && value.GetRawText() == n.Value.GetRawText());

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP client refused at the {Endpoint} endpoint, unavailable: {Unavailable}")]
    private static partial void LogRefused(ILogger logger, OpenIddictServerEndpointType endpoint, bool unavailable);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP client metadata unavailable, the stored application is used for a token request")]
    private static partial void LogStoredClientUsed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP client metadata unavailable and the stored application was last confirmed too long ago")]
    private static partial void LogStaleStoredClient(ILogger logger);
}

/// <summary>Requires exactly one resource on an authorize request, equal to <see cref="AppKitMcpOptions.ResourceUrl"/>.</summary>
internal sealed class RequireMcpResource(IOptions<AppKitMcpOptions> options)
    : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateAuthorizationRequestContext>()
            .UseSingletonHandler<RequireMcpResource>()
            .SetOrder(OpenIddictServerHandlers.Authentication.ValidateResourceParameter.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var resources = context.Request.GetResources();
        if (resources.Length != 1 || !string.Equals(resources[0], options.Value.ResourceUrl, StringComparison.Ordinal))
        {
            context.Reject(
                error: Errors.InvalidTarget,
                description: "The resource parameter must name the MCP endpoint exactly once.");
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Requires content:read on an authorize request. The MCP endpoint needs content:read, so a request without it,
/// even one for content:write, would grant nothing the endpoint accepts. It is refused with invalid_scope instead
/// of reaching the consent page.
/// </summary>
internal sealed class RequireContentScope : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateAuthorizationRequestContext>()
            .UseSingletonHandler<RequireContentScope>()
            .SetOrder(OpenIddictServerHandlers.Authentication.ValidateScopePermissions.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Request.HasScope(AppKitMcpScopes.ContentRead))
        {
            context.Reject(
                error: Errors.InvalidScope,
                description: "The scope parameter must include content:read.");
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Fixes what an authorization grants, whatever the sign-in put on the principal: the MCP endpoint as the only
/// resource, so access tokens carry it as their audience, offline_access, so the client gets a refresh token,
/// and the user's current security stamp. The stamp claim has no destination, so it stays inside the encrypted
/// code and refresh token and never reaches an access token. The token endpoint compares it later. The access token
/// gets <see cref="McpStampHash.ClaimType"/> instead, a hash of the stamp that the MCP endpoint compares.
/// </summary>
internal sealed class AttachMcpGrant<TUser>(UserManager<TUser> users, IOptions<AppKitMcpOptions> options)
    : IOpenIddictServerHandler<ProcessSignInContext>
    where TUser : class
{
    public async ValueTask HandleAsync(ProcessSignInContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.EndpointType is not OpenIddictServerEndpointType.Authorization || context.Principal is null)
        {
            return;
        }

        var subject = context.Principal.GetClaim(Claims.Subject);
        var user = string.IsNullOrEmpty(subject) ? null : await users.FindByIdAsync(subject).ConfigureAwait(false);
        if (user is null)
        {
            context.Reject(error: Errors.AccessDenied, description: "The user could not be found.");
            return;
        }

        context.Principal.SetResources(options.Value.ResourceUrl);
        context.Principal.SetScopes(context.Principal.GetScopes().Add(Scopes.OfflineAccess).Distinct(StringComparer.Ordinal));

        // SetClaim replaces any claim of this type, together with any destination the sign-in gave it.
        var stampType = users.Options.ClaimsIdentity.SecurityStampClaimType;
        var stamp = users.SupportsUserSecurityStamp ? await users.GetSecurityStampAsync(user).ConfigureAwait(false) : null;
        context.Principal.SetClaim(stampType, stamp);

        // The access token gets a hash of the stamp instead, so the MCP endpoint sees a stamp change without the
        // readable token holding the stamp itself.
        context.Principal.SetClaim(McpStampHash.ClaimType, stamp is null ? null : McpStampHash.Compute(stamp));
        context.Principal.FindFirst(McpStampHash.ClaimType)?.SetDestinations(Destinations.AccessToken);
    }
}

/// <summary>The user checks that run before the token endpoint issues tokens.</summary>
internal sealed class McpUserCheckOptions<TUser>
    where TUser : class
{
    /// <summary>Returns false for a user who may no longer use the app. Null means every user is active.</summary>
    public Func<TUser, bool>? IsActive { get; set; }
}

/// <summary>
/// Checks the user again before a code or refresh token is turned into tokens, with <see cref="McpUserVerifier{TUser}"/>.
/// The grant is refused with invalid_grant when the user is gone, locked out, not active or no longer in the
/// required role, or when the user store keeps security stamps and the grant has no stamp or one that no longer
/// matches the user's.
/// </summary>
internal sealed partial class McpTokenUserCheck<TUser>(
    McpUserVerifier<TUser> verifier,
    ILogger<McpTokenUserCheck<TUser>> logger) : IOpenIddictServerHandler<HandleTokenRequestContext>
    where TUser : IdentityUser
{
    public async ValueTask HandleAsync(HandleTokenRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Request.IsAuthorizationCodeGrantType() && !context.Request.IsRefreshTokenGrantType())
        {
            return;
        }

        var (user, reason) = await verifier.CheckAsync(context.Principal).ConfigureAwait(false);
        if (user is null)
        {
            LogRefused(logger, reason!);
            context.Reject(error: Errors.InvalidGrant, description: "The user may no longer use this connection.");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP token request refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);
}

/// <summary>
/// Sends a temporarily_unavailable token error as 503 with Retry-After, so the client knows to try again later.
/// OpenIddict would send it as 400.
/// </summary>
internal sealed class McpTokenResponseStatus : IOpenIddictServerHandler<ApplyTokenResponseContext>
{
    public const int RetryAfterSeconds = 60;

    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ApplyTokenResponseContext>()
            .UseSingletonHandler<McpTokenResponseStatus>()
            .SetOrder(OpenIddict.Server.AspNetCore.OpenIddictServerAspNetCoreHandlers.AttachHttpResponseCode<ApplyTokenResponseContext>.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(ApplyTokenResponseContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Transaction.Response?.Error == Errors.TemporarilyUnavailable
            && context.Transaction.GetHttpRequest()?.HttpContext.Response is { } response)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Adds what MCP clients look for to the server metadata.</summary>
internal sealed class AttachMcpMetadata : IOpenIddictServerHandler<HandleConfigurationRequestContext>
{
    public const string ClientIdMetadataDocumentSupported = "client_id_metadata_document_supported";

    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<HandleConfigurationRequestContext>()
            .UseSingletonHandler<AttachMcpMetadata>()
            .SetOrder(OpenIddictServerHandlers.Discovery.AttachAdditionalMetadata.Descriptor.Order + 1_000)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(HandleConfigurationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Every client is public and proves itself with PKCE, so "none" is the only method that works.
        context.TokenEndpointAuthenticationMethods.Clear();
        context.TokenEndpointAuthenticationMethods.Add(ClientAuthenticationMethods.None);
        context.Metadata[ClientIdMetadataDocumentSupported] = true;
        return ValueTask.CompletedTask;
    }
}
