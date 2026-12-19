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
public static class AppKitMcpOAuthEndpoints
{
    /// <summary>The authorize endpoint. OpenIddict validates the request before the mapped endpoint runs.</summary>
    public const string AuthorizePath = "/oauth/authorize";

    /// <summary>The token endpoint. OpenIddict handles it in full.</summary>
    public const string TokenPath = "/oauth/token";

    /// <summary>
    /// Maps the authorize endpoint. OpenIddict has already refused an invalid request, so the endpoint only sees
    /// requests from an allowed client with S256 PKCE, an allowed redirect URI, known scopes and the MCP resource.
    /// It sends the user to <see cref="AppKitMcpOptions.LoginPath"/> with the whole request in <c>ReturnUrl</c>.
    /// </summary>
    public static IEndpointConventionBuilder MapAppKitMcpOAuth(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapMethods(AuthorizePath, [HttpMethods.Get, HttpMethods.Post], AuthorizeAsync)
            .ExcludeFromDescription();
    }

    private static async Task<IResult> AuthorizeAsync(HttpContext http, IOptions<AppKitMcpOptions> options)
    {
        if (http.GetOpenIddictServerRequest() is null)
        {
            return Results.BadRequest();
        }

        return Results.Redirect(await LoginUrlAsync(http, options.Value.LoginPath));
    }

    /// <summary>The login URL whose ReturnUrl repeats the authorize request, as a GET with every parameter in the query.</summary>
    internal static async Task<string> LoginUrlAsync(HttpContext http, string loginPath)
    {
        var request = http.Request;
        var query = HttpMethods.IsPost(request.Method) && request.HasFormContentType
            ? QueryString.Create(await request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false))
            : request.QueryString;
        var returnUrl = request.PathBase + request.Path + query;
        return request.PathBase + loginPath + QueryString.Create("ReturnUrl", returnUrl);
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

/// <summary>Runs <see cref="AppKitMcpOptions.Validate"/> for the current environment.</summary>
internal sealed class McpOptionsValidator(IHostEnvironment environment) : IValidateOptions<AppKitMcpOptions>
{
    public ValidateOptionsResult Validate(string? name, AppKitMcpOptions options)
    {
        var problems = AppKitMcpOptions.Validate(options, environment.IsDevelopment());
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
    ILogger<McpClientRegistration<TContext>> logger) : IOpenIddictServerHandler<ProcessAuthenticationContext>
    where TContext : DbContext
{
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
        if (result.Client is null)
        {
            LogRefused(logger, context.EndpointType);
            context.Reject(
                error: context.EndpointType is OpenIddictServerEndpointType.Token ? Errors.InvalidClient : Errors.InvalidRequest,
                description: "The client_id is not an allowed client.");
            return;
        }

        await SyncAsync(Describe(result.Client, options.Value.ResourceUrl), context.CancellationToken).ConfigureAwait(false);
    }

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
                    await applications.PopulateAsync(application, desired, ct).ConfigureAwait(false);
                    await applications.CreateAsync(application, ct).ConfigureAwait(false);
                    return;
                }

                var current = new OpenIddictApplicationDescriptor();
                await applications.PopulateAsync(current, application, ct).ConfigureAwait(false);
                if (!Same(current, desired))
                {
                    await applications.UpdateAsync(application, desired, ct).ConfigureAwait(false);
                }

                return;
            }
            catch (Exception ex) when (attempt == 0 && ex is DbUpdateException or OpenIddictExceptions.ConcurrencyException)
            {
                // Forget this copy, in EF and in OpenIddict's per-request cache, so the next lookup reads the row.
                db.Entry(application).State = EntityState.Detached;
                await cache.RemoveAsync(application, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool Same(OpenIddictApplicationDescriptor a, OpenIddictApplicationDescriptor b) =>
        a.DisplayName == b.DisplayName
        && a.ClientType == b.ClientType
        && a.ConsentType == b.ConsentType
        && a.ClientSecret is null
        && a.RedirectUris.Select(u => u.OriginalString).ToHashSet(StringComparer.Ordinal)
            .SetEquals(b.RedirectUris.Select(u => u.OriginalString))
        && a.PostLogoutRedirectUris.Count == 0
        && a.Permissions.SetEquals(b.Permissions)
        && a.Requirements.SetEquals(b.Requirements)
        && a.Settings.Count == 0;

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP client refused at the {Endpoint} endpoint")]
    private static partial void LogRefused(ILogger logger, OpenIddictServerEndpointType endpoint);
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
/// Fixes what an authorization grants, whatever the sign-in put on the principal: the MCP endpoint as the only
/// resource, so access tokens carry it as their audience, and offline_access, so the client gets a refresh token.
/// </summary>
internal sealed class AttachMcpGrant(IOptions<AppKitMcpOptions> options) : IOpenIddictServerHandler<ProcessSignInContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ProcessSignInContext>()
            .UseSingletonHandler<AttachMcpGrant>()
            .SetOrder(OpenIddictServerHandlers.InferResources.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(ProcessSignInContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.EndpointType is OpenIddictServerEndpointType.Authorization && context.Principal is not null)
        {
            context.Principal.SetResources(options.Value.ResourceUrl);
            context.Principal.SetScopes(context.Principal.GetScopes().Add(Scopes.OfflineAccess).Distinct(StringComparer.Ordinal));
        }

        return ValueTask.CompletedTask;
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
/// Checks the user again before a code or refresh token is turned into tokens. The grant is refused with
/// invalid_grant when the user is gone, locked out, not active or no longer in the required role, or when the
/// principal carries a security stamp that no longer matches the user's.
/// </summary>
internal sealed partial class McpTokenUserCheck<TUser>(
    UserManager<TUser> users,
    McpUserCheckOptions<TUser> check,
    IOptions<AppKitMcpOptions> options,
    ILogger<McpTokenUserCheck<TUser>> logger) : IOpenIddictServerHandler<HandleTokenRequestContext>
    where TUser : class
{
    public async ValueTask HandleAsync(HandleTokenRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Request.IsAuthorizationCodeGrantType() && !context.Request.IsRefreshTokenGrantType())
        {
            return;
        }

        var reason = await CheckAsync(context.Principal).ConfigureAwait(false);
        if (reason is not null)
        {
            LogRefused(logger, reason);
            context.Reject(error: Errors.InvalidGrant, description: "The user may no longer use this connection.");
        }
    }

    private async Task<string?> CheckAsync(System.Security.Claims.ClaimsPrincipal? principal)
    {
        var subject = principal?.GetClaim(Claims.Subject);
        if (string.IsNullOrEmpty(subject))
        {
            return "no subject";
        }

        var user = await users.FindByIdAsync(subject).ConfigureAwait(false);
        if (user is null)
        {
            return "user not found";
        }

        if (await users.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            return "user locked out";
        }

        if (check.IsActive is { } isActive && !isActive(user))
        {
            return "user not active";
        }

        if (!await users.IsInRoleAsync(user, options.Value.RequiredRole).ConfigureAwait(false))
        {
            return "user not in the required role";
        }

        var stamp = principal!.GetClaim(users.Options.ClaimsIdentity.SecurityStampClaimType);
        if (stamp is not null && users.SupportsUserSecurityStamp
            && !string.Equals(stamp, await users.GetSecurityStampAsync(user).ConfigureAwait(false), StringComparison.Ordinal))
        {
            return "security stamp changed";
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP token request refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);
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
