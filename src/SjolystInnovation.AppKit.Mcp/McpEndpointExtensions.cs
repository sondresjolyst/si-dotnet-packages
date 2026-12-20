using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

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
    public static IMcpServerBuilder AddAppKitMcpServer(this IServiceCollection services) =>
        services.AddAppKitMcpServer(_ => { });

    /// <summary>
    /// Registers the MCP server as <see cref="AddAppKitMcpServer(IServiceCollection)"/> does. The server announces
    /// itself by <see cref="AppKitMcpOptions.SiteName"/>: the title is the site name, the name is a slug of it, and the
    /// description and instructions say that it holds the site's content tools. <paramref name="configure"/> runs
    /// after that, so it can change the server info, the instructions or any other server option. The defaults are
    /// applied after any <c>Configure&lt;McpServerOptions&gt;</c> registered before this call, so set them here.
    /// </summary>
    public static IMcpServerBuilder AddAppKitMcpServer(this IServiceCollection services, Action<McpServerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = services.AddMcpServer()
            .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
            .AddAuthorizationFilters();
        services.AddOptions<McpServerOptions>()
            .Configure<IOptions<AppKitMcpOptions>>((o, mcp) => McpServerIdentity.Apply(o, mcp.Value))
            .Configure(configure);
        return builder;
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

        return endpoints.MapMcp(path)
            .RequireAuthorization(AppKitMcpPolicies.Endpoint)
            .WithMetadata(McpEndpointMarker.Instance);
    }
}

/// <summary>Marks the endpoints that <see cref="McpEndpointExtensions.MapAppKitMcp"/> maps.</summary>
internal sealed class McpEndpointMarker
{
    public static readonly McpEndpointMarker Instance = new();

    public static bool IsMcpEndpoint(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<McpEndpointMarker>() is not null;
}

/// <summary>
/// Keeps the app's JWT bearer away from the MCP endpoint. The authentication middleware runs the default scheme on
/// every request. On the MCP endpoint that is the app's bearer, which fails on the MCP access token and logs it, while
/// the endpoint's policy authenticates with <see cref="AppKitMcpPolicies.AuthenticationScheme"/>.
/// </summary>
internal static class McpBearerSkip
{
    public static void Apply(JwtBearerOptions options)
    {
        options.Events ??= new JwtBearerEvents();
        var inner = options.Events.OnMessageReceived;
        options.Events.OnMessageReceived = context =>
        {
            if (McpEndpointMarker.IsMcpEndpoint(context.HttpContext))
            {
                context.NoResult();
                return Task.CompletedTask;
            }

            return inner(context);
        };
    }
}

/// <summary>The name, title, description and instructions the MCP server announces to clients.</summary>
internal static class McpServerIdentity
{
    private const string FallbackName = "appkit-mcp";

    public static void Apply(McpServerOptions options, AppKitMcpOptions settings)
    {
        var site = string.IsNullOrWhiteSpace(settings.SiteName) && string.IsNullOrWhiteSpace(settings.Issuer)
            ? FallbackName
            : AppKitMcpOAuthEndpoints.SiteName(settings).Trim();
        options.ServerInfo = new Implementation
        {
            Name = Slug(site),
            Title = site,
            Description = $"Content tools for {site}.",
            Version = options.ServerInfo?.Version ?? Version(),
        };
        options.ServerInstructions = $"Tools for the content of {site}.";
    }

    /// <summary>Lower-case ASCII letters and digits, with a hyphen for every run of anything else.</summary>
    internal static string Slug(string value)
    {
        var text = value.ToLowerInvariant()
            .Replace("æ", "ae", StringComparison.Ordinal)
            .Replace("ø", "o", StringComparison.Ordinal)
            .Normalize(System.Text.NormalizationForm.FormD);
        var slug = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))
            {
                slug.Append(c);
            }
            else if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark
                && slug.Length > 0 && slug[^1] != '-')
            {
                slug.Append('-');
            }
        }

        var result = slug.ToString().TrimEnd('-');
        return result.Length == 0 ? FallbackName : result;
    }

    private static string Version() =>
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0";
}
