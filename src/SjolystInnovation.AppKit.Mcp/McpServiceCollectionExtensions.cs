using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>Registers the MCP authorization server.</summary>
public static class McpServiceCollectionExtensions
{
    /// <summary>
    /// Registers an OAuth 2.1 authorization server for MCP clients on OpenIddict, stored in
    /// <typeparamref name="TContext"/>, whose model must call <see cref="McpModelBuilderExtensions.UseAppKitMcp"/>.
    /// It allows the authorization code flow with S256 PKCE and rotating refresh tokens for public clients only.
    /// A client is identified by its client metadata document on an allowlisted host. Access tokens are signed
    /// JWTs whose audience is <see cref="AppKitMcpOptions.ResourceUrl"/>. The options are bound from
    /// <paramref name="section"/>, then <paramref name="configure"/> runs, and start-up fails when they are invalid.
    /// The user signs in on a server-rendered login page, with a password or an external provider, and approves the
    /// client on a consent page. Between the two, the cookie scheme <see cref="AppKitMcpOAuthEndpoints.FlowScheme"/>
    /// holds the user id and security stamp for 15 minutes. Before the consent page shows and before the token
    /// endpoint issues tokens for a code or a refresh token, the user is checked again: the user must exist, not be
    /// locked out, still have <see cref="AppKitMcpOptions.RequiredRole"/> unless
    /// <see cref="AppKitMcpOptions.AllowAnyActiveUser"/> is set, and still have the security stamp from sign-in (the
    /// server records it in the grant). Identity must be registered for <typeparamref name="TUser"/>. Antiforgery is
    /// registered for the two forms, and Data Protection for the external sign-in state. It also registers the
    /// resource side: OpenIddict validation for access tokens whose audience is
    /// <see cref="AppKitMcpOptions.ResourceUrl"/>, the scheme <see cref="AppKitMcpPolicies.AuthenticationScheme"/>, the
    /// protected resource metadata and the policies in <see cref="AppKitMcpPolicies"/>. On every MCP request the user
    /// is checked again (exists, not locked out, active, has the role unless
    /// <see cref="AppKitMcpOptions.AllowAnyActiveUser"/> is set), with the result cached for a minute per user.
    /// <paramref name="isActive"/> returns false for a user who may no longer use the app, as in AppKit's
    /// <c>AddAppKitJwtBearer</c>. Null means every user is active. When AppKit deletes an account, the user's tokens
    /// and connections are deleted in the same transaction. A hosted service prunes old revoked and expired tokens and
    /// connections daily. The default authentication schemes are left as they are. Map the endpoints with
    /// <see cref="AppKitMcpOAuthEndpoints.MapAppKitMcpOAuth"/>, after <c>UseAuthentication()</c>.
    /// </summary>
    public static IServiceCollection AddAppKitMcp<TUser, TContext>(
        this IServiceCollection services,
        IConfigurationSection section,
        Action<AppKitMcpOptions>? configure = null,
        Func<TUser, bool>? isActive = null)
        where TUser : IdentityUser
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(section);

        services.AddOptions<AppKitMcpOptions>()
            .Bind(section)
            .Configure(o =>
            {
                // Only code may let every active user in, so a configuration value cannot open the server.
                o.AllowAnyActiveUser = false;
                configure?.Invoke(o);
            })
            .ValidateOnStart();
        services.AddSingleton(new McpActiveCheck(isActive is not null));
        services.AddSingleton<IValidateOptions<AppKitMcpOptions>, McpOptionsValidator>();
        services.AddAppKitMcpClientResolution();
        services.AddSingleton(new McpUserCheckOptions<TUser> { IsActive = isActive });
        services.AddMcpInteraction<TUser>();
        services.AddDataProtection();
        services.AddSingleton<McpExternalStateProtector>();
        services.AddSingleton<IMcpStartupWork, McpExternalProviderCheck<TUser>>();
        services.AddMcpResourceServer<TUser>();
        services.AddMcpMaintenance<TUser>();
        services.AddSingleton<IConfigureOptions<OpenIddictServerOptions>, McpServerOptionsSetup>();
        services.AddOptions<OpenIddictServerAspNetCoreOptions>()
            .Configure<IHostEnvironment>((o, environment) =>
                // Local development may run the API over plain http.
                o.DisableTransportSecurityRequirement = environment.IsDevelopment());

        services.AddOpenIddict()
            .AddCore(core => core.UseEntityFrameworkCore().UseDbContext<TContext>())
            .AddServer(server =>
            {
                // McpServerOptionsSetup sets the authorization endpoints, the authorize and consent paths.
                server.SetTokenEndpointUris(AppKitMcpOAuthEndpoints.TokenPath.TrimStart('/'));
                server.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow();
                server.RequireProofKeyForCodeExchange();
                server.RegisterScopes(AppKitMcpScopes.ContentRead, AppKitMcpScopes.ContentWrite);
                server.DisableAccessTokenEncryption();
                server.AddEventHandler(OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.ProcessAuthenticationContext>()
                    .UseScopedHandler<McpClientRegistration<TContext>>()
                    .SetOrder(OpenIddictServerHandlers.ValidateClientId.Descriptor.Order - 500)
                    .SetType(OpenIddictServerHandlerType.Custom)
                    .Build());
                server.AddEventHandler(OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.HandleTokenRequestContext>()
                    .UseScopedHandler<McpTokenUserCheck<TUser>>()
                    .SetOrder(OpenIddictServerHandlers.Exchange.AttachPrincipal.Descriptor.Order + 500)
                    .SetType(OpenIddictServerHandlerType.Custom)
                    .Build());
                // The same check, with loopback http redirects matched on any port.
                server.RemoveEventHandler(OpenIddictServerHandlers.Authentication.ValidateClientRedirectUri.Descriptor);
                server.AddEventHandler(McpValidateClientRedirectUri.Descriptor);
                server.AddEventHandler(RequireMcpResource.Descriptor);
                server.AddEventHandler(RequireContentScope.Descriptor);
                server.AddEventHandler(OpenIddictServerHandlerDescriptor.CreateBuilder<OpenIddictServerEvents.ProcessSignInContext>()
                    .UseScopedHandler<AttachMcpGrant<TUser>>()
                    .SetOrder(OpenIddictServerHandlers.InferResources.Descriptor.Order + 500)
                    .SetType(OpenIddictServerHandlerType.Custom)
                    .Build());
                server.AddEventHandler(AttachMcpMetadata.Descriptor);
                server.AddEventHandler(McpTokenResponseStatus.Descriptor);
                server.UseAspNetCore().EnableAuthorizationEndpointPassthrough();
            });
        return services;
    }
}
