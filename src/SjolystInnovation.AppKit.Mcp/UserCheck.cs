using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>
/// The scheme of <see cref="AppKitMcpPolicies.AuthenticationScheme"/>. It authenticates with the OpenIddict validation
/// scheme only, which checks the signature, the issuer, the audience (<see cref="AppKitMcpOptions.ResourceUrl"/>), the
/// lifetime, and that the token and its authorization are still valid in the database, so a revoked connection stops
/// at once. Then it checks the user with <see cref="McpUserVerifier{TUser}"/>, cached for a minute per user. A
/// challenge goes to the MCP scheme, which points the client to the protected resource metadata.
/// </summary>
internal sealed partial class McpBearerHandler<TUser>(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    McpUserCheckCache cache)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
    where TUser : class
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var result = await Context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme).ConfigureAwait(false);
        if (result.None)
        {
            return AuthenticateResult.NoResult();
        }

        if (!result.Succeeded || result.Principal is null)
        {
            return AuthenticateResult.Fail(result.Failure ?? new InvalidOperationException("The access token is not valid."));
        }

        var subject = result.Principal.GetClaim(Claims.Subject);
        if (string.IsNullOrEmpty(subject))
        {
            return AuthenticateResult.Fail("The access token has no subject.");
        }

        if (!await cache.IsAllowedAsync(subject, () => CheckAsync(subject)).ConfigureAwait(false))
        {
            return AuthenticateResult.Fail("The user may no longer use this connection.");
        }

        return AuthenticateResult.Success(new AuthenticationTicket(result.Principal, Scheme.Name));
    }

    private async Task<bool> CheckAsync(string subject)
    {
        var users = Context.RequestServices.GetRequiredService<UserManager<TUser>>();
        var user = await users.FindByIdAsync(subject).ConfigureAwait(false);
        var reason = user is null
            ? "user not found"
            : await Context.RequestServices.GetRequiredService<McpUserVerifier<TUser>>().CheckAllowedAsync(user).ConfigureAwait(false);
        if (reason is not null)
        {
            LogRefused(Logger, reason);
        }

        return reason is null;
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        Context.ChallengeAsync(McpAuthenticationDefaults.AuthenticationScheme, properties);

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        Response.Headers.WWWAuthenticate = "Bearer error=\"insufficient_scope\"";
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP request refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);
}

/// <summary>
/// The result of the MCP user check per user id, kept for <see cref="Duration"/> on the app's
/// <see cref="TimeProvider"/>. A user who loses the role or is deactivated is refused within that time.
/// </summary>
internal sealed class McpUserCheckCache(TimeProvider time)
{
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(1);

    // Only a few admin users ever connect, so a sweep of expired entries now and then keeps this small.
    private const int SweepAbove = 256;

    private readonly ConcurrentDictionary<string, (bool Allowed, DateTimeOffset Expires)> _entries = new(StringComparer.Ordinal);

    public async Task<bool> IsAllowedAsync(string userId, Func<Task<bool>> check)
    {
        var now = time.GetUtcNow();
        if (_entries.TryGetValue(userId, out var entry) && entry.Expires > now)
        {
            return entry.Allowed;
        }

        var allowed = await check().ConfigureAwait(false);
        if (_entries.Count >= SweepAbove)
        {
            foreach (var old in _entries.Where(e => e.Value.Expires <= now))
            {
                _entries.TryRemove(old);
            }
        }

        _entries[userId] = (allowed, now + Duration);
        return allowed;
    }

    /// <summary>Forgets the user's result, so the next request checks again.</summary>
    public void Remove(string userId) => _entries.TryRemove(userId, out _);
}

/// <summary>The audience the OpenIddict validation accepts: the MCP endpoint only.</summary>
internal sealed class McpValidationOptionsSetup(IOptions<AppKitMcpOptions> mcp) : IConfigureOptions<OpenIddictValidationOptions>
{
    public void Configure(OpenIddictValidationOptions options) => options.Audiences.Add(mcp.Value.ResourceUrl);
}

/// <summary>
/// The protected resource metadata (RFC 9728) for <see cref="AppKitMcpOptions.ResourceUrl"/>, served at
/// <c>/.well-known/oauth-protected-resource</c> followed by the path of the resource, on the resource's host.
/// </summary>
internal sealed class McpAuthenticationOptionsSetup(IOptions<AppKitMcpOptions> mcp) : IConfigureNamedOptions<McpAuthenticationOptions>
{
    public void Configure(string? name, McpAuthenticationOptions options)
    {
        if (name == McpAuthenticationDefaults.AuthenticationScheme)
        {
            Configure(options);
        }
    }

    public void Configure(McpAuthenticationOptions options)
    {
        var settings = mcp.Value;
        options.ResourceMetadataUri = MetadataUri(settings.ResourceUrl);
        options.ResourceMetadata = new ProtectedResourceMetadata
        {
            Resource = settings.ResourceUrl,
            // OpenIddict publishes the issuer in this form, with the trailing slash, so the two match exactly.
            AuthorizationServers = { new Uri(settings.Issuer, UriKind.Absolute).AbsoluteUri },
            ScopesSupported = [AppKitMcpScopes.ContentRead, AppKitMcpScopes.ContentWrite],
            BearerMethodsSupported = ["header"],
        };
    }

    internal static Uri MetadataUri(string resourceUrl)
    {
        var resource = new Uri(resourceUrl, UriKind.Absolute);
        return new Uri(resource.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-protected-resource" + resource.AbsolutePath.TrimEnd('/'));
    }
}

internal static class McpResourceServerServices
{
    /// <summary>
    /// Registers the OpenIddict validation with the local server, the MCP scheme for the metadata and the challenge,
    /// <see cref="AppKitMcpPolicies.AuthenticationScheme"/> and the three policies. The default schemes stay as they are.
    /// </summary>
    public static void AddMcpResourceServer<TUser>(this IServiceCollection services)
        where TUser : class
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<McpUserCheckCache>();
        services.AddSingleton<IConfigureOptions<OpenIddictValidationOptions>, McpValidationOptionsSetup>();
        services.AddSingleton<IConfigureOptions<McpAuthenticationOptions>, McpAuthenticationOptionsSetup>();

        services.AddOpenIddict().AddValidation(validation =>
        {
            validation.UseLocalServer();
            validation.EnableTokenEntryValidation();
            validation.EnableAuthorizationEntryValidation();
            // Only the Authorization header, as the metadata says. A token in a URL ends up in logs.
            validation.UseAspNetCore()
                .DisableAccessTokenExtractionFromQueryString()
                .DisableAccessTokenExtractionFromBodyForm();
        });

        services.AddAuthentication()
            .AddMcp(_ => { })
            .AddScheme<AuthenticationSchemeOptions, McpBearerHandler<TUser>>(AppKitMcpPolicies.AuthenticationScheme, null);

        services.AddAuthorizationBuilder()
            .AddPolicy(AppKitMcpPolicies.Endpoint, p => RequireScope(p, AppKitMcpScopes.ContentRead))
            .AddPolicy(AppKitMcpPolicies.Read, p => RequireScope(p, AppKitMcpScopes.ContentRead))
            .AddPolicy(AppKitMcpPolicies.Write, p => RequireScope(p, AppKitMcpScopes.ContentWrite));
    }

    private static void RequireScope(AuthorizationPolicyBuilder policy, string scope) =>
        policy.AddAuthenticationSchemes(AppKitMcpPolicies.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireAssertion(context => context.User.HasScope(scope));
}
