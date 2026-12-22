using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenIddict.Abstractions;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public sealed partial class LoginConsentTests
{
    private const string Norwegian = "nb-NO";
    private const string English = "en-US";

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenInput();

    /// <summary>The hidden fields of the page's form, decoded.</summary>
    private static List<KeyValuePair<string, string>> Hidden(string html) =>
        [.. HiddenInput().Matches(html).Select(m => new KeyValuePair<string, string>(
            WebUtility.HtmlDecode(m.Groups[1].Value), WebUtility.HtmlDecode(m.Groups[2].Value)))];

    private static string Token(string html) => Hidden(html).Single(f => f.Key == "__RequestVerificationToken").Value;

    private static Dictionary<string, string> Query(Uri location) =>
        QueryHelpers.ParseQuery(location.Query).ToDictionary(p => p.Key, p => p.Value.ToString());

    private static string NewAuthorizeUrl(string? scope = null)
    {
        var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);
        if (scope is not null)
        {
            parameters["scope"] = scope;
        }

        return TestHost.AuthorizeUrl(parameters);
    }

    private static string LoginUrl(string returnUrl) => QueryString.Create("ReturnUrl", returnUrl).Value is { } q ? "/oauth/login" + q : "";

    private static Task<HttpResponseMessage> PostFormAsync(HttpClient browser, string path, IEnumerable<KeyValuePair<string, string>> fields) =>
        browser.PostAsync(path, new FormUrlEncodedContent(fields));

    /// <summary>Opens the login page for <paramref name="authorizeUrl"/> and submits it. Returns the POST response.</summary>
    private static async Task<HttpResponseMessage> SubmitLoginAsync(
        HttpClient browser, string authorizeUrl, string email = TestHost.AdminEmail, string password = TestHost.Password)
    {
        var page = await browser.GetAsync(LoginUrl(authorizeUrl));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var fields = Hidden(await page.Content.ReadAsStringAsync());
        fields.Add(new("Email", email));
        fields.Add(new("Password", password));
        return await PostFormAsync(browser, "/oauth/login", fields);
    }

    /// <summary>Signs in, follows the redirects to the consent page and returns its HTML.</summary>
    private static async Task<string> OpenConsentAsync(HttpClient browser, string authorizeUrl)
    {
        var login = await SubmitLoginAsync(browser, authorizeUrl);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal(authorizeUrl, login.Headers.Location!.OriginalString);

        var authorize = await browser.GetAsync(authorizeUrl);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var consentUrl = authorize.Headers.Location!.OriginalString;
        Assert.StartsWith("/oauth/consent?", consentUrl, StringComparison.Ordinal);

        var consent = await browser.GetAsync(consentUrl);
        Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
        return await consent.Content.ReadAsStringAsync();
    }

    private static async Task<HttpResponseMessage> DecideAsync(HttpClient browser, string consentHtml, string decision)
    {
        var fields = Hidden(consentHtml);
        fields.Add(new("decision", decision));
        return await PostFormAsync(browser, "/oauth/consent", fields);
    }

    private static async Task<(TestHost Host, string UserId)> StartWithAdminAsync(Action<AppKitMcpOptions>? configure = null)
    {
        var host = await TestHost.StartAsync(configure);
        return (host, await host.CreateUserAsync(TestHost.AdminEmail, "Admin"));
    }

    private static async Task<McpTestUser> UserAsync(TestHost host, string id)
    {
        using var scope = host.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<UserManager<McpTestUser>>().FindByIdAsync(id))!;
    }

    private const string StrictCsp =
        "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    /// <summary>The headers of a page whose forms may only post to this site.</summary>
    private static void AssertStrictPage(HttpResponseMessage response)
    {
        AssertPageHeaders(response);
        Assert.Equal(StrictCsp, response.Headers.GetValues("Content-Security-Policy").Single());
    }

    private static bool SetsFlowCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
        && cookies.Any(c => c.StartsWith(".AppKitMcp.Flow=", StringComparison.Ordinal));

    private static void AssertPageHeaders(HttpResponseMessage response)
    {
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("style-src 'unsafe-inline'", csp, StringComparison.Ordinal);
        Assert.Contains("form-action 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("base-uri 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("script-src", csp, StringComparison.Ordinal);
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
    }

    // ---- Authorize and login ----

    [Fact]
    public async Task Authorize_without_the_flow_cookie_redirects_to_login_with_the_request_kept()
    {
        await using var host = await TestHost.StartAsync();
        using var browser = host.CreateBrowser();
        var url = NewAuthorizeUrl();

        var response = await browser.GetAsync(url);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(LoginUrl(url), response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task The_login_page_is_norwegian_for_nb_and_has_strict_headers()
    {
        await using var host = await TestHost.StartAsync();
        using var browser = host.CreateBrowser(Norwegian);

        var response = await browser.GetAsync(LoginUrl(NewAuthorizeUrl()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertStrictPage(response);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("<html lang=\"no\">", html, StringComparison.Ordinal);
        Assert.Contains("Bruk admin-kontoen din.", html, StringComparison.Ordinal);
        Assert.Contains("Logg inn på localhost", html, StringComparison.Ordinal);
        Assert.Contains(">Logg inn</button>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(Token(html));
    }

    [Theory]
    [InlineData("nn")]
    [InlineData("no")]
    [InlineData("nb, en;q=0.5")]
    public async Task Nynorsk_and_no_give_norwegian_too(string language)
    {
        await using var host = await TestHost.StartAsync();
        using var browser = host.CreateBrowser(language);

        var html = await (await browser.GetAsync(LoginUrl(NewAuthorizeUrl()))).Content.ReadAsStringAsync();

        Assert.Contains("Logg inn på localhost", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(English)]
    [InlineData("sv-SE")]
    [InlineData("en, nb;q=0.5")]
    [InlineData(null)]
    public async Task The_login_page_is_english_otherwise(string? language)
    {
        await using var host = await TestHost.StartAsync();
        using var browser = host.CreateBrowser(language);

        var html = await (await browser.GetAsync(LoginUrl(NewAuthorizeUrl()))).Content.ReadAsStringAsync();

        Assert.Contains("<html lang=\"en\">", html, StringComparison.Ordinal);
        Assert.Contains("Sign in to localhost", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Logg inn", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Text_overrides_replace_the_text_for_both_languages_or_one()
    {
        await using var host = await TestHost.StartAsync(o => o.TextOverrides = new Dictionary<string, string>
        {
            ["LoginButton"] = "Fortsett",
            ["en.LoginTitle"] = "Sign in to Example",
        });

        using var norwegian = host.CreateBrowser(Norwegian);
        var no = await (await norwegian.GetAsync(LoginUrl(NewAuthorizeUrl()))).Content.ReadAsStringAsync();
        using var english = host.CreateBrowser(English);
        var en = await (await english.GetAsync(LoginUrl(NewAuthorizeUrl()))).Content.ReadAsStringAsync();

        Assert.Contains(">Fortsett</button>", no, StringComparison.Ordinal);
        Assert.Contains("Logg inn på localhost", no, StringComparison.Ordinal);
        Assert.Contains(">Fortsett</button>", en, StringComparison.Ordinal);
        Assert.Contains("Sign in to Example", en, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_correct_login_sets_a_strict_short_flow_cookie_and_returns_to_authorize()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var url = NewAuthorizeUrl();

        var response = await SubmitLoginAsync(browser, url);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(url, response.Headers.Location!.OriginalString);
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(".AppKitMcp.Flow=", StringComparison.Ordinal));
        var attributes = cookie.Split(';').Select(a => a.Trim().ToLowerInvariant()).ToList();
        Assert.Contains("path=/oauth", attributes);
        Assert.Contains("httponly", attributes);
        Assert.Contains("secure", attributes);
        Assert.Contains("samesite=lax", attributes);
    }

    [Fact]
    public async Task A_wrong_password_shows_the_error_and_counts_a_failed_attempt()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser(Norwegian);

        var response = await SubmitLoginAsync(browser, NewAuthorizeUrl(), password: "Wrong-password1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertStrictPage(response);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("E-posten eller passordet er feil. Prøv igjen.", html, StringComparison.Ordinal);
        Assert.Contains("value=\"admin@example.com\"", html, StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(".AppKitMcp.Flow=", StringComparison.Ordinal)));
        Assert.Equal(1, (await UserAsync(host, userId)).AccessFailedCount);
    }

    [Fact]
    public async Task An_unknown_email_shows_the_same_error()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser(Norwegian);

        var response = await SubmitLoginAsync(browser, NewAuthorizeUrl(), email: "nobody@example.com");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("E-posten eller passordet er feil. Prøv igjen.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_and_the_right_one_then_shows_the_locked_text()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser(Norwegian);
        var url = NewAuthorizeUrl();

        for (var i = 0; i < 5; i++)
        {
            await SubmitLoginAsync(browser, url, password: "Wrong-password1");
        }

        var response = await SubmitLoginAsync(browser, url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertStrictPage(response);
        Assert.Contains("Du har skrevet feil passord for mange ganger. Kontoen er låst i 30 minutter.",
            await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.NotNull((await UserAsync(host, userId)).LockoutEnd);
        Assert.False(response.Headers.Contains("Location"));
    }

    [Fact]
    public async Task A_user_without_the_required_role_sees_the_not_allowed_text_and_no_consent()
    {
        await using var host = await TestHost.StartAsync();
        await host.CreateUserAsync(TestHost.AdminEmail, "Editor");
        using var browser = host.CreateBrowser(Norwegian);
        var url = NewAuthorizeUrl();

        var response = await SubmitLoginAsync(browser, url);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        AssertStrictPage(response);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Kontoen din kan ikke koble apper til localhost. Logg inn med en annen konto.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Gi tilgang", html, StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(".AppKitMcp.Flow=", StringComparison.Ordinal)));

        var authorize = await browser.GetAsync(url);
        Assert.Equal(LoginUrl(url), authorize.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_user_that_is_not_active_sees_the_not_allowed_text()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        host.Services.GetRequiredService<McpUserCheckOptions<McpTestUser>>().IsActive = _ => false;
        using var browser = host.CreateBrowser(Norwegian);

        var response = await SubmitLoginAsync(browser, NewAuthorizeUrl());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Kontoen din kan ikke koble apper til localhost. Logg inn med en annen konto.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_login_post_without_the_antiforgery_token_is_refused()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var url = NewAuthorizeUrl();
        await browser.GetAsync(LoginUrl(url));

        var response = await PostFormAsync(browser, "/oauth/login",
        [
            new("ReturnUrl", url),
            new("Email", TestHost.AdminEmail),
            new("Password", TestHost.Password),
        ]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
        Assert.Equal(0, (await UserAsync(host, userId)).AccessFailedCount);
    }

    public static TheoryData<string> BadReturnUrls() =>
    [
        "",
        "https://evil.example/oauth/authorize?x=1",
        "http://localhost/oauth/authorize?x=1",
        "//evil.example/oauth/authorize?x=1",
        "/\\evil.example/oauth/authorize?x=1",
        "\\\\evil.example/oauth/authorize?x=1",
        "%2F%2Fevil.example%2Foauth%2Fauthorize%3Fx%3D1",
        "/%2F%2Fevil.example/oauth/authorize?x=1",
        "/%5Cevil.example/oauth/authorize?x=1",
        "/oauth/authorize",
        "/oauth/authorize/../../evil?x=1",
        "/oauth/authorizex?x=1",
        "/oauth/token?x=1",
        "/oauth/consent?x=1",
        "/admin?x=1",
        "javascript:alert(1)//oauth/authorize?",
        "/oauth/authorize?x=1\r\nSet-Cookie: a=b",
        "/oauth/authorize?x=1å",
        " /oauth/authorize?x=1",
    ];

    [Theory]
    [MemberData(nameof(BadReturnUrls))]
    public async Task The_login_page_refuses_a_return_url_that_is_not_the_local_authorize_endpoint(string returnUrl)
    {
        await using var host = await TestHost.StartAsync();
        using var browser = host.CreateBrowser(Norwegian);

        var response = await browser.GetAsync(LoginUrl(returnUrl));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
        AssertStrictPage(response);
        Assert.Contains("Gå tilbake til appen, og koble til på nytt.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("<form", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(BadReturnUrls))]
    public async Task A_correct_login_never_redirects_to_a_bad_return_url(string returnUrl)
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var token = Token(await (await browser.GetAsync(LoginUrl(NewAuthorizeUrl()))).Content.ReadAsStringAsync());

        var response = await PostFormAsync(browser, "/oauth/login",
        [
            new("__RequestVerificationToken", token),
            new("ReturnUrl", returnUrl),
            new("Email", TestHost.AdminEmail),
            new("Password", TestHost.Password),
        ]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
        Assert.False(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(".AppKitMcp.Flow=", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("", "/oauth/authorize?a=1", true)]
    [InlineData("/api", "/api/oauth/authorize?a=1", true)]
    [InlineData("/api", "/oauth/authorize?a=1", false)]
    [InlineData("/api", "/api/oauth/authorize", false)]
    [InlineData("/api", "/apix/oauth/authorize?a=1", false)]
    [InlineData("", "//oauth/authorize?a=1", false)]
    [InlineData("", null, false)]
    public void The_return_url_check_follows_the_path_base(string pathBase, string? returnUrl, bool expected) =>
        Assert.Equal(expected, AppKitMcpOAuthEndpoints.IsAuthorizeReturnUrl(new PathString(pathBase), returnUrl));

    [Fact]
    public async Task A_login_post_with_another_browsers_token_is_refused()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var attacker = host.CreateBrowser();
        var attackerToken = Token(await (await attacker.GetAsync(LoginUrl(NewAuthorizeUrl()))).Content.ReadAsStringAsync());
        using var victim = host.CreateBrowser();
        var url = NewAuthorizeUrl();
        await victim.GetAsync(LoginUrl(url));

        var response = await PostFormAsync(victim, "/oauth/login",
        [
            new("__RequestVerificationToken", attackerToken),
            new("ReturnUrl", url),
            new("Email", TestHost.AdminEmail),
            new("Password", TestHost.Password),
        ]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
        Assert.False(SetsFlowCookie(response));
    }

    [Fact]
    public async Task An_account_with_two_step_sign_in_is_refused_after_the_password_and_gets_no_flow_cookie()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        await host.ChangeUserAsync(userId, (users, user) => users.SetTwoFactorEnabledAsync(user, true));
        using var browser = host.CreateBrowser(Norwegian);
        var url = NewAuthorizeUrl();

        var response = await SubmitLoginAsync(browser, url);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        AssertStrictPage(response);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Kontoen din bruker totrinnsinnlogging. Den kan ikke koble apper til localhost.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", html, StringComparison.Ordinal);
        Assert.False(SetsFlowCookie(response));
        Assert.Equal(LoginUrl(url), (await browser.GetAsync(url)).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Two_step_sign_in_with_a_wrong_password_shows_only_the_password_error()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        await host.ChangeUserAsync(userId, (users, user) => users.SetTwoFactorEnabledAsync(user, true));
        using var browser = host.CreateBrowser(Norwegian);

        var html = await (await SubmitLoginAsync(browser, NewAuthorizeUrl(), password: "Wrong-password1")).Content.ReadAsStringAsync();

        Assert.Contains("E-posten eller passordet er feil. Prøv igjen.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("totrinnsinnlogging", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(20, "Du har skrevet feil passord for mange ganger. Kontoen er låst i 1 minutt.")]
    [InlineData(30, "Du har skrevet feil passord for mange ganger. Kontoen er låst i 1 minutt.")]
    [InlineData(60, "Du har skrevet feil passord for mange ganger. Kontoen er låst i 1 minutt.")]
    [InlineData(90, "Du har skrevet feil passord for mange ganger. Kontoen er låst i 2 minutter.")]
    [InlineData(1800, "Du har skrevet feil passord for mange ganger. Kontoen er låst i 30 minutter.")]
    public void The_lockout_minutes_come_from_identity_rounded_up_with_the_singular_for_one(int seconds, string expected)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.AcceptLanguage = "nb";

        var texts = McpTexts.For(http, new AppKitMcpOptions(), "Example", TimeSpan.FromSeconds(seconds));

        Assert.Equal(expected, texts.Locked);
    }

    [Theory]
    [InlineData(30, "You entered the wrong password too many times. The account is locked for 1 minute.")]
    [InlineData(90, "You entered the wrong password too many times. The account is locked for 2 minutes.")]
    public void The_english_lockout_text_uses_the_singular_for_one_minute(int seconds, string expected)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.AcceptLanguage = "en";

        Assert.Equal(expected, McpTexts.For(http, new AppKitMcpOptions(), "Example", TimeSpan.FromSeconds(seconds)).Locked);
    }

    [Fact]
    public void The_english_copy_is_the_approved_text()
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.AcceptLanguage = "en";

        var texts = McpTexts.For(http, new AppKitMcpOptions(), "Example", TimeSpan.FromMinutes(30));

        Assert.Equal("Sign in to Example", texts[McpTexts.LoginTitle]);
        Assert.Equal("Use your admin account.", texts[McpTexts.LoginIntro]);
        Assert.Equal("The email or password is wrong. Try again.", texts[McpTexts.LoginError]);
        Assert.Equal("You entered the wrong password too many times. The account is locked for 30 minutes.", texts.Locked);
        Assert.Equal("Your account cannot connect apps to Example. Sign in with another account.", texts[McpTexts.NotAllowed]);
        Assert.Equal("Your account uses two-step sign-in. It cannot connect apps to Example.", texts[McpTexts.TwoFactorNotSupported]);
        Assert.Equal(
            "Claude can read the content, create drafts and change them. It cannot publish or delete anything. You do that yourself in admin.",
            texts.Fill(McpTexts.ConsentBody, ("client", "Claude")));
        Assert.Equal(
            "Claude can read the content. It cannot change, publish or delete anything.",
            texts.Fill(McpTexts.ConsentBodyReadOnly, ("client", "Claude")));
        Assert.Equal("Go back to the app and connect again.", texts[McpTexts.BadRequest]);
        Assert.Equal("Sign in with GitHub", texts.Fill(McpTexts.ExternalButton, ("provider", "GitHub")));
        Assert.Equal("Sign-in with GitHub was cancelled or did not work. Try again.", texts.Fill(McpTexts.ExternalFailed, ("provider", "GitHub")));
    }

    [Fact]
    public async Task The_pages_work_under_a_fallback_policy_that_requires_a_signed_in_user()
    {
        await using var host = await TestHost.StartAsync(
            services: s => s.AddAuthorization(o => o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build()),
            endpoints: app =>
            {
                app.MapAppKitMcpOAuth();
                app.MapGet("/other", () => "other");
            });
        await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        using var browser = host.CreateBrowser();

        // The policy is in force for the app's own endpoints.
        Assert.NotEqual(HttpStatusCode.OK, (await browser.GetAsync("/other")).StatusCode);

        var html = await OpenConsentAsync(browser, NewAuthorizeUrl());
        var response = await DecideAsync(browser, html, "allow");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("code", Query(response.Headers.Location!));
    }

    [Fact]
    public async Task The_endpoints_are_returned_as_one_group_for_host_conventions()
    {
        var applied = new List<string>();
        await using var host = await TestHost.StartAsync(endpoints: app =>
            ((IEndpointConventionBuilder)app.MapAppKitMcpOAuth()).Add(e => applied.Add(e.DisplayName ?? "")));

        await host.Client.GetAsync(LoginUrl(NewAuthorizeUrl()));

        // The convention reaches each of the five endpoints: login and consent (GET and POST) and authorize.
        Assert.Equal(5, applied.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("offline_access")]
    [InlineData("content:write")]
    [InlineData("content:write offline_access")]
    [InlineData(null)]
    public async Task A_request_without_content_read_is_refused_with_invalid_scope(string? scope)
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);
        parameters["scope"] = scope;

        var response = await browser.GetAsync(TestHost.AuthorizeUrl(parameters));

        // OpenIddict answers a rejected request with its own 400 page, as for the other request checks.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
        Assert.Contains("invalid_scope", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/oauth/./consent")]
    [InlineData("/oauth/../consent")]
    [InlineData("/oauth/consent/..")]
    [InlineData("/oauth/consent/.")]
    public void A_consent_path_with_dot_segments_is_refused(string path)
    {
        var options = AppKitMcpOptionsTests.Valid();
        options.ConsentPath = path;

        Assert.Contains(AppKitMcpOptions.Validate(options, isDevelopment: true), p => p.Contains("ConsentPath", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/./login")]
    [InlineData("/oauth/../login")]
    [InlineData("/oauth/..")]
    public void A_login_path_with_dot_segments_is_refused(string path)
    {
        var options = AppKitMcpOptionsTests.Valid();
        options.LoginPath = path;

        Assert.Contains(AppKitMcpOptions.Validate(options, isDevelopment: true), p => p.Contains("LoginPath", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/oauth/sign.in")]
    [InlineData("/connect/sign-in")]
    public void A_login_path_with_a_dot_inside_a_segment_is_fine(string path)
    {
        var options = AppKitMcpOptionsTests.Valid();
        options.LoginPath = path;

        Assert.Empty(AppKitMcpOptions.Validate(options, isDevelopment: true));
    }

    [Theory]
    [InlineData("LoginPath", "/oauth/external")]
    [InlineData("LoginPath", "/oauth/External/github")]
    [InlineData("ConsentPath", "/oauth/external")]
    [InlineData("ConsentPath", "/oauth/external/github/callback")]
    public void A_login_or_consent_path_at_or_under_the_external_path_is_refused(string option, string path)
    {
        var options = AppKitMcpOptionsTests.Valid();
        if (option == "LoginPath")
        {
            options.LoginPath = path;
        }
        else
        {
            options.ConsentPath = path;
        }

        Assert.Contains(AppKitMcpOptions.Validate(options, isDevelopment: true), p => p.StartsWith(option, StringComparison.Ordinal));
    }

    // ---- Sign-in options ----

    [Fact]
    public async Task Any_active_user_may_connect_when_AllowAnyActiveUser_is_set()
    {
        await using var host = await ResourceHost.StartAsync(
            o =>
            {
                o.RequiredRole = "";
                o.AllowAnyActiveUser = true;
            },
            isActive: u => !u.Disabled);
        var userId = await host.CreateUserAsync(TestHost.AdminEmail);

        var (access, _) = await ResourceHost.ConnectAsync(host);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);

        await host.ChangeUserAsync(userId, (users, user) =>
        {
            user.Disabled = true;
            return users.UpdateAsync(user);
        });
        host.Time.Advance(TimeSpan.FromSeconds(61));

        Assert.Equal(HttpStatusCode.Unauthorized, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);
    }

    [Fact]
    public async Task Login_page_without_password_sign_in_has_no_form_and_the_post_is_405()
    {
        await using var host = await TestHost.StartAsync(
            o =>
            {
                o.PasswordSignIn = false;
                o.ExternalProviders.Add("test");
            },
            services: new FakeExternalProvider().Register);
        using var browser = host.CreateBrowser(English);
        var url = NewAuthorizeUrl();

        var page = await browser.GetAsync(LoginUrl(url));
        var post = await PostFormAsync(browser, "/oauth/login", [new("Email", TestHost.AdminEmail), new("Password", TestHost.Password)]);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        AssertStrictPage(page);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Sign in to localhost", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", html, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"password\"", html, StringComparison.Ordinal);
        Assert.Contains(
            "href=\"/oauth/external/test" + QueryString.Create("ReturnUrl", url) + "\">Sign in with Test</a>",
            WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        // Only the GET is mapped at the login path, so routing answers the POST with 405.
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        Assert.False(SetsFlowCookie(post));
    }

    [Fact]
    public async Task A_fixed_language_ignores_the_browser()
    {
        await using var host = await TestHost.StartAsync(o => o.Language = "en");
        using var browser = host.CreateBrowser(Norwegian);

        var html = await (await browser.GetAsync(LoginUrl(NewAuthorizeUrl()))).Content.ReadAsStringAsync();

        Assert.Contains("<html lang=\"en\">", html, StringComparison.Ordinal);
        Assert.Contains("Sign in to localhost", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Logg inn", html, StringComparison.Ordinal);
    }

    // ---- Consent ----

    [Fact]
    public async Task Consent_shows_the_client_name_and_redirect_host_html_encoded()
    {
        var (host, _) = await StartWithAdminAsync(o => o.SiteName = "Altinnendata");
        await using var _host = host;
        host.Clients.Allow(TestHost.ClientId, "<script>alert(1)</script> & co", TestHost.Callback);
        using var browser = host.CreateBrowser(Norwegian);

        var html = await OpenConsentAsync(browser, NewAuthorizeUrl());

        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; co vil koble seg til Altinnendata", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; co kan lese innholdet, lage utkast og endre dem. Den kan ikke publisere eller slette noe. Det gjør du selv i admin.", html, StringComparison.Ordinal);
        Assert.Contains("Etterpå kommer du tilbake til claude.ai.", html, StringComparison.Ordinal);
        Assert.Contains(">Gi tilgang</button>", html, StringComparison.Ordinal);
        Assert.Contains(">Avbryt</button>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Consent_is_english_for_en()
    {
        var (host, _) = await StartWithAdminAsync(o => o.SiteName = "Example");
        await using var _host = host;
        using var browser = host.CreateBrowser(English);

        var html = await OpenConsentAsync(browser, NewAuthorizeUrl());

        Assert.Contains("Claude wants to connect to Example", html, StringComparison.Ordinal);
        Assert.Contains("Afterwards you return to claude.ai.", html, StringComparison.Ordinal);
        Assert.Contains(">Allow</button>", html, StringComparison.Ordinal);
        Assert.Contains(">Cancel</button>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Consent_page_has_strict_headers_that_let_the_decision_reach_the_client()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        await SubmitLoginAsync(browser, NewAuthorizeUrl());
        var consentUrl = (await browser.GetAsync(NewAuthorizeUrl())).Headers.Location!.OriginalString;

        var response = await browser.GetAsync(consentUrl);

        AssertPageHeaders(response);
        // Browsers check form-action on the redirect that follows a form post, so the client's origin is allowed too.
        Assert.Contains("form-action 'self' https://claude.ai;", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_site_name_defaults_to_the_issuer_host()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser(English);

        var html = await OpenConsentAsync(browser, NewAuthorizeUrl());

        Assert.Contains("Claude wants to connect to localhost", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_only_request_says_so_on_the_consent_page()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser(Norwegian);

        var html = await OpenConsentAsync(browser, NewAuthorizeUrl(scope: "content:read"));

        Assert.Contains("Claude kan lese innholdet. Den kan ikke endre, publisere eller slette noe.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("lage utkast", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Consent_without_the_flow_cookie_redirects_to_login()
    {
        await using var host = await TestHost.StartAsync();
        using var browser = host.CreateBrowser();
        var url = NewAuthorizeUrl();
        var consentUrl = "/oauth/consent" + url[url.IndexOf('?', StringComparison.Ordinal)..];

        var response = await browser.GetAsync(consentUrl);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(LoginUrl(url), response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Cancel_redirects_to_the_client_with_access_denied_and_iss()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var html = await OpenConsentAsync(browser, NewAuthorizeUrl());

        var response = await DecideAsync(browser, html, "deny");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(TestHost.Callback + "?", location.AbsoluteUri, StringComparison.Ordinal);
        var query = Query(location);
        Assert.Equal("access_denied", query["error"]);
        Assert.Equal(TestHost.Issuer, query["iss"]);
        Assert.Equal("state-123", query["state"]);
        Assert.False(query.ContainsKey("code"));
    }

    [Fact]
    public async Task Allow_redirects_with_code_state_and_iss_and_the_code_gives_tokens_for_the_user()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var (verifier, challenge) = TestHost.Pkce();
        var url = TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(challenge));
        var html = await OpenConsentAsync(browser, url);

        var response = await DecideAsync(browser, html, "allow");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(TestHost.Callback + "?", location.AbsoluteUri, StringComparison.Ordinal);
        var query = Query(location);
        Assert.Equal("state-123", query["state"]);
        Assert.Equal(TestHost.Issuer, query["iss"]);
        Assert.False(query.ContainsKey("error"));

        // The flow cookie is gone, so a new authorize request goes to login again.
        var again = await browser.GetAsync(url);
        Assert.StartsWith("/oauth/login?", again.Headers.Location!.OriginalString, StringComparison.Ordinal);

        var token = await host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = TestHost.ClientId,
            ["code"] = query["code"],
            ["redirect_uri"] = TestHost.Callback,
            ["code_verifier"] = verifier,
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        var json = JsonElement.Parse(await token.Content.ReadAsStringAsync());
        Assert.True(json.TryGetProperty("refresh_token", out _));
        var jwt = new JsonWebToken(json.GetProperty("access_token").GetString());
        Assert.Equal(userId, jwt.Subject);
        Assert.Equal(TestHost.AdminEmail, jwt.GetClaim(Claims.Name).Value);
        Assert.Equal("Admin", jwt.GetClaim(Claims.Role).Value);
        Assert.Equal([TestHost.ResourceUrl], jwt.Audiences);
        Assert.Equal(
            ["content:read", "content:write", "offline_access"],
            jwt.GetClaim(Claims.Scope).Value.Split(' ').Order(StringComparer.Ordinal));
        Assert.False(jwt.TryGetClaim("AspNet.Identity.SecurityStamp", out _));

        using var scope = host.Services.CreateScope();
        var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        var stored = await authorizations.FindAsync(subject: userId, client: null, status: Statuses.Valid, type: AuthorizationTypes.Permanent, scopes: null).ToListAsync();
        var authorization = Assert.Single(stored);
        Assert.Equal(["content:read", "content:write"], (await authorizations.GetScopesAsync(authorization)).Order(StringComparer.Ordinal));
        Assert.Equal(await authorizations.GetIdAsync(authorization), jwt.GetClaim("oi_au_id").Value);
    }

    [Fact]
    public async Task A_consent_post_without_the_antiforgery_token_is_refused()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var html = await OpenConsentAsync(browser, NewAuthorizeUrl());
        var fields = Hidden(html).Where(f => f.Key != "__RequestVerificationToken").ToList();
        fields.Add(new("decision", "allow"));

        var response = await PostFormAsync(browser, "/oauth/consent", fields);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
    }

    [Fact]
    public async Task A_consent_post_with_another_browsers_token_is_refused()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var victim = host.CreateBrowser();
        var victimHtml = await OpenConsentAsync(victim, NewAuthorizeUrl());
        using var attacker = host.CreateBrowser();
        var attackerToken = Token(await (await attacker.GetAsync(LoginUrl(NewAuthorizeUrl()))).Content.ReadAsStringAsync());
        var fields = Hidden(victimHtml).Select(f => f.Key == "__RequestVerificationToken" ? new(f.Key, attackerToken) : f).ToList();
        fields.Add(new("decision", "allow"));

        var response = await PostFormAsync(victim, "/oauth/consent", fields);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_consent_get_never_decides()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var url = NewAuthorizeUrl();
        await OpenConsentAsync(browser, url);
        var consentUrl = "/oauth/consent" + url[url.IndexOf('?', StringComparison.Ordinal)..] + "&decision=allow";

        var response = await browser.GetAsync(consentUrl);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
    }

    [Fact]
    public async Task An_unknown_decision_is_refused()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var html = await OpenConsentAsync(browser, NewAuthorizeUrl());

        var response = await DecideAsync(browser, html, "maybe");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
    }

    [Fact]
    public async Task The_flow_cookie_stops_working_after_15_minutes()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var url = NewAuthorizeUrl();
        await SubmitLoginAsync(browser, url);

        host.Time.Advance(TimeSpan.FromMinutes(14));
        Assert.StartsWith("/oauth/consent?", (await browser.GetAsync(url)).Headers.Location!.OriginalString, StringComparison.Ordinal);

        host.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.StartsWith("/oauth/login?", (await browser.GetAsync(url)).Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changed_security_stamp_ends_the_flow()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var url = NewAuthorizeUrl();
        var html = await OpenConsentAsync(browser, url);

        await host.ChangeUserAsync(userId, (users, user) => users.UpdateSecurityStampAsync(user));
        var response = await DecideAsync(browser, html, "allow");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(LoginUrl(url), response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_removed_role_ends_the_flow_before_a_code_is_issued()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var url = NewAuthorizeUrl();
        var html = await OpenConsentAsync(browser, url);

        await host.ChangeUserAsync(userId, (users, user) => users.RemoveFromRoleAsync(user, "Admin"));
        var response = await DecideAsync(browser, html, "allow");

        Assert.Equal(LoginUrl(url), response.Headers.Location!.OriginalString);
        Assert.Equal(LoginUrl(url), (await browser.GetAsync(url)).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_permanent_lockout_after_login_ends_the_flow()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var url = NewAuthorizeUrl();
        await SubmitLoginAsync(browser, url);

        await host.ChangeUserAsync(userId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue));

        Assert.Equal(LoginUrl(url), (await browser.GetAsync(url)).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_temporarily_locked_account_is_refused_on_the_login_page()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser(Norwegian);
        var url = NewAuthorizeUrl();

        await host.ChangeUserAsync(userId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddMinutes(30)));
        var response = await SubmitLoginAsync(browser, url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Kontoen er låst", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Location"));
    }

    [Fact]
    public async Task A_consent_post_for_an_invalid_request_is_refused_by_the_server()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var _host = host;
        using var browser = host.CreateBrowser();
        var html = await OpenConsentAsync(browser, NewAuthorizeUrl());
        var fields = Hidden(html).Select(f => f.Key == "redirect_uri" ? new(f.Key, "https://evil.example/callback") : f).ToList();
        fields.Add(new("decision", "allow"));

        var response = await PostFormAsync(browser, "/oauth/consent", fields);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
    }

    [Fact]
    public async Task The_consent_path_is_an_authorization_endpoint_but_metadata_names_authorize()
    {
        await using var host = await TestHost.StartAsync();

        var json = JsonElement.Parse(await host.Client.GetStringAsync("/.well-known/oauth-authorization-server"));

        Assert.Equal("https://localhost/oauth/authorize", json.GetProperty("authorization_endpoint").GetString());
    }

    [Fact]
    public void A_consent_path_outside_oauth_is_refused()
    {
        var options = AppKitMcpOptionsTests.Valid();
        options.ConsentPath = "/connect/consent";

        Assert.Contains(AppKitMcpOptions.Validate(options, isDevelopment: true), p => p.Contains("ConsentPath", StringComparison.Ordinal));
    }
}
