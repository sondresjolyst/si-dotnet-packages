using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>
/// The text on the sign-in and consent pages in Norwegian or English, from <see cref="AppKitMcpOptions.Language"/> or
/// else Accept-Language. A key in
/// <see cref="AppKitMcpOptions.TextOverrides"/> replaces a text in both languages, and <c>no.</c> or <c>en.</c>
/// before the key replaces it in one language only.
/// </summary>
internal sealed partial class McpTexts
{
    public const string LoginTitle = nameof(LoginTitle);
    public const string LoginIntro = nameof(LoginIntro);
    public const string LoginEmail = nameof(LoginEmail);
    public const string LoginPassword = nameof(LoginPassword);
    public const string LoginButton = nameof(LoginButton);
    public const string LoginError = nameof(LoginError);
    public const string LoginLocked = nameof(LoginLocked);
    public const string LoginLockedOneMinute = nameof(LoginLockedOneMinute);
    public const string ExternalButton = nameof(ExternalButton);
    public const string ExternalFailed = nameof(ExternalFailed);
    public const string NotAllowedTitle = nameof(NotAllowedTitle);
    public const string NotAllowed = nameof(NotAllowed);
    public const string TwoFactorNotSupported = nameof(TwoFactorNotSupported);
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
        [LoginTitle] = "Logg inn på {site}",
        [LoginIntro] = "Bruk admin-kontoen din.",
        [LoginEmail] = "E-post",
        [LoginPassword] = "Passord",
        [LoginButton] = "Logg inn",
        [LoginError] = "E-posten eller passordet er feil. Prøv igjen.",
        [LoginLocked] = "Du har skrevet feil passord for mange ganger. Kontoen er låst i {minutes} minutter.",
        [LoginLockedOneMinute] = "Du har skrevet feil passord for mange ganger. Kontoen er låst i 1 minutt.",
        [ExternalButton] = "Logg inn med {provider}",
        [ExternalFailed] = "Innloggingen med {provider} ble avbrutt eller virket ikke. Prøv igjen.",
        [NotAllowedTitle] = "Ingen tilgang",
        [NotAllowed] = "Kontoen din kan ikke koble apper til {site}. Logg inn med en annen konto.",
        [TwoFactorNotSupported] = "Kontoen din bruker totrinnsinnlogging. Den kan ikke koble apper til {site}.",
        [ConsentTitle] = "{client} vil koble seg til {site}",
        [ConsentBody] = "{client} kan lese innholdet, lage utkast og endre dem. Den kan ikke publisere eller slette noe. Det gjør du selv i admin.",
        [ConsentBodyReadOnly] = "{client} kan lese innholdet. Den kan ikke endre, publisere eller slette noe.",
        [ConsentRedirect] = "Etterpå kommer du tilbake til {host}.",
        [ConsentAllow] = "Gi tilgang",
        [ConsentCancel] = "Avbryt",
        [BadRequestTitle] = "Lenken virker ikke",
        [BadRequest] = "Gå tilbake til appen, og koble til på nytt.",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> s_english = new Dictionary<string, string>
    {
        [LoginTitle] = "Sign in to {site}",
        [LoginIntro] = "Use your admin account.",
        [LoginEmail] = "Email",
        [LoginPassword] = "Password",
        [LoginButton] = "Sign in",
        [LoginError] = "The email or password is wrong. Try again.",
        [LoginLocked] = "You entered the wrong password too many times. The account is locked for {minutes} minutes.",
        [LoginLockedOneMinute] = "You entered the wrong password too many times. The account is locked for 1 minute.",
        [ExternalButton] = "Sign in with {provider}",
        [ExternalFailed] = "Sign-in with {provider} was cancelled or did not work. Try again.",
        [NotAllowedTitle] = "No access",
        [NotAllowed] = "Your account cannot connect apps to {site}. Sign in with another account.",
        [TwoFactorNotSupported] = "Your account uses two-step sign-in. It cannot connect apps to {site}.",
        [ConsentTitle] = "{client} wants to connect to {site}",
        [ConsentBody] = "{client} can read the content, create drafts and change them. It cannot publish or delete anything. You do that yourself in admin.",
        [ConsentBodyReadOnly] = "{client} can read the content. It cannot change, publish or delete anything.",
        [ConsentRedirect] = "Afterwards you return to {host}.",
        [ConsentAllow] = "Allow",
        [ConsentCancel] = "Cancel",
        [BadRequestTitle] = "This link does not work",
        [BadRequest] = "Go back to the app and connect again.",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Every text key, for the README and for tests.</summary>
    public static IReadOnlyCollection<string> Keys => s_english.Keys;

    private readonly FrozenDictionary<string, string> _texts;
    private readonly IDictionary<string, string>? _overrides;
    private readonly (string Name, string Value)[] _values;
    private readonly long _lockoutMinutes;

    private McpTexts(string language, IDictionary<string, string>? overrides, (string Name, string Value)[] values, long lockoutMinutes)
    {
        Language = language;
        _texts = language == "no" ? s_norwegian : s_english;
        _overrides = overrides;
        _values = values;
        _lockoutMinutes = lockoutMinutes;
    }

    /// <summary>The lockout text, in the singular when the lockout is one minute.</summary>
    public string Locked => this[_lockoutMinutes == 1 ? LoginLockedOneMinute : LoginLocked];

    /// <summary><c>no</c> or <c>en</c>, also used as the page's lang attribute.</summary>
    public string Language { get; }

    /// <summary>The text <paramref name="key"/> with <c>{site}</c> and <c>{minutes}</c> filled in.</summary>
    public string this[string key] => Fill(key);

    /// <summary>
    /// The text <paramref name="key"/> with each <c>{name}</c> replaced by its value from <paramref name="values"/>,
    /// or else <c>{site}</c> and <c>{minutes}</c>. It runs in one pass, so a value that itself contains a
    /// placeholder stays as it is.
    /// </summary>
    public string Fill(string key, params (string Name, string Value)[] values) =>
        Placeholder().Replace(Raw(key), m =>
        {
            foreach (var (name, value) in values.Concat(_values))
            {
                if (string.Equals(name, m.Groups[1].Value, StringComparison.Ordinal))
                {
                    return value;
                }
            }

            return m.Value;
        });

    private string Raw(string key) =>
        _overrides is not null && (_overrides.TryGetValue(Language + "." + key, out var text) || _overrides.TryGetValue(key, out text))
            ? text
            : _texts[key];

    /// <summary>
    /// The texts in <see cref="AppKitMcpOptions.Language"/>, or the request's language when it is null. <c>{site}</c>
    /// is <paramref name="siteName"/> and <c>{minutes}</c> is Identity's lockout time rounded up to whole minutes, at
    /// least 1, so a short lockout never reads as 0 minutes.
    /// </summary>
    public static McpTexts For(HttpContext http, AppKitMcpOptions options, string siteName, TimeSpan lockout)
    {
        var minutes = Math.Max(1, (long)Math.Ceiling(lockout.TotalMinutes));
        return new(options.Language ?? PickLanguage(http.Request), options.TextOverrides,
            [("site", siteName), ("minutes", minutes.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            minutes);
    }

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
