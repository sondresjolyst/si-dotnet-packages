using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>The authorization policies and the authentication scheme of the MCP endpoint.</summary>
public static class AppKitMcpPolicies
{
    /// <summary>
    /// The policy of the MCP endpoint: an access token from this server for <see cref="AppKitMcpOptions.ResourceUrl"/>
    /// with <c>content:read</c>, whose user may still connect.
    /// </summary>
    public const string Endpoint = "AppKitMcp";

    /// <summary>For tools that read. Needs <c>content:read</c>.</summary>
    public const string Read = "AppKitMcp.Read";

    /// <summary>For tools that write. Needs <c>content:write</c>.</summary>
    public const string Write = "AppKitMcp.Write";

    /// <summary>
    /// The authentication scheme of the three policies. It validates the access token with OpenIddict and checks the
    /// user. A 401 from it points to the protected resource metadata.
    /// </summary>
    public const string AuthenticationScheme = "AppKitMcp.Bearer";
}

/// <summary>Registers and maps the MCP endpoint.</summary>
public static class McpEndpointExtensions
{
    /// <summary>
    /// Registers the MCP server with the stateless Streamable HTTP transport and the authorization filters, so a tool
    /// marked <c>[Authorize(Policy = AppKitMcpPolicies.Write)]</c> is hidden from and refused to a token without
    /// <c>content:write</c>. Add the tools to the returned builder, for example <c>.WithTools&lt;ContentTools&gt;()</c>.
    /// Call <see cref="McpServiceCollectionExtensions.AddAppKitMcp"/> too, which registers the policies.
    /// </summary>
    public static IMcpServerBuilder AddAppKitMcpServer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddMcpServer()
            .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
            .AddAuthorizationFilters();
    }

    /// <summary>
    /// Maps the MCP endpoint at <paramref name="path"/>, behind <see cref="AppKitMcpPolicies.Endpoint"/>. The path must
    /// be the path of <see cref="AppKitMcpOptions.ResourceUrl"/>. The check only requires that path to end with
    /// <paramref name="path"/>, because an app with a PathBase, such as <c>/api</c>, maps <c>/mcp</c> for the resource
    /// <c>https://example.com/api/mcp</c>. Call it after <c>UseAuthentication()</c> and <c>UseAuthorization()</c>.
    /// </summary>
    public static IEndpointConventionBuilder MapAppKitMcp(this IEndpointRouteBuilder endpoints, string path = "/mcp")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var resource = new Uri(endpoints.ServiceProvider.GetRequiredService<IOptions<AppKitMcpOptions>>().Value.ResourceUrl);
        if (!resource.AbsolutePath.TrimEnd('/').EndsWith(path.TrimEnd('/'), StringComparison.Ordinal))
        {
            // The protected resource metadata and the token audience both name ResourceUrl. An endpoint elsewhere
            // would send clients to metadata for another resource.
            throw new InvalidOperationException(
                $"MapAppKitMcp maps {path}, but ResourceUrl is {resource.AbsoluteUri}. Map the path of ResourceUrl.");
        }

        return endpoints.MapMcp(path).RequireAuthorization(AppKitMcpPolicies.Endpoint);
    }
}
