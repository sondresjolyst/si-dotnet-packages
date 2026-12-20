using Microsoft.EntityFrameworkCore;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>Adds the MCP authorization server's tables to a model.</summary>
public static class McpModelBuilderExtensions
{
    /// <summary>
    /// Adds OpenIddict's default entities with string keys: the tables OpenIddictApplications,
    /// OpenIddictAuthorizations, OpenIddictScopes and OpenIddictTokens.
    /// </summary>
    public static ModelBuilder UseAppKitMcp(this ModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseOpenIddict();
    }
}
