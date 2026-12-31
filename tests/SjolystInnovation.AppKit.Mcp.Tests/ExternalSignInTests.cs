using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using SjolystInnovation.AppKit.Auth;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public sealed partial class ExternalSignInTests
{
    private const string StateCookie = ".AppKitMcp.External";
    private const string FailureText = "Sign-in with Test was cancelled or did not work. Try again.";
    private const string NotAllowedText = "Your account cannot connect apps to localhost. Sign in with another account.";

    [GeneratedRegex("<a class=\"[^\"]*\" href=\"([^\"]*)\">([^<]*)</a>")]
    private static partial Regex Link();

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenInput();

    private sealed record Setup(TestHost Host, FakeExternalProvider Provider, string UserId) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    /// <summary>A host that offers the fake provider <c>test</c>, with an admin user the provider signs in.</summary>
    private static async Task<Setup> StartAsync(
        Action<AppKitMcpOptions>? configure = null,
        Func<McpTestUser, bool>? isActive = null,
        string? pathBase = null,
        Action<IServiceCollection>? services = null,
        params string[] roles)
    {
        var provider = new FakeExternalProvider();
        var other = new FakeExternalProvider("other", "Other");
        var host = await TestHost.StartAsync(
            o =>
            {
                o.ExternalProviders.Add("test");
                o.ExternalProviders.Add("other");
                configure?.Invoke(o);
            },
            services: s =>
            {
                provider.Register(s);
                other.Register(s);
                services?.Invoke(s);
            },
            isActive: isActive,
            pathBase: pathBase);
        var userId = await host.CreateUserAsync(TestHost.AdminEmail, roles.Length == 0 ? ["Admin"] : roles);
        provider.User = await UserAsync(host, userId);
        other.User = provider.User;
        return new Setup(host, provider, userId);
    }

    private static async Task<McpTestUser> UserAsync(TestHost host, string id)
    {
        using var scope = host.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<UserManager<McpTestUser>>().FindByIdAsync(id))!;
    }

    private static string NewAuthorizeUrl(string pathBase = "") =>
        pathBase + TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge));

    private static string LoginUrl(string returnUrl, string pathBase = "") =>
        pathBase + "/oauth/login" + QueryString.Create("ReturnUrl", returnUrl);

    private static string StartUrl(string returnUrl, string provider = "test", string pathBase = "") =>
        pathBase + "/oauth/external/" + provider + QueryString.Create("ReturnUrl", returnUrl);

    private static string CallbackUrl(string state, string provider = "test", string pathBase = "") =>
        pathBase + "/oauth/external/" + provider + "/callback" + QueryString.Create("code", "code-1").Add("state", state);

    private static Dictionary<string, string> Query(Uri location) =>
        QueryHelpers.ParseQuery(location.Query).ToDictionary(p => p.Key, p => p.Value.ToString());

    /// <summary>Starts a sign-in with <paramref name="provider"/> and returns the state sent to it.</summary>
    private static async Task<string> StartSignInAsync(HttpClient browser, string returnUrl, string provider = "test", string pathBase = "")
    {
        var response = await browser.GetAsync(StartUrl(returnUrl, provider, pathBase));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return Query(response.Headers.Location!)["state"];
    }

    private static IEnumerable<string> SetCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [];

    private static bool SetsFlowCookie(HttpResponseMessage response) =>
        SetCookies(response).Any(c => c.StartsWith(".AppKitMcp.Flow=", StringComparison.Ordinal));

    /// <summary>The state cookie a response sets with a value, as lowercase attributes.</summary>
    private static List<string>? StateCookieSet(HttpResponseMessage response) =>
        SetCookies(response)
            .Where(c => c.StartsWith(StateCookie + "=", StringComparison.Ordinal) && !c.StartsWith(StateCookie + "=;", StringComparison.Ordinal))
            .Select(c => c.Split(';').Select(a => a.Trim().ToLowerInvariant()).ToList())
            .SingleOrDefault();

    private static List<(string Href, string Text)> Links(string html) =>
        [.. Link().Matches(html).Select(m => (WebUtility.HtmlDecode(m.Groups[1].Value), WebUtility.HtmlDecode(m.Groups[2].Value)))];

    private static async Task AssertBadRequestPageAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("Location"));
        Assert.Contains("Go back to the app and connect again.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // ---- Login page ----

    [Fact]
    public async Task Login_page_links_each_provider_with_the_return_url()
    {
        await using var setup = await StartAsync();
        using var browser = setup.Host.CreateBrowser("en");
        var url = NewAuthorizeUrl();

        var response = await browser.GetAsync(LoginUrl(url));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'",
            response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal([(StartUrl(url), "Sign in with Test"), (StartUrl(url, "other"), "Sign in with Other")], Links(html));

        // The links come before the password form.
        Assert.True(html.IndexOf("Sign in with Test", StringComparison.Ordinal) < html.IndexOf("<form", StringComparison.Ordinal));
    }

    // ---- Start ----

    [Fact]
    public async Task Start_redirects_to_the_provider_with_state_and_an_s256_challenge()
    {
        await using var setup = await StartAsync();
        using var browser = setup.Host.CreateBrowser();

        var response = await browser.GetAsync(StartUrl(NewAuthorizeUrl()));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var started = Assert.Single(setup.Provider.Started);
        Assert.Equal(setup.Provider.AuthorizeEndpoint + "?state=" + started.State, response.Headers.Location!.AbsoluteUri);
        Assert.Equal("https://localhost/oauth/external/test/callback", started.RedirectUri);
        Assert.Equal(43, started.State.Length);
        Assert.Equal(43, started.CodeChallenge.Length);
        var cookie = StateCookieSet(response);
        Assert.NotNull(cookie);
        Assert.Contains("httponly", cookie);
        Assert.Contains("secure", cookie);
        Assert.Contains("samesite=lax", cookie);
        Assert.Contains("path=/oauth/external", cookie);
        Assert.DoesNotContain(cookie, a => a.Contains(started.State, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [MemberData(nameof(LoginConsentTests.BadReturnUrlSamples), MemberType = typeof(LoginConsentTests))]
    public async Task Start_refuses_a_return_url_that_is_not_the_local_authorize_endpoint(string returnUrl)
    {
        await using var setup = await StartAsync();
        using var browser = setup.Host.CreateBrowser("en");

        var response = await browser.GetAsync(StartUrl(returnUrl));

        await AssertBadRequestPageAsync(response);
        Assert.Null(StateCookieSet(response));
        Assert.Empty(setup.Provider.Started);
    }

    [Fact]
    public async Task A_provider_that_is_not_named_answers_404()
    {
        await using var setup = await StartAsync(o => o.ExternalProviders.Remove("other"));
        using var browser = setup.Host.CreateBrowser();

        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(StartUrl(NewAuthorizeUrl(), "other"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(CallbackUrl("x", "other"))).StatusCode);
    }

    // ---- Callback ----

    [Fact]
    public async Task Callback_signs_in_and_the_flow_ends_in_a_code_for_that_user()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        using var browser = host.CreateBrowser();
        var (verifier, challenge) = TestHost.Pkce();
        var url = TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(challenge));
        var state = await StartSignInAsync(browser, url);

        var callback = await browser.GetAsync(CallbackUrl(state));

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(url, callback.Headers.Location!.OriginalString);
        Assert.True(SetsFlowCookie(callback));
        var started = Assert.Single(setup.Provider.Started);
        var exchange = Assert.Single(setup.Provider.Exchanges);
        Assert.Equal("code-1", exchange.Code);
        Assert.Equal(started.RedirectUri, exchange.RedirectUri);
        Assert.Equal(started.CodeChallenge, Base64UrlTextEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(exchange.CodeVerifier!))));
        Assert.Equal(1, setup.Provider.Completions);

        var authorize = await browser.GetAsync(url);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var consentUrl = authorize.Headers.Location!.OriginalString;
        Assert.StartsWith("/oauth/consent?", consentUrl, StringComparison.Ordinal);
        var consent = await (await browser.GetAsync(consentUrl)).Content.ReadAsStringAsync();
        var fields = HiddenInput().Matches(consent)
            .Select(m => new KeyValuePair<string, string>(WebUtility.HtmlDecode(m.Groups[1].Value), WebUtility.HtmlDecode(m.Groups[2].Value)))
            .Append(new("decision", "allow"));
        var allow = await browser.PostAsync("/oauth/consent", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, allow.StatusCode);

        var token = await host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = TestHost.ClientId,
            ["code"] = Query(allow.Headers.Location!)["code"],
            ["redirect_uri"] = TestHost.Callback,
            ["code_verifier"] = verifier,
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        var json = JsonElement.Parse(await token.Content.ReadAsStringAsync());
        Assert.Equal(setup.UserId, new JsonWebToken(json.GetProperty("access_token").GetString()).Subject);
        Assert.Equal(1, setup.Provider.Completions);
    }

    public static TheoryData<string> WrongStates => ["changed", "no cookie", "other provider", "second use"];

    [Theory]
    [MemberData(nameof(WrongStates))]
    public async Task Callback_with_a_wrong_or_missing_state_is_refused(string kind)
    {
        await using var setup = await StartAsync();
        using var browser = setup.Host.CreateBrowser("en");
        var url = NewAuthorizeUrl();
        var exchanges = 0;
        HttpResponseMessage response;
        switch (kind)
        {
            case "changed":
                var state = await StartSignInAsync(browser, url);
                response = await browser.GetAsync(CallbackUrl(state[..^1] + (state[^1] == 'A' ? 'B' : 'A')));
                break;
            case "no cookie":
                var started = await StartSignInAsync(browser, url);
                using (var other = setup.Host.CreateBrowser("en"))
                {
                    response = await other.GetAsync(CallbackUrl(started));
                }

                break;
            case "other provider":
                var otherState = await StartSignInAsync(browser, url, "other");
                response = await browser.GetAsync(CallbackUrl(otherState));
                break;
            default:
                var first = await StartSignInAsync(browser, url);
                var worked = await browser.GetAsync(CallbackUrl(first));
                Assert.Equal(HttpStatusCode.Redirect, worked.StatusCode);
                Assert.Contains(SetCookies(worked), c => c.StartsWith(StateCookie + "=;", StringComparison.Ordinal));
                exchanges = 1;
                response = await browser.GetAsync(CallbackUrl(first));
                break;
        }

        await AssertBadRequestPageAsync(response);
        Assert.False(SetsFlowCookie(response));
        Assert.Equal(exchanges, setup.Provider.Exchanges.Count);
    }

    [Fact]
    public async Task Callback_after_ten_minutes_is_refused()
    {
        await using var setup = await StartAsync();
        using var browser = setup.Host.CreateBrowser("en");
        var state = await StartSignInAsync(browser, NewAuthorizeUrl());

        setup.Host.Time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        var response = await browser.GetAsync(CallbackUrl(state));

        await AssertBadRequestPageAsync(response);
        Assert.False(SetsFlowCookie(response));
        Assert.Empty(setup.Provider.Exchanges);
    }

    [Fact]
    public async Task Provider_error_shows_the_login_page_with_the_failure_text()
    {
        await using var setup = await StartAsync();
        using var browser = setup.Host.CreateBrowser("en");
        var url = NewAuthorizeUrl();
        var state = await StartSignInAsync(browser, url);

        var response = await browser.GetAsync("/oauth/external/test/callback"
            + QueryString.Create("error", "access_denied").Add("state", state));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(FailureText, html, StringComparison.Ordinal);
        Assert.Contains((StartUrl(url), "Sign in with Test"), Links(html));
        Assert.False(SetsFlowCookie(response));
        Assert.Empty(setup.Provider.Exchanges);
    }

    [Fact]
    public async Task Provider_refusal_shows_not_allowed()
    {
        await using var setup = await StartAsync();
        setup.Provider.Refusal = (AuthErrorCodes.NotAllowed, StatusCodes.Status403Forbidden);
        using var browser = setup.Host.CreateBrowser("en");
        var state = await StartSignInAsync(browser, NewAuthorizeUrl());

        var response = await browser.GetAsync(CallbackUrl(state));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(NotAllowedText, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(SetsFlowCookie(response));
    }

    public static TheoryData<string> ProviderFailures => ["refusal", "throws", "times out"];

    [Theory]
    [MemberData(nameof(ProviderFailures))]
    public async Task A_provider_failure_shows_the_failure_text_and_ends_the_state(string kind)
    {
        await using var setup = await StartAsync();
        if (kind == "refusal")
        {
            setup.Provider.Refusal = (AuthErrorCodes.ExternalSignInFailed, StatusCodes.Status400BadRequest);
        }
        else if (kind == "times out")
        {
            setup.Provider.SignInTimesOut = true;
        }
        else
        {
            setup.Provider.SignInThrows = true;
        }

        using var browser = setup.Host.CreateBrowser("en");
        var state = await StartSignInAsync(browser, NewAuthorizeUrl());

        var response = await browser.GetAsync(CallbackUrl(state));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(FailureText, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(SetsFlowCookie(response));
        Assert.Contains(SetCookies(response), c => c.StartsWith(StateCookie + "=;", StringComparison.Ordinal));
        Assert.Equal(0, setup.Provider.Completions);
    }

    // Each kind with the reason the login page logs for it. The shared checks run before the verifier, so a permanent
    // lockout is refused as a lockout.
    public static TheoryData<string, string> RefusedUsers => new()
    {
        { "no required role", "user not in the required role" },
        { "not active", "user not active" },
        { "permanent lockout", "locked out" },
        { "temporary lockout", "locked out" },
        { "unconfirmed email", "sign-in not allowed" },
    };

    [Theory]
    [MemberData(nameof(RefusedUsers))]
    public async Task A_user_the_checks_refuse_never_completes(string kind, string reason)
    {
        var logs = new FakeLogCollector();
        await using var setup = await StartAsync(isActive: u => !u.Disabled,
            services: s =>
            {
                s.AddLogging(b => b.AddProvider(new FakeLoggerProvider(logs)));
                if (kind == "unconfirmed email")
                {
                    s.Configure<IdentityOptions>(o => o.SignIn.RequireConfirmedEmail = true);
                }
            },
            roles: kind == "no required role" ? ["Other"] : ["Admin"]);
        var host = setup.Host;
        switch (kind)
        {
            case "not active":
                await host.ChangeUserAsync(setup.UserId, (users, user) =>
                {
                    user.Disabled = true;
                    return users.UpdateAsync(user);
                });
                break;
            case "permanent lockout":
                await host.ChangeUserAsync(setup.UserId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue));
                break;
            case "temporary lockout":
                await host.ChangeUserAsync(setup.UserId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddMinutes(30)));
                break;
            case "unconfirmed email":
                await host.ChangeUserAsync(setup.UserId, (users, user) =>
                {
                    user.EmailConfirmed = false;
                    return users.UpdateAsync(user);
                });
                break;
        }

        setup.Provider.User = await UserAsync(host, setup.UserId);
        using var browser = host.CreateBrowser("en");
        var state = await StartSignInAsync(browser, NewAuthorizeUrl());

        var response = await browser.GetAsync(CallbackUrl(state));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(NotAllowedText, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(SetsFlowCookie(response));
        Assert.Equal(0, setup.Provider.Completions);
        Assert.Contains(logs.GetSnapshot(), r => r.Message == "MCP login with test: " + reason);
    }

    [Fact]
    public async Task A_failing_completion_shows_the_failure_text_and_sets_no_flow_cookie()
    {
        await using var setup = await StartAsync();
        setup.Provider.CompletionThrows = true;
        using var browser = setup.Host.CreateBrowser("en");
        var url = NewAuthorizeUrl();
        var state = await StartSignInAsync(browser, url);

        var response = await browser.GetAsync(CallbackUrl(state));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(FailureText, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(SetsFlowCookie(response));
        Assert.Equal(1, setup.Provider.Completions);
        Assert.StartsWith("/oauth/login?", (await browser.GetAsync(url)).Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_completion_that_times_out_shows_the_failure_text()
    {
        await using var setup = await StartAsync();
        setup.Provider.CompletionRuns = _ => throw new TaskCanceledException("The provider timed out.");
        using var browser = setup.Host.CreateBrowser("en");
        var state = await StartSignInAsync(browser, NewAuthorizeUrl());

        var response = await browser.GetAsync(CallbackUrl(state));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(FailureText, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(SetsFlowCookie(response));
        Assert.Equal(1, setup.Provider.Completions);
    }

    [Fact]
    public async Task A_completion_cancelled_with_the_request_is_let_through()
    {
        var served = new TaskCompletionSource<(Exception? Thrown, int Status)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var setup = await StartAsync(services: s => s.AddSingleton<IStartupFilter>(new RecordCallback(served)));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        setup.Provider.CompletionRuns = async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        using var browser = setup.Host.CreateBrowser("en");
        var state = await StartSignInAsync(browser, NewAuthorizeUrl());
        using var cancellation = new CancellationTokenSource();

        var callback = browser.GetAsync(CallbackUrl(state), cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        // The browser gave up on the request, so its call throws whatever the server does. The recorder shows what
        // the login page let through.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callback);
        // The host runs in Development, and the developer exception page answers 499 for a cancellation that ends an
        // aborted request. The login page would have answered 200 with the failure text.
        Assert.Equal((null, StatusCodes.Status499ClientClosedRequest), await served.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>
    /// Records how the request to the callback ended, outside the developer exception page: the exception it let through,
    /// or else its status.
    /// </summary>
    private sealed class RecordCallback(TaskCompletionSource<(Exception? Thrown, int Status)> served) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, inner) =>
            {
                if (!context.Request.Path.Value!.EndsWith("/callback", StringComparison.Ordinal))
                {
                    await inner(context);
                    return;
                }

                try
                {
                    await inner(context);
                    served.TrySetResult((null, context.Response.StatusCode));
                }
                catch (Exception e)
                {
                    served.TrySetResult((e, 0));
                    throw;
                }
            });
            next(app);
        };
    }

    [Fact]
    public async Task The_external_flow_works_under_a_path_base()
    {
        await using var setup = await StartAsync(pathBase: "/api");
        using var browser = setup.Host.CreateBrowser("en");
        var url = NewAuthorizeUrl("/api");

        var html = await (await browser.GetAsync(LoginUrl(url, "/api"))).Content.ReadAsStringAsync();
        Assert.Contains((StartUrl(url, pathBase: "/api"), "Sign in with Test"), Links(html));

        var start = await browser.GetAsync(StartUrl(url, pathBase: "/api"));
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Assert.Equal("https://localhost/api/oauth/external/test/callback", Assert.Single(setup.Provider.Started).RedirectUri);
        Assert.Contains("path=/api/oauth/external", StateCookieSet(start)!);

        var callback = await browser.GetAsync(CallbackUrl(Query(start.Headers.Location!)["state"], pathBase: "/api"));
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal(url, callback.Headers.Location!.OriginalString);
        Assert.Equal("https://localhost/api/oauth/external/test/callback", Assert.Single(setup.Provider.Exchanges).RedirectUri);
        Assert.StartsWith("/api/oauth/consent?", (await browser.GetAsync(url)).Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    public static TheoryData<string> MissingRegistrations => ["both", "sign-in", "authorize url"];

    [Theory]
    [MemberData(nameof(MissingRegistrations))]
    public async Task An_external_provider_without_a_registered_sign_in_fails_at_map(string missing)
    {
        var provider = new FakeExternalProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => TestHost.StartAsync(
            o => o.ExternalProviders.Add("test"),
            services: s =>
            {
                if (missing == "sign-in")
                {
                    s.AddSingleton<IAppKitExternalAuthorizeUrl>(provider);
                }
                else if (missing == "authorize url")
                {
                    s.AddSingleton<IAppKitExternalSignIn<McpTestUser>>(provider);
                }
            }));

        Assert.Contains("'test'", error.Message, StringComparison.Ordinal);
    }
}
