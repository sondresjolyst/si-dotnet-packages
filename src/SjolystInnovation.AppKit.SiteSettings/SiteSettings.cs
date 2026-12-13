using System.Net.Mail;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace SjolystInnovation.AppKit.SiteSettings;

/// <summary>
/// The company details in the app's single settings row. The row has the key 1. The app's own entity
/// implements this interface next to any settings of its own.
/// </summary>
public interface ICompanySettings
{
    /// <summary>The row key. Always 1.</summary>
    int Id { get; set; }

    /// <summary>
    /// The private address that the app's contact form sends enquiries to. An admin sets it in the
    /// settings, and it is required. It stays private: <c>GET company</c> never shows it, only
    /// <c>GET settings</c> behind the admin policy does. The package sends no email itself, so your contact
    /// form reads it from the row.
    /// </summary>
    string ContactRecipientEmail { get; set; }

    /// <summary>The company name shown on the site.</summary>
    string CompanyName { get; set; }

    /// <summary>The registered name. Blank until the company is registered. While blank, the public info uses the company name.</summary>
    string CompanyLegalName { get; set; }

    /// <summary>The Norwegian organization number. Blank until the company is registered.</summary>
    string OrgNumber { get; set; }

    /// <summary>Whether the business is VAT registered.</summary>
    bool VatRegistered { get; set; }

    /// <summary>The street address.</summary>
    string StreetAddress { get; set; }

    /// <summary>The Norwegian postal code. Optional.</summary>
    string PostalCode { get; set; }

    /// <summary>The place name that goes with the postal code.</summary>
    string AddressLocality { get; set; }

    /// <summary>The county. Optional.</summary>
    string AddressRegion { get; set; }

    /// <summary>
    /// The country as it is printed, for example <c>Norway</c>. Optional. While blank, the address has no country.
    /// A row type that does not declare this property keeps no country, and a write to it is dropped.
    /// </summary>
    string AddressCountry { get => ""; set { } }

    /// <summary>The public contact email address.</summary>
    string PublicEmail { get; set; }

    /// <summary>The public phone number. Optional. While blank, the public info has an empty phone.</summary>
    string PublicPhone { get; set; }
}

/// <summary>The site logo and icon, stored as base64 with the type read from the image itself.</summary>
public interface IBrandingSettings
{
    /// <summary>The logo image as base64, or null if there is none.</summary>
    string? LogoData { get; set; }
    /// <summary>The logo's content type, for example <c>image/png</c>.</summary>
    string? LogoContentType { get; set; }
    /// <summary>The icon image as base64, or null if there is none.</summary>
    string? IconData { get; set; }
    /// <summary>The icon's content type, for example <c>image/x-icon</c>.</summary>
    string? IconContentType { get; set; }
}

/// <summary>The options for <see cref="SiteSettingsExtensions.MapAppKitSiteSettings{TContext, TSettings}"/>.</summary>
public sealed class AppKitSiteSettingsOptions
{
    /// <summary>The authorization policy for reading the settings and changing settings and branding. Defaults to <c>Admin</c>.</summary>
    public string Policy { get; set; } = "Admin";

    /// <summary>
    /// A function that runs after a settings change is applied to the row and before it is saved, with the values
    /// the row held before. Use it to keep the app's own columns in step, such as the date VAT registration
    /// started. Throwing from it stops the save.
    /// </summary>
    public Func<SiteSettingsSaving, Task>? OnSaving { get; set; }

    /// <summary>
    /// A function that runs after the settings or the branding are saved. Use it to clear a cache of the row.
    /// </summary>
    public Func<SiteSettingsSaved, Task>? OnSaved { get; set; }
}

/// <summary>The part of the settings row that a save changed.</summary>
public enum SiteSettingsPart
{
    /// <summary>The company details, saved through <c>PUT settings</c>.</summary>
    Settings,

    /// <summary>The logo and icon, saved through <c>PUT branding</c>.</summary>
    Branding,
}

/// <summary>A settings change about to be saved.</summary>
/// <param name="Settings">The settings row with the change applied. Cast it to the app's own entity to set its other columns.</param>
/// <param name="Previous">The values the row held before the change. The defaults when the row did not exist yet.</param>
/// <param name="Http">The request that made the change.</param>
public sealed record SiteSettingsSaving(ICompanySettings Settings, SiteSettingsBody Previous, HttpContext Http);

/// <summary>A settings or branding change that is saved.</summary>
/// <param name="Settings">The saved settings row. Cast it to the app's own entity to read its other columns.</param>
/// <param name="Part">The part of the row that the save changed.</param>
/// <param name="Http">The request that made the change.</param>
public sealed record SiteSettingsSaved(ICompanySettings Settings, SiteSettingsPart Part, HttpContext Http);

/// <summary>The settings an admin reads and writes.</summary>
/// <param name="ContactRecipientEmail">The address the contact form sends its messages to.</param>
/// <param name="CompanyName">The company name shown on the site.</param>
/// <param name="CompanyLegalName">The registered name.</param>
/// <param name="OrgNumber">The Norwegian organization number.</param>
/// <param name="VatRegistered">Whether the business is VAT registered.</param>
/// <param name="StreetAddress">The street address.</param>
/// <param name="PostalCode">The Norwegian postal code.</param>
/// <param name="AddressLocality">The place name that goes with the postal code.</param>
/// <param name="AddressRegion">The county.</param>
/// <param name="PublicEmail">The public contact email address.</param>
/// <param name="PublicPhone">The public phone number.</param>
/// <param name="AddressCountry">The country as it is printed. Optional.</param>
public sealed record SiteSettingsBody(
    string? ContactRecipientEmail,
    string? CompanyName,
    string? CompanyLegalName,
    string? OrgNumber,
    bool VatRegistered,
    string? StreetAddress,
    string? PostalCode,
    string? AddressLocality,
    string? AddressRegion,
    string? PublicEmail,
    string? PublicPhone,
    string? AddressCountry = null);

/// <summary>
/// The public company info. <paramref name="Address"/> is the one-line form for display. The separate
/// parts are what structured data needs.
/// </summary>
/// <param name="Name">The company name shown on the site.</param>
/// <param name="LegalName">The registered name, or the company name while that is blank.</param>
/// <param name="OrgNumber">The Norwegian organization number. Blank until the company is registered.</param>
/// <param name="VatRegistered">Whether the business is VAT registered.</param>
/// <param name="Address">The address on one line, for display.</param>
/// <param name="StreetAddress">The street address.</param>
/// <param name="PostalCode">The Norwegian postal code.</param>
/// <param name="AddressLocality">The place name that goes with the postal code.</param>
/// <param name="AddressRegion">The county.</param>
/// <param name="Email">The public contact email address.</param>
/// <param name="Phone">The public phone number. Empty while none is set.</param>
/// <param name="AddressCountry">The country as it is printed. Empty while none is set.</param>
public sealed record CompanyInfo(
    string Name,
    string LegalName,
    string OrgNumber,
    bool VatRegistered,
    string Address,
    string StreetAddress,
    string PostalCode,
    string AddressLocality,
    string AddressRegion,
    string Email,
    string Phone,
    string AddressCountry = "");

/// <summary>Maps the site settings and branding endpoints.</summary>
public static class SiteSettingsExtensions
{
    /// <summary>
    /// Maps the settings endpoints under <paramref name="prefix"/>. <c>GET company</c> and <c>GET branding</c>
    /// are open to everyone. <c>GET</c> and <c>PUT settings</c> and <c>PUT branding</c> are behind
    /// <see cref="AppKitSiteSettingsOptions.Policy"/>. The settings live in the row of
    /// <typeparamref name="TSettings"/> with the key 1. Before the row exists, reads return the entity's
    /// defaults. The first write creates the row.
    /// </summary>
    public static RouteGroupBuilder MapAppKitSiteSettings<TContext, TSettings>(this IEndpointRouteBuilder endpoints,
        string prefix = "/api", Action<AppKitSiteSettingsOptions>? configure = null)
        where TContext : DbContext
        where TSettings : class, ICompanySettings, IBrandingSettings, new()
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = new AppKitSiteSettingsOptions();
        configure?.Invoke(options);

        var group = endpoints.MapGroup(prefix);
        group.MapGet("company", (Func<HttpContext, Task<IResult>>)SiteSettingsHandlers<TContext, TSettings>.CompanyAsync).AllowAnonymous();
        group.MapGet("settings", (Func<HttpContext, Task<IResult>>)SiteSettingsHandlers<TContext, TSettings>.GetAsync).RequireAuthorization(options.Policy);
        group.MapPut("settings", (SiteSettingsBody body, HttpContext http) => SiteSettingsHandlers<TContext, TSettings>.UpdateAsync(body, http, options)).RequireAuthorization(options.Policy);
        group.MapGet("branding", (Func<HttpContext, Task<IResult>>)BrandingHandlers<TContext, TSettings>.GetAsync).AllowAnonymous();
        group.MapPut("branding", (Func<HttpContext, Task<IResult>>)(http => BrandingHandlers<TContext, TSettings>.UpdateAsync(http, options))).RequireAuthorization(options.Policy).DisableAntiforgery();
        return group;
    }
}

// Services come from RequestServices, because the route handler analyzer cannot follow generic handler parameters.
internal static class SiteSettingsHandlers<TContext, TSettings>
    where TContext : DbContext
    where TSettings : class, ICompanySettings, IBrandingSettings, new()
{
    internal static async Task<TSettings?> FindAsync(HttpContext http) =>
        await http.RequestServices.GetRequiredService<TContext>().Set<TSettings>().FindAsync([1], http.RequestAborted);

    internal static async Task<(TContext Db, TSettings Settings)> FindOrAddAsync(HttpContext http)
    {
        var db = http.RequestServices.GetRequiredService<TContext>();
        var settings = await db.Set<TSettings>().FindAsync([1], http.RequestAborted);
        if (settings is null)
        {
            settings = new TSettings { Id = 1 };
            db.Set<TSettings>().Add(settings);
        }
        return (db, settings);
    }

    public static async Task<IResult> CompanyAsync(HttpContext http)
    {
        var s = await FindAsync(http) ?? new TSettings();
        return TypedResults.Ok(new CompanyInfo(
            s.CompanyName,
            string.IsNullOrWhiteSpace(s.CompanyLegalName) ? s.CompanyName : s.CompanyLegalName,
            s.OrgNumber,
            s.VatRegistered,
            PostalAddress.Format(s.StreetAddress, s.PostalCode, s.AddressLocality, s.AddressCountry),
            s.StreetAddress,
            s.PostalCode,
            s.AddressLocality,
            s.AddressRegion,
            s.PublicEmail,
            s.PublicPhone,
            s.AddressCountry));
    }

    public static async Task<IResult> GetAsync(HttpContext http) => TypedResults.Ok(ToBody(await FindAsync(http) ?? new TSettings()));

    public static async Task<IResult> UpdateAsync(SiteSettingsBody body, HttpContext http, AppKitSiteSettingsOptions options)
    {
        var problem = SiteSettingsValidation.Validate(body);
        if (problem.Errors.Count > 0)
            return problem.ToResult();

        var (db, s) = await FindOrAddAsync(http);
        var previous = ToBody(s);
        s.ContactRecipientEmail = body.ContactRecipientEmail!.Trim();
        s.CompanyName = body.CompanyName!.Trim();
        s.CompanyLegalName = (body.CompanyLegalName ?? "").Trim();
        s.OrgNumber = (body.OrgNumber ?? "").Trim();
        s.VatRegistered = body.VatRegistered;
        s.StreetAddress = body.StreetAddress!.Trim();
        s.PostalCode = (body.PostalCode ?? "").Trim();
        s.AddressLocality = (body.AddressLocality ?? "").Trim();
        s.AddressRegion = (body.AddressRegion ?? "").Trim();
        s.PublicEmail = body.PublicEmail!.Trim();
        s.PublicPhone = (body.PublicPhone ?? "").Trim();
        s.AddressCountry = (body.AddressCountry ?? "").Trim();
        if (options.OnSaving is { } onSaving)
            await onSaving(new SiteSettingsSaving(s, previous, http));
        await db.SaveChangesAsync(http.RequestAborted);
        if (options.OnSaved is { } onSaved)
            await onSaved(new SiteSettingsSaved(s, SiteSettingsPart.Settings, http));
        return TypedResults.Ok(ToBody(s));
    }

    private static SiteSettingsBody ToBody(TSettings s) => new(
        s.ContactRecipientEmail, s.CompanyName, s.CompanyLegalName, s.OrgNumber, s.VatRegistered,
        s.StreetAddress, s.PostalCode, s.AddressLocality, s.AddressRegion, s.PublicEmail, s.PublicPhone, s.AddressCountry);
}

/// <summary>
/// The stable codes for the field errors of <c>PUT settings</c>, <c>PUT branding</c>, and saving a legal page.
/// The validation problem holds them in its <c>codes</c> extension, keyed by field like <c>errors</c>, for
/// example <c>{"codes": {"OrgNumber": ["invalidOrgNumber"]}}</c>. A client shows its own text for a code it
/// knows and the English message from <c>errors</c> for one it does not.
/// </summary>
public static class SiteSettingsErrorCodes
{
    /// <summary>The field is blank and must have a value.</summary>
    public const string Required = "required";

    /// <summary>The text is longer than its limit. The <c>limits</c> extension holds the limit for the field.</summary>
    public const string TooLong = "tooLong";

    /// <summary>The value is not a plain email address of at most 200 characters.</summary>
    public const string InvalidEmail = "invalidEmail";

    /// <summary>The organisation number is blank while the business is VAT registered.</summary>
    public const string OrgNumberRequiredForVat = "orgNumberRequiredForVat";

    /// <summary>The organisation number is not nine digits with a correct check digit.</summary>
    public const string InvalidOrgNumber = "invalidOrgNumber";

    /// <summary>The postal code is not four digits.</summary>
    public const string InvalidPostalCode = "invalidPostalCode";

    /// <summary>The place name is blank while a postal code is given.</summary>
    public const string PlaceRequired = "placeRequired";

    /// <summary>
    /// The branding file is not a PNG, JPEG, WebP, GIF or ICO image, judged by its bytes. An empty file is
    /// not an image either.
    /// </summary>
    public const string InvalidImage = "invalidImage";

    /// <summary>The branding file is larger than 2 MB.</summary>
    public const string ImageTooLarge = "imageTooLarge";

    /// <summary>The branding was not sent as a form. The error is keyed by <c>Logo</c>.</summary>
    public const string NotAForm = "notAForm";
}

/// <summary>The field errors of one request, with a code for each and the limit for each <c>tooLong</c>.</summary>
internal sealed record SiteSettingsProblem(
    Dictionary<string, string[]> Errors,
    Dictionary<string, string[]> Codes,
    Dictionary<string, int> Limits)
{
    public SiteSettingsProblem() : this([], [], [])
    {
    }

    /// <summary>Gives the field its one error, with the limit when the code is <c>tooLong</c>.</summary>
    public void Set(string field, string code, string message, int? limit = null)
    {
        Errors[field] = [message];
        Codes[field] = [code];
        if (limit is { } max)
            Limits[field] = max;
    }

    /// <summary>A validation problem with the English messages in <c>errors</c> and the <c>codes</c> and <c>limits</c> extensions.</summary>
    public ValidationProblem ToResult() =>
        TypedResults.ValidationProblem(Errors, extensions: new Dictionary<string, object?>
        {
            ["codes"] = Codes,
            ["limits"] = Limits,
        });
}

internal static class SiteSettingsValidation
{
    private sealed record Rule(string Code, string Message, int? Limit = null);

    private static readonly Rule Required = new(SiteSettingsErrorCodes.Required, "Required.");
    private static readonly Rule InvalidEmail = new(SiteSettingsErrorCodes.InvalidEmail, "Not a valid email address.");
    private static Rule TooLong(int max) => new(SiteSettingsErrorCodes.TooLong, $"At most {max} characters.", max);

    public static SiteSettingsProblem Validate(SiteSettingsBody body)
    {
        var problem = new SiteSettingsProblem();
        void Check(string field, bool ok, Rule rule)
        {
            if (!ok && !problem.Errors.ContainsKey(field))
                problem.Set(field, rule.Code, rule.Message, rule.Limit);
        }
        static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);
        static bool Fits(string? value, int max) => (value?.Trim().Length ?? 0) <= max;

        Check("ContactRecipientEmail", !Blank(body.ContactRecipientEmail), Required);
        Check("ContactRecipientEmail", IsEmail(body.ContactRecipientEmail) && Fits(body.ContactRecipientEmail, 200), InvalidEmail);
        Check("CompanyName", !Blank(body.CompanyName), Required);
        Check("CompanyName", Fits(body.CompanyName, 100), TooLong(100));
        Check("CompanyLegalName", Fits(body.CompanyLegalName, 200), TooLong(200));
        Check("OrgNumber", !body.VatRegistered || !Blank(body.OrgNumber), new(SiteSettingsErrorCodes.OrgNumberRequiredForVat, "An organisation number is required when the business is VAT registered."));
        Check("OrgNumber", Blank(body.OrgNumber) || NorwegianOrgNumber.IsValid(body.OrgNumber!), new(SiteSettingsErrorCodes.InvalidOrgNumber, "Not a valid organisation number. It has nine digits and ends in a check digit."));
        Check("StreetAddress", !Blank(body.StreetAddress), Required);
        Check("StreetAddress", Fits(body.StreetAddress, 200), TooLong(200));
        Check("PostalCode", Blank(body.PostalCode) || PostalAddress.IsPostalCode(body.PostalCode!), new(SiteSettingsErrorCodes.InvalidPostalCode, "A Norwegian postal code is four digits."));
        Check("AddressLocality", Blank(body.PostalCode) || !Blank(body.AddressLocality), new(SiteSettingsErrorCodes.PlaceRequired, "A postal code needs the place name that goes with it."));
        Check("AddressLocality", Fits(body.AddressLocality, 100), TooLong(100));
        Check("AddressRegion", Fits(body.AddressRegion, 100), TooLong(100));
        Check("AddressCountry", Fits(body.AddressCountry, 100), TooLong(100));
        Check("PublicEmail", !Blank(body.PublicEmail), Required);
        Check("PublicEmail", IsEmail(body.PublicEmail) && Fits(body.PublicEmail, 200), InvalidEmail);
        Check("PublicPhone", Fits(body.PublicPhone, 40), TooLong(40));
        return problem;
    }

    private static bool IsEmail(string? value) =>
        !string.IsNullOrWhiteSpace(value) && MailAddress.TryCreate(value.Trim(), out var address) && address.Address == value.Trim();
}

/// <summary>Validates the Norwegian organization number: nine digits, the last of which is a modulus 11 check digit.</summary>
public static class NorwegianOrgNumber
{
    private static readonly int[] Weights = [3, 2, 7, 6, 5, 4, 3, 2];

    /// <summary>Checks whether the number is nine digits with a correct check digit. Spaces are allowed, for example <c>923 202 374</c>.</summary>
    public static bool IsValid(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var digits = value.Replace(" ", "", StringComparison.Ordinal);
        if (digits.Length != 9 || !digits.All(char.IsAsciiDigit))
            return false;
        var sum = 0;
        for (var i = 0; i < 8; i++)
            sum += (digits[i] - '0') * Weights[i];
        // A remainder of 1 gives the check digit 10, which no valid number can have.
        var check = 11 - sum % 11;
        if (check == 11)
            check = 0;
        return check == digits[8] - '0';
    }
}

/// <summary>Helpers for Norwegian postal addresses, kept as parts. The one-line form is derived, so it cannot disagree with them.</summary>
public static class PostalAddress
{
    /// <summary>Joins the parts into one line, for example <c>Mårvegen 21a, 4347 Lye</c>, and skips blank parts.</summary>
    public static string Format(string? streetAddress, string? postalCode, string? addressLocality) =>
        Format(streetAddress, postalCode, addressLocality, null);

    /// <summary>
    /// Joins the parts into one line with the country last, for example <c>Mårvegen 21a, 4347 Lye, Norway</c>,
    /// and skips blank parts.
    /// </summary>
    public static string Format(string? streetAddress, string? postalCode, string? addressLocality, string? addressCountry)
    {
        var place = string.Join(' ', new[] { postalCode, addressLocality }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
        return string.Join(", ", new[] { streetAddress, place, addressCountry }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
    }

    /// <summary>Checks whether the value is a Norwegian postal code of four digits.</summary>
    public static bool IsPostalCode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var code = value.Trim();
        return code.Length == 4 && code.All(char.IsAsciiDigit);
    }
}
