namespace SjolystInnovation.AppKit.Mcp;

/// <summary>Settings for the OAuth server and the MCP endpoint.</summary>
public sealed class AppKitMcpOptions
{
    /// <summary>The public base URL of the authorization server.</summary>
    public string Issuer { get; set; } = "";

    /// <summary>The public URL of the MCP endpoint.</summary>
    public string ResourceUrl { get; set; } = "";

    /// <summary>The role a user needs to sign in through the server.</summary>
    public string RequiredRole { get; set; } = "";

    /// <summary>Hosts of client metadata documents that may identify a client. Empty by default.</summary>
    public IList<string> AllowedClientHosts { get; } = [];

    /// <summary>Redirect URIs that may receive a code. Empty by default.</summary>
    public IList<string> AllowedRedirectUris { get; } = [];

    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromHours(1);

    public TimeSpan RefreshTokenLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>A base64 PFX. Required outside development.</summary>
    public string? SigningCertificate { get; set; }

    /// <summary>A base64 PFX. Required outside development.</summary>
    public string? EncryptionCertificate { get; set; }

    public string LoginPath { get; set; } = "/oauth/login";

    public string ConsentPath { get; set; } = "/oauth/consent";

    /// <summary>Replaces the text on the sign-in and consent pages.</summary>
    public IDictionary<string, string>? TextOverrides { get; set; }

    /// <summary>Returns the problems with the options, or an empty list when they are valid.</summary>
    public static IReadOnlyList<string> Validate(AppKitMcpOptions o, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(o);
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(o.Issuer))
        {
            problems.Add("Issuer is required.");
        }

        if (string.IsNullOrWhiteSpace(o.RequiredRole))
        {
            problems.Add("RequiredRole is required.");
        }

        if (!isDevelopment && !IsHttps(o.ResourceUrl))
        {
            problems.Add("ResourceUrl must be an https URL.");
        }

        if (!isDevelopment)
        {
            if (string.IsNullOrWhiteSpace(o.SigningCertificate))
            {
                problems.Add("SigningCertificate is required.");
            }

            if (string.IsNullOrWhiteSpace(o.EncryptionCertificate))
            {
                problems.Add("EncryptionCertificate is required.");
            }
        }

        foreach (var uri in o.AllowedRedirectUris)
        {
            if (!IsHttps(uri) && !IsLoopback(uri))
            {
                problems.Add($"Redirect URI {uri} must be https or loopback.");
            }
        }

        return problems;
    }

    private static bool IsHttps(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

    private static bool IsLoopback(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u)
        && u.Scheme == Uri.UriSchemeHttp
        && u.IsLoopback;
}
