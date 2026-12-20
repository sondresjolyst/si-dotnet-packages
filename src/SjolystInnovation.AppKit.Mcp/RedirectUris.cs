using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>
/// Compares redirect URIs. Two URIs match when they are equal as strings, or when both are loopback http URIs
/// that differ only in the port, as RFC 8252 section 7.3 asks for native apps. A loopback http URI starts with
/// <c>http://localhost</c>, <c>http://127.0.0.1</c> or <c>http://[::1]</c>, written exactly so, followed by an
/// optional port and then a path, a query or the end. Everything after the port must be equal. Other addresses
/// in 127.0.0.0/8, https URIs and every other URI must be equal as strings.
/// </summary>
internal static class McpRedirectUris
{
    private const string HttpPrefix = "http://";
    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    /// <summary>Whether <paramref name="requested"/> matches <paramref name="allowed"/>.</summary>
    public static bool Matches(string requested, string allowed)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(allowed);
        if (string.Equals(requested, allowed, StringComparison.Ordinal))
        {
            return true;
        }

        return TrySplitLoopback(requested, out var requestedHost, out var requestedRest)
            && TrySplitLoopback(allowed, out var allowedHost, out var allowedRest)
            && string.Equals(requestedHost, allowedHost, StringComparison.Ordinal)
            && string.Equals(requestedRest, allowedRest, StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="requested"/> matches one of <paramref name="allowed"/>.</summary>
    public static bool MatchesAny(string requested, IEnumerable<string> allowed) =>
        allowed.Any(uri => Matches(requested, uri));

    /// <summary>
    /// Splits a loopback http URI into its host and what follows the port. Returns false for any other URI,
    /// including one with user info, a fragment or a port outside 1 to 65535.
    /// </summary>
    internal static bool TrySplitLoopback(string uri, out string host, out string rest)
    {
        host = "";
        rest = "";
        if (!uri.StartsWith(HttpPrefix, StringComparison.Ordinal) || uri.Contains('#', StringComparison.Ordinal))
        {
            return false;
        }

        var afterScheme = uri.AsSpan(HttpPrefix.Length);
        var end = afterScheme.IndexOfAny('/', '?');
        var authority = end < 0 ? afterScheme : afterScheme[..end];
        foreach (var candidate in LoopbackHosts)
        {
            if (!authority.StartsWith(candidate, StringComparison.Ordinal))
            {
                continue;
            }

            var port = authority[candidate.Length..];
            if (port.Length > 0 && !IsPort(port))
            {
                return false;
            }

            if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsLoopback)
            {
                return false;
            }

            host = candidate;
            rest = end < 0 ? "" : afterScheme[end..].ToString();
            return true;
        }

        return false;
    }

    /// <summary>A colon and 1 to 5 digits for a port from 1 to 65535.</summary>
    private static bool IsPort(ReadOnlySpan<char> value) =>
        value.Length is >= 2 and <= 6
        && value[0] == ':'
        && !value[1..].ContainsAnyExceptInRange('0', '9')
        && int.Parse(value[1..], System.Globalization.CultureInfo.InvariantCulture) is >= 1 and <= 65535;
}

/// <summary>
/// Replaces OpenIddict's redirect_uri check at the authorization endpoint. It accepts what OpenIddict's own check
/// accepts, and also a loopback http redirect_uri that matches a registered one except for the port, per
/// <see cref="McpRedirectUris"/>. Every client is stored as a web application, so OpenIddict's own check compares
/// strings only. The token endpoint keeps OpenIddict's check, which requires the redirect_uri of the authorization
/// request exactly, port included.
/// </summary>
internal sealed partial class McpValidateClientRedirectUri(IOpenIddictApplicationManager applications)
    : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateAuthorizationRequestContext>()
            .AddFilter<OpenIddictServerHandlerFilters.RequireDegradedModeDisabled>()
            .UseScopedHandler<McpValidateClientRedirectUri>()
            .SetOrder(OpenIddictServerHandlers.Authentication.ValidateClientRedirectUri.Descriptor.Order)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var application = await applications.FindByClientIdAsync(context.ClientId!, context.CancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The client application could not be found.");

        if (string.IsNullOrEmpty(context.RedirectUri))
        {
            // As OpenIddict does: without a redirect_uri, the client must have exactly one.
            var uris = await applications.GetRedirectUrisAsync(application, context.CancellationToken).ConfigureAwait(false);
            if (uris.Length != 1)
            {
                context.Reject(error: Errors.InvalidRequest, description: "The mandatory 'redirect_uri' parameter is missing.");
                return;
            }

            context.SetRedirectUri(uris[0]);
            return;
        }

        if (await applications.ValidateRedirectUriAsync(application, context.RedirectUri, context.CancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (McpRedirectUris.TrySplitLoopback(context.RedirectUri, out _, out _))
        {
            var registered = await applications.GetRedirectUrisAsync(application, context.CancellationToken).ConfigureAwait(false);
            if (McpRedirectUris.MatchesAny(context.RedirectUri, registered))
            {
                return;
            }
        }

        LogRefused(context.Logger);
        context.Reject(
            error: Errors.InvalidRequest,
            description: "The specified 'redirect_uri' is not valid for this client application.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The redirect_uri of an MCP authorization request is not registered for the client")]
    private static partial void LogRefused(ILogger logger);
}
