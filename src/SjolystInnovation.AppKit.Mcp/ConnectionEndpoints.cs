using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using SjolystInnovation.AppKit.Auth;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>The options for <see cref="McpConnectionEndpoints.MapAppKitMcpConnections"/>.</summary>
public sealed class AppKitMcpConnectionOptions
{
    /// <summary>The authorization policy the endpoints require. Defaults to <c>Admin</c>.</summary>
    public string Policy { get; set; } = "Admin";

    /// <summary>
    /// The authentication scheme the endpoints use. Defaults to <c>Bearer</c>, the scheme of AppKit's
    /// <c>AddAppKitJwtBearer</c>. MCP access tokens are not accepted here.
    /// </summary>
    public string AuthenticationScheme { get; set; } = JwtBearerDefaults.AuthenticationScheme;
}

/// <summary>The MCP server's address and name, as <c>GET {prefix}/server</c> returns them.</summary>
internal sealed record McpServerAddress(string ResourceUrl, string Name);

/// <summary>One connected client and the scopes the user granted it, as the connections API lists it.</summary>
internal sealed record McpConnection(
    string Id, string? ClientName, string? ClientHost, DateTimeOffset? CreatedAt, DateTimeOffset? LastUsedAt, IReadOnlyList<string> Scopes);

/// <summary>Maps the API where a user sees and removes the clients connected to their account.</summary>
public static class McpConnectionEndpoints
{
    /// <summary>
    /// Maps <c>GET</c> <paramref name="prefix"/>, which lists the caller's own valid connections as
    /// <c>[{ id, clientName, clientHost, createdAt, lastUsedAt, scopes }]</c>, newest first, and <c>DELETE</c>
    /// <paramref name="prefix"/><c>/{id}</c>, which revokes one of the caller's connections and all its tokens (204).
    /// An unknown id, a revoked connection and another user's connection all give 404. When the revoke cannot be saved
    /// because the connection changed at the same time, even after one retry, the answer is 409 and the client may
    /// try again. <c>clientHost</c> is the host of the client's metadata document URL, <c>clientName</c> its name,
    /// <c>lastUsedAt</c> when its newest token was issued and <c>scopes</c> the scopes the user granted, sorted. A
    /// client approved with two different scope sets has two connections. <c>GET</c> <paramref name="prefix"/><c>/server</c>
    /// returns <c>{ resourceUrl, name }</c>: the <see cref="AppKitMcpOptions.ResourceUrl"/> a user adds to an AI client,
    /// and the site name. The endpoints require <see cref="AppKitMcpConnectionOptions.Policy"/> with
    /// <see cref="AppKitMcpConnectionOptions.AuthenticationScheme"/>. Returns the group for more conventions.
    /// </summary>
    public static RouteGroupBuilder MapAppKitMcpConnections(
        this IEndpointRouteBuilder endpoints,
        string prefix = "/api/mcp/connections",
        Action<AppKitMcpConnectionOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = new AppKitMcpConnectionOptions();
        configure?.Invoke(options);

        var group = endpoints.MapGroup(prefix);
        group.RequireAuthorization(new AuthorizeAttribute(options.Policy) { AuthenticationSchemes = options.AuthenticationScheme });
        group.MapGet("", ListAsync);
        group.MapGet("server", Server);
        group.MapDelete("{id}", RevokeAsync);
        return group;
    }

    private static IResult Server(IOptions<AppKitMcpOptions> options) =>
        Results.Ok(new McpServerAddress(options.Value.ResourceUrl, AppKitMcpOAuthEndpoints.SiteName(options.Value)));

    private static async Task<IResult> ListAsync(
        HttpContext http,
        IOpenIddictAuthorizationManager authorizations,
        IOpenIddictApplicationManager applications,
        IOpenIddictTokenManager tokens)
    {
        if (http.User.GetUserId() is not { } userId)
        {
            return Results.Unauthorized();
        }

        var ct = http.RequestAborted;

        // Read the whole list first. The stores share one DbContext, which runs one query at a time.
        var owned = new List<object>();
        await foreach (var authorization in authorizations.FindBySubjectAsync(userId, ct).ConfigureAwait(false))
        {
            owned.Add(authorization);
        }

        var connections = new List<McpConnection>();
        foreach (var authorization in owned)
        {
            if (!await authorizations.HasStatusAsync(authorization, Statuses.Valid, ct).ConfigureAwait(false))
            {
                continue;
            }

            var id = (await authorizations.GetIdAsync(authorization, ct).ConfigureAwait(false))!;
            var applicationId = await authorizations.GetApplicationIdAsync(authorization, ct).ConfigureAwait(false);
            var application = applicationId is null ? null : await applications.FindByIdAsync(applicationId, ct).ConfigureAwait(false);
            string? clientName = null;
            string? clientHost = null;
            if (application is not null)
            {
                clientName = await applications.GetDisplayNameAsync(application, ct).ConfigureAwait(false);
                var clientId = await applications.GetClientIdAsync(application, ct).ConfigureAwait(false);
                clientHost = Uri.TryCreate(clientId, UriKind.Absolute, out var uri) ? uri.IdnHost : null;
            }

            DateTimeOffset? lastUsed = null;
            await foreach (var token in tokens.FindByAuthorizationIdAsync(id, ct).ConfigureAwait(false))
            {
                var created = await tokens.GetCreationDateAsync(token, ct).ConfigureAwait(false);
                if (created > lastUsed || lastUsed is null)
                {
                    lastUsed = created;
                }
            }

            var scopes = await authorizations.GetScopesAsync(authorization, ct).ConfigureAwait(false);
            connections.Add(new McpConnection(
                id,
                clientName,
                clientHost,
                await authorizations.GetCreationDateAsync(authorization, ct).ConfigureAwait(false),
                lastUsed,
                [.. scopes.Order(StringComparer.Ordinal)]));
        }

        return Results.Ok(connections.OrderByDescending(c => c.CreatedAt).ToList());
    }

    private static async Task<IResult> RevokeAsync(
        string id,
        HttpContext http,
        IOpenIddictAuthorizationManager authorizations,
        IOpenIddictTokenManager tokens)
    {
        if (http.User.GetUserId() is not { } userId)
        {
            return Results.Unauthorized();
        }

        var ct = http.RequestAborted;
        var authorization = await authorizations.FindByIdAsync(id, ct).ConfigureAwait(false);
        if (authorization is null
            || !string.Equals(await authorizations.GetSubjectAsync(authorization, ct).ConfigureAwait(false), userId, StringComparison.Ordinal)
            || !await authorizations.HasStatusAsync(authorization, Statuses.Valid, ct).ConfigureAwait(false))
        {
            return Results.NotFound();
        }

        // The authorization first: once it is revoked, the validation refuses every token issued under it.
        if (!await authorizations.TryRevokeAsync(authorization, ct).ConfigureAwait(false))
        {
            // Another change to the row came in between. This context still tracks the old copy, so the retry reads
            // the row again in a fresh scope. A row that someone else revoked in the meantime needs nothing more.
            using var scope = http.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateScope();
            var fresh = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
            var again = await fresh.FindByIdAsync(id, ct).ConfigureAwait(false);
            if (again is null)
            {
                return Results.NotFound();
            }

            if (await fresh.HasStatusAsync(again, Statuses.Valid, ct).ConfigureAwait(false)
                && !await fresh.TryRevokeAsync(again, ct).ConfigureAwait(false))
            {
                return Results.Conflict();
            }
        }

        await tokens.RevokeByAuthorizationIdAsync(id, ct).ConfigureAwait(false);
        return Results.NoContent();
    }
}
