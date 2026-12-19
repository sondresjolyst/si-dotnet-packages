using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>
/// The text on the sign-in and consent pages in Norwegian or English, picked from Accept-Language. A key in
/// <see cref="AppKitMcpOptions.TextOverrides"/> replaces a text in both languages, and <c>no.</c> or <c>en.</c>
/// before the key replaces it in one language only.
/// </summary>
internal sealed partial class McpTexts
{
    public const string LoginTitle = nameof(LoginTitle);
    public const string LoginEmail = nameof(LoginEmail);
    public const string LoginPassword = nameof(LoginPassword);
    public const string LoginButton = nameof(LoginButton);
    public const string LoginError = nameof(LoginError);
    public const string LoginLocked = nameof(LoginLocked);
    public const string NotAllowedTitle = nameof(NotAllowedTitle);
    public const string NotAllowed = nameof(NotAllowed);
    public const string ConsentTitle = nameof(ConsentTitle);
    public const string ConsentBody = nameof(ConsentBody);
    public const string ConsentBodyReadOnly = nameof(ConsentBodyReadOnly);
    public const string ConsentRedirect = nameof(ConsentRedirect);
    public const string ConsentAllow = nameof(ConsentAllow);
    public const string ConsentCancel = nameof(ConsentCancel);
    public const string BadRequestTitle = nameof(BadRequestTitle);
    public const string BadRequest = nameof(BadRequest);

    private static readonly FrozenDictionary<string, string> s_norwegian = new Dictionary<string, string>
    {
        [LoginTitle] = "Logg inn for å koble til",
        [LoginEmail] = "E-post",
        [LoginPassword] = "Passord",
        [LoginButton] = "Logg inn",
        [LoginError] = "Feil e-post eller passord.",
        [LoginLocked] = "Kontoen er låst en stund etter for mange forsøk. Prøv igjen senere.",
        [NotAllowedTitle] = "Ingen tilgang",
        [NotAllowed] = "Denne kontoen har ikke tilgang til å koble til.",
        [ConsentTitle] = "{client} vil koble seg til {site}",
        [ConsentBody] = "Den får lese innholdet og lage og endre utkast. Den kan ikke publisere eller slette noe.",
        [ConsentBodyReadOnly] = "Den får lese innholdet. Den kan ikke endre, publisere eller slette noe.",
        [ConsentRedirect] = "Du sendes tilbake til {host}.",
        [ConsentAllow] = "Gi tilgang",
        [ConsentCancel] = "Avbryt",
        [BadRequestTitle] = "Lenken virker ikke",
        [BadRequest] = "Start tilkoblingen på nytt fra appen du vil koble til.",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> s_english = new Dictionary<string, string>
    {
        [LoginTitle] = "Sign in to connect",
        [LoginEmail] = "Email",
        [LoginPassword] = "Password",
        [LoginButton] = "Sign in",
        [LoginError] = "Wrong email or password.",
        [LoginLocked] = "The account is locked for a while after too many attempts. Try again later.",
        [NotAllowedTitle] = "No access",
        [NotAllowed] = "This account may not connect.",
        [ConsentTitle] = "{client} wants to connect to {site}",
        [ConsentBody] = "It can read the content and create and change drafts. It cannot publish or delete anything.",
        [ConsentBodyReadOnly] = "It can read the content. It cannot change, publish or delete anything.",
        [ConsentRedirect] = "You will be sent back to {host}.",
        [ConsentAllow] = "Allow",
        [ConsentCancel] = "Cancel",
        [BadRequestTitle] = "This link does not work",
        [BadRequest] = "Start connecting again from the app you want to connect.",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Every text key, for the README and for tests.</summary>
    public static IReadOnlyCollection<string> Keys => s_english.Keys;

    private readonly FrozenDictionary<string, string> _texts;
    private readonly IDictionary<string, string>? _overrides;

    private McpTexts(string language, IDictionary<string, string>? overrides)
    {
        Language = language;
        _texts = language == "no" ? s_norwegian : s_english;
        _overrides = overrides;
    }

    /// <summary><c>no</c> or <c>en</c>, also used as the page's lang attribute.</summary>
    public string Language { get; }

    public string this[string key] =>
        _overrides is not null && (_overrides.TryGetValue(Language + "." + key, out var text) || _overrides.TryGetValue(key, out text))
            ? text
            : _texts[key];

    /// <summary>
    /// The text <paramref name="key"/> with each <c>{name}</c> replaced by its value, in one pass, so a value
    /// that itself contains a placeholder stays as it is.
    /// </summary>
    public string Fill(string key, params (string Name, string Value)[] values) =>
        Placeholder().Replace(this[key], m =>
        {
            foreach (var (name, value) in values)
            {
                if (string.Equals(name, m.Groups[1].Value, StringComparison.Ordinal))
                {
                    return value;
                }
            }

            return m.Value;
        });

    public static McpTexts For(HttpContext http, AppKitMcpOptions options) =>
        new(PickLanguage(http.Request), options.TextOverrides);

    /// <summary>Norwegian when the language the browser prefers most is nb, nn or no, English otherwise.</summary>
    private static string PickLanguage(HttpRequest request)
    {
        var preferred = request.GetTypedHeaders().AcceptLanguage
            .Where(l => l.Quality is not 0)
            .OrderByDescending(l => l.Quality ?? 1)
            .Select(l => l.Value.Value)
            .FirstOrDefault();
        var primary = preferred?.Split('-', 2)[0];
        return primary is not null
            && (primary.Equals("nb", StringComparison.OrdinalIgnoreCase)
                || primary.Equals("nn", StringComparison.OrdinalIgnoreCase)
                || primary.Equals("no", StringComparison.OrdinalIgnoreCase))
            ? "no"
            : "en";
    }

    [GeneratedRegex(@"\{([a-z]+)\}")]
    private static partial Regex Placeholder();
}
