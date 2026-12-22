using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SjolystInnovation.AppKit.Auth;

namespace SjolystInnovation.AppKit.Mcp;

public static partial class AppKitMcpOAuthEndpoints
{
    private const string ExternalStateCookie = ".AppKitMcp.External";

    /// <summary>How long a started external sign-in may take before its callback is refused.</summary>
    internal static readonly TimeSpan ExternalStateLifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Sends the user to the provider with a fresh state and an S256 challenge. The state, the verifier, the redirect
    /// URI and the return URL wait in a protected cookie for the callback.
    /// </summary>
    private static IResult ExternalStart(string provider, HttpContext http, IOptions<AppKitMcpOptions> options, McpExternalStateProtector protector)
    {
        var settings = options.Value;
        if (FindAuthorizeUrl(http, settings, provider) is not { } authorizeUrl)
        {
            return Results.NotFound();
        }

        var returnUrl = Single(http.Request.Query[ReturnUrlField]);
        if (!IsAuthorizeReturnUrl(http.Request.PathBase, returnUrl))
        {
            return McpPages.BadRequest(Texts(http, settings), SiteName(settings));
        }

        var state = Base64UrlTextEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64UrlTextEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64UrlTextEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var redirectUri = new Uri(settings.Issuer, UriKind.Absolute).GetLeftPart(UriPartial.Authority)
            + http.Request.PathBase + ExternalPath + "/" + authorizeUrl.Provider + "/callback";
        var expires = Now(http) + ExternalStateLifetime;

        http.Response.Cookies.Append(ExternalStateCookie,
            protector.Protect(new McpExternalState(authorizeUrl.Provider, state, verifier, redirectUri, returnUrl!, expires)),
            StateCookieOptions(http));
        return Results.Redirect(authorizeUrl.Build(new ExternalAuthorizeRequest(redirectUri, state, challenge)).AbsoluteUri);
    }

    /// <summary>
    /// Checks the state against the cookie, which it removes, and signs in through the provider. A wrong, missing or
    /// expired state gets the bad request page, and the provider sees no code.
    /// </summary>
    private static async Task<IResult> ExternalCallbackAsync(
        string provider, HttpContext http, IOptions<AppKitMcpOptions> options, IAntiforgery antiforgery,
        McpExternalStateProtector protector, IMcpInteraction interaction)
    {
        var settings = options.Value;
        if (FindAuthorizeUrl(http, settings, provider) is not { } authorizeUrl)
        {
            return Results.NotFound();
        }

        var texts = Texts(http, settings);
        var site = SiteName(settings);
        var stored = protector.Unprotect(http.Request.Cookies[ExternalStateCookie]);
        if (http.Request.Cookies.ContainsKey(ExternalStateCookie))
        {
            // A state works once, whatever happens next.
            http.Response.Cookies.Delete(ExternalStateCookie, StateCookieOptions(http));
        }

        var query = http.Request.Query;
        if (stored is null
            || !string.Equals(stored.Provider, authorizeUrl.Provider, StringComparison.OrdinalIgnoreCase)
            || stored.Expires <= Now(http)
            || !SameState(stored.State, Single(query["state"]))
            || !IsAuthorizeReturnUrl(http.Request.PathBase, stored.ReturnUrl))
        {
            return McpPages.BadRequest(texts, site);
        }

        var failed = texts.Fill(McpTexts.ExternalFailed, ("provider", authorizeUrl.DisplayName));
        var code = Single(query["code"]);
        if (query.ContainsKey("error") || string.IsNullOrEmpty(code))
        {
            return LoginPageWith(http, settings, antiforgery, texts, stored.ReturnUrl, failed);
        }

        var outcome = await interaction.ExternalSignInAsync(http, authorizeUrl.Provider,
            new ExternalSignInRequest(code, stored.Verifier, stored.RedirectUri)).ConfigureAwait(false);
        return outcome switch
        {
            McpExternalOutcome.SignedIn => Results.Redirect(stored.ReturnUrl),
            McpExternalOutcome.NotAllowed => McpPages.NotAllowed(texts, site),
            _ => LoginPageWith(http, settings, antiforgery, texts, stored.ReturnUrl, failed),
        };
    }

    /// <summary>The login page for <paramref name="returnUrl"/>, with the provider links and, when on, the password form.</summary>
    private static McpPageResult LoginPageWith(
        HttpContext http, AppKitMcpOptions settings, IAntiforgery antiforgery, McpTexts texts, string returnUrl,
        string? error = null, string? email = null) =>
        McpPages.Login(texts, SiteName(settings), http.Request.PathBase + settings.LoginPath, returnUrl,
            ProviderLinks(http, settings, texts, returnUrl),
            settings.PasswordSignIn ? antiforgery.GetAndStoreTokens(http) : null, email, error);

    /// <summary>One link per provider in <see cref="AppKitMcpOptions.ExternalProviders"/>, in that order.</summary>
    private static List<McpProviderLink> ProviderLinks(HttpContext http, AppKitMcpOptions settings, McpTexts texts, string returnUrl) =>
    [
        .. settings.ExternalProviders
            .Select(name => FindAuthorizeUrl(http, settings, name))
            .OfType<IAppKitExternalAuthorizeUrl>()
            .Select(p => new McpProviderLink(
                http.Request.PathBase + ExternalPath + "/" + p.Provider + QueryString.Create(ReturnUrlField, returnUrl),
                texts.Fill(McpTexts.ExternalButton, ("provider", p.DisplayName)))),
    ];

    /// <summary>The authorize URL builder of <paramref name="provider"/>, or null when the options do not name it.</summary>
    private static IAppKitExternalAuthorizeUrl? FindAuthorizeUrl(HttpContext http, AppKitMcpOptions settings, string provider) =>
        settings.ExternalProviders.Contains(provider, StringComparer.OrdinalIgnoreCase)
            ? http.RequestServices.GetServices<IAppKitExternalAuthorizeUrl>()
                .FirstOrDefault(p => string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase))
            : null;

    private static bool SameState(string expected, string? actual) =>
        actual is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private static DateTimeOffset Now(HttpContext http) =>
        (http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

    /// <summary>The state cookie follows the flow cookie: Secure outside development, as the request in development.</summary>
    private static CookieOptions StateCookieOptions(HttpContext http) => new()
    {
        Path = http.Request.PathBase + ExternalPath,
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = !http.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment() || http.Request.IsHttps,
        IsEssential = true,
    };
}

/// <summary>A sign-in link on the login page.</summary>
internal sealed record McpProviderLink(string Href, string Text);

/// <summary>The result of an external sign-in at the callback.</summary>
internal enum McpExternalOutcome
{
    SignedIn,
    NotAllowed,
    Failed,
}

/// <summary>What the callback of an external sign-in needs from its start. It is kept in a protected cookie.</summary>
internal sealed record McpExternalState(
    string Provider, string State, string Verifier, string RedirectUri, string ReturnUrl, DateTimeOffset Expires);

/// <summary>Protects <see cref="McpExternalState"/> for its cookie with Data Protection.</summary>
internal sealed class McpExternalStateProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("SjolystInnovation.AppKit.Mcp.ExternalState");

    public string Protect(McpExternalState state) => _protector.Protect(JsonSerializer.Serialize(state));

    /// <summary>The state in <paramref name="value"/>, or null when it is missing, changed or unreadable.</summary>
    public McpExternalState? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<McpExternalState>(_protector.Unprotect(value));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// Fails when the endpoints are mapped if a provider in <see cref="AppKitMcpOptions.ExternalProviders"/> lacks an
/// <see cref="IAppKitExternalSignIn{TUser}"/> or an <see cref="IAppKitExternalAuthorizeUrl"/>. Sign-in providers may be
/// scoped, so they are read in a scope.
/// </summary>
internal sealed class McpExternalProviderCheck<TUser> : IMcpStartupWork
    where TUser : IdentityUser
{
    public McpExternalProviderCheck(IOptions<AppKitMcpOptions> options, IServiceScopeFactory scopes)
    {
        var names = options.Value.ExternalProviders;
        if (names.Count == 0)
        {
            return;
        }

        using var scope = scopes.CreateScope();
        var signIns = scope.ServiceProvider.GetServices<IAppKitExternalSignIn<TUser>>().Select(p => p.Provider).ToList();
        var authorizeUrls = scope.ServiceProvider.GetServices<IAppKitExternalAuthorizeUrl>().Select(p => p.Provider).ToList();
        foreach (var name in names)
        {
            if (!signIns.Contains(name, StringComparer.OrdinalIgnoreCase) || !authorizeUrls.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"ExternalProviders names '{name}', which needs both an IAppKitExternalSignIn<{typeof(TUser).Name}> and an IAppKitExternalAuthorizeUrl registered for it.");
            }
        }
    }
}
