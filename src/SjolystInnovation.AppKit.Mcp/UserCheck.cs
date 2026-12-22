using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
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
/// at once. Then it checks the user with <see cref="McpUserVerifier{TUser}"/> and, when the store keeps security
/// stamps, that the token's <see cref="McpStampHash.ClaimType"/> matches the user's current stamp. The result is cached
/// for a minute per user and stamp hash. A challenge goes to the MCP scheme, which points the client to the protected
/// resource metadata.
/// </summary>
internal sealed partial class McpBearerHandler<TUser>(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    McpUserCheckCache cache)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
    where TUser : IdentityUser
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

        var users = Context.RequestServices.GetRequiredService<UserManager<TUser>>();
        var stampHash = result.Principal.GetClaim(McpStampHash.ClaimType);
        if (users.SupportsUserSecurityStamp && string.IsNullOrEmpty(stampHash))
        {
            LogRefused(Logger, "no security stamp hash in the token");
            return AuthenticateResult.Fail("The access token has no security stamp hash.");
        }

        if (!await cache.IsAllowedAsync(subject, stampHash ?? "", () => CheckAsync(users, subject, stampHash)).ConfigureAwait(false))
        {
            return AuthenticateResult.Fail("The user may no longer use this connection.");
        }

        return AuthenticateResult.Success(new AuthenticationTicket(result.Principal, Scheme.Name));
    }

    private async Task<bool> CheckAsync(UserManager<TUser> users, string subject, string? stampHash)
    {
        var user = await users.FindByIdAsync(subject).ConfigureAwait(false);
        var reason = user is null
            ? "user not found"
            : await Context.RequestServices.GetRequiredService<McpUserVerifier<TUser>>().CheckAllowedAsync(user).ConfigureAwait(false);
        if (reason is null && users.SupportsUserSecurityStamp
            && !McpStampHash.Matches(await users.GetSecurityStampAsync(user!).ConfigureAwait(false), stampHash!))
        {
            reason = "security stamp changed";
        }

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
/// The claim that ties an MCP access token to the user's security stamp without holding it: base64url of the
/// SHA-256 of the stamp. Access tokens are signed, not encrypted, so anyone holding one can read it.
/// </summary>
internal static class McpStampHash
{
    public const string ClaimType = "appkit_mcp_sh";

    public static string Compute(string stamp) =>
        Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));

    /// <summary>Whether <paramref name="hash"/> is the hash of <paramref name="stamp"/>, compared in constant time.</summary>
    public static bool Matches(string? stamp, string hash) =>
        stamp is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Compute(stamp)), Encoding.UTF8.GetBytes(hash));
}

/// <summary>
/// The result of the MCP user check per user id and stamp hash, kept for <see cref="Duration"/> on the app's
/// <see cref="TimeProvider"/>. A user who loses the role, is deactivated or gets a new security stamp is refused
/// within that time.
/// </summary>
internal sealed class McpUserCheckCache(TimeProvider time)
{
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(1);

    // Only a few admin users ever connect, so a sweep of expired entries now and then keeps this small.
    private const int SweepAbove = 256;

    private readonly ConcurrentDictionary<(string UserId, string StampHash), (bool Allowed, DateTimeOffset Expires)> _entries = new();

    public async Task<bool> IsAllowedAsync(string userId, string stampHash, Func<Task<bool>> check)
    {
        var key = (userId, stampHash);
        var now = time.GetUtcNow();
        if (_entries.TryGetValue(key, out var entry) && entry.Expires > now)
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

        _entries[key] = (allowed, now + Duration);
        return allowed;
    }

    /// <summary>Forgets the user's results, so the next request checks again.</summary>
    public void Remove(string userId)
    {
        foreach (var entry in _entries.Where(e => e.Key.UserId == userId))
        {
            _entries.TryRemove(entry);
        }
    }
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
    /// <see cref="AppKitMcpPolicies.AuthenticationScheme"/> and the three policies. The default schemes stay as they are, but
    /// the app's JWT bearer leaves requests to the MCP endpoint unauthenticated instead of failing on the MCP token.
    /// </summary>
    public static void AddMcpResourceServer<TUser>(this IServiceCollection services)
        where TUser : IdentityUser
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
        // PostConfigure runs after AddAppKitJwtBearer sets its events, so the skip wraps them.
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, McpBearerSkip.Apply);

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
