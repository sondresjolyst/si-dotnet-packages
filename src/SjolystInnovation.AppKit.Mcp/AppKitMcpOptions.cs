using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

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

    /// <summary>
    /// How long after the last successful metadata check a stored client may still get tokens while its metadata
    /// document cannot be loaded. After that the token endpoint answers temporarily_unavailable.
    /// </summary>
    public TimeSpan StoredClientGrace { get; set; } = TimeSpan.FromHours(24);

    /// <summary>A base64 PFX with an RSA private key and no password. Required outside development.</summary>
    public string? SigningCertificate { get; set; }

    /// <summary>A base64 PFX with an RSA private key and no password. Required outside development.</summary>
    public string? EncryptionCertificate { get; set; }

    /// <summary>The name of the site, shown on the login and consent pages. Defaults to the issuer's host.</summary>
    public string? SiteName { get; set; }

    /// <summary>The path of the login page. Defaults to <c>/oauth/login</c>.</summary>
    public string LoginPath { get; set; } = "/oauth/login";

    /// <summary>
    /// The path of the consent page. Defaults to <c>/oauth/consent</c>. It must be under <c>/oauth/</c>, the only
    /// path the flow cookie is sent to.
    /// </summary>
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
        else if (!Uri.TryCreate(o.Issuer, UriKind.Absolute, out var issuer)
            || issuer.Scheme is not ("https" or "http")
            || issuer.Query.Length > 0
            || issuer.Fragment.Length > 0
            || o.Issuer.Contains('#', StringComparison.Ordinal))
        {
            problems.Add("Issuer must be an absolute URL without a query or fragment.");
        }
        else if (!isDevelopment && issuer.Scheme != Uri.UriSchemeHttps)
        {
            problems.Add("Issuer must be an https URL.");
        }

        if (string.IsNullOrWhiteSpace(o.RequiredRole))
        {
            problems.Add("RequiredRole is required.");
        }

        if (!Uri.TryCreate(o.ResourceUrl, UriKind.Absolute, out var resource)
            || resource.Scheme is not ("https" or "http")
            || o.ResourceUrl.Contains('#', StringComparison.Ordinal)
            || !string.Equals(resource.AbsoluteUri, o.ResourceUrl, StringComparison.Ordinal))
        {
            // Clients send the resource exactly as the protected resource metadata names it, and the server
            // compares it as a string, so it must already be in the form Uri.AbsoluteUri gives.
            problems.Add("ResourceUrl must be an absolute URL in canonical form, such as https://api.example.com/mcp.");
        }
        else if (!isDevelopment && resource.Scheme != Uri.UriSchemeHttps)
        {
            problems.Add("ResourceUrl must be an https URL.");
        }

        if (!isDevelopment)
        {
            CheckCertificate(o.SigningCertificate, nameof(SigningCertificate), problems);
            CheckCertificate(o.EncryptionCertificate, nameof(EncryptionCertificate), problems);
        }

        if (!IsPagePath(o.LoginPath))
        {
            problems.Add("LoginPath must be a path such as /oauth/login, other than the authorize, token and consent paths.");
        }

        if (!IsPagePath(o.ConsentPath)
            || !o.ConsentPath.StartsWith(AppKitMcpOAuthEndpoints.FlowCookiePath + "/", StringComparison.Ordinal)
            || string.Equals(o.ConsentPath, o.LoginPath, StringComparison.Ordinal))
        {
            problems.Add("ConsentPath must be a path under /oauth/, such as /oauth/consent, other than the authorize, token and login paths.");
        }

        if (o.StoredClientGrace < TimeSpan.Zero)
        {
            problems.Add("StoredClientGrace must not be negative.");
        }

        foreach (var uri in o.AllowedRedirectUris)
        {
            if (!IsHttps(uri) && !IsLoopback(uri))
            {
                problems.Add($"Redirect URI {uri} must be https or loopback.");
            }

            // RFC 6749 section 3.1.2 forbids a fragment in a redirect URI.
            if (uri.Contains('#', StringComparison.Ordinal))
            {
                problems.Add($"Redirect URI {uri} must not have a fragment.");
            }
        }

        return problems;
    }

    /// <summary>Loads a base64 PFX with an RSA private key. Throws when the value is not one.</summary>
    internal static X509Certificate2 LoadCertificate(string base64)
    {
        var certificate = X509CertificateLoader.LoadPkcs12(
            Convert.FromBase64String(base64),
            password: null,
            OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
        using var rsa = certificate.GetRSAPrivateKey();
        if (rsa is null)
        {
            certificate.Dispose();
            throw new CryptographicException("The certificate has no RSA private key.");
        }

        return certificate;
    }

    private static void CheckCertificate(string? value, string name, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            problems.Add($"{name} is required.");
            return;
        }

        try
        {
            using var certificate = LoadCertificate(value);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            problems.Add($"{name} must be a base64 PFX with an RSA private key and no password.");
        }
    }

    private static bool IsPagePath(string? path) =>
        path is { Length: > 1 }
        && path[0] == '/'
        && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')
        && !path.Contains("//", StringComparison.Ordinal)
        && !path.EndsWith('/')
        && !path.Split('/').Any(segment => segment is "." or "..")
        && !string.Equals(path, AppKitMcpOAuthEndpoints.AuthorizePath, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(path, AppKitMcpOAuthEndpoints.TokenPath, StringComparison.OrdinalIgnoreCase);

    private static bool IsHttps(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

    private static bool IsLoopback(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u)
        && u.Scheme == Uri.UriSchemeHttp
        && u.IsLoopback;
}
