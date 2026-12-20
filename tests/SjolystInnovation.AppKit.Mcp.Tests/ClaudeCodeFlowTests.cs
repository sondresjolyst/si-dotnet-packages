using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

/// <summary>
/// Claude Code registers with a client metadata document on claude.ai that names portless loopback redirects,
/// then signs in through a loopback redirect on a random port. The real metadata resolver reads the document.
/// </summary>
public sealed class ClaudeCodeFlowTests
{
    private const string ClientId = "https://claude.ai/oauth/claude-code-client-metadata";
    private const string LocalhostCallback = "http://localhost/callback";
    private const string LoopbackIpCallback = "http://127.0.0.1/callback";
    private const string Redirect = "http://localhost:53123/callback";

    private const string Document = $$"""
        {
          "client_id": "{{ClientId}}",
          "client_name": "Claude Code",
          "redirect_uris": ["{{LocalhostCallback}}", "{{LoopbackIpCallback}}"],
          "grant_types": ["authorization_code", "refresh_token"],
          "response_types": ["code"],
          "token_endpoint_auth_method": "none"
        }
        """;

    private sealed class DocumentFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new DocumentHandler());
    }

    private sealed class DocumentHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.AbsoluteUri == ClientId
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Document, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>
    /// A host that allows Claude's web callback, Claude Code's two loopback callbacks and
    /// <paramref name="moreRedirects"/>.
    /// </summary>
    private static Task<TestHost> StartAsync(params string[] moreRedirects) =>
        ResourceHost.StartAsync(
            o =>
            {
                o.AllowedRedirectUris.Add(LocalhostCallback);
                o.AllowedRedirectUris.Add(LoopbackIpCallback);
                foreach (var uri in moreRedirects)
                {
                    o.AllowedRedirectUris.Add(uri);
                }
            },
            s =>
            {
                s.RemoveAll<IMcpClientResolver>();
                s.AddSingleton<IMcpClientResolver>(sp => new CimdClientResolver(
                    new DocumentFactory(),
                    sp.GetRequiredService<CimdCache>(),
                    sp.GetRequiredService<IOptions<AppKitMcpOptions>>(),
                    NullLogger<CimdClientResolver>.Instance));
            });

    private static Dictionary<string, string?> Parameters(string challenge, string redirectUri)
    {
        var parameters = TestHost.AuthorizeParameters(challenge);
        parameters["client_id"] = ClientId;
        parameters["redirect_uri"] = redirectUri;
        return parameters;
    }

    /// <summary>
    /// Runs authorize, login and consent with <paramref name="redirectUri"/>. Returns the code, the verifier and
    /// the consent page.
    /// </summary>
    private static async Task<(string Code, string Verifier, HttpResponseMessage Consent, string ConsentHtml)> AuthorizeAsync(
        TestHost host, string redirectUri)
    {
        var (verifier, challenge) = TestHost.Pkce();
        using var browser = host.CreateBrowser();

        var toLogin = await browser.GetAsync(TestHost.AuthorizeUrl(Parameters(challenge, redirectUri)));
        Assert.Equal(HttpStatusCode.Redirect, toLogin.StatusCode);
        var loginPage = await browser.GetAsync(toLogin.Headers.Location!.OriginalString);
        var fields = ResourceHost.Hidden(await loginPage.Content.ReadAsStringAsync());
        fields.Add(new("Email", TestHost.AdminEmail));
        fields.Add(new("Password", TestHost.Password));
        var login = await browser.PostAsync("/oauth/login", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        var toConsent = await browser.GetAsync(login.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, toConsent.StatusCode);
        var consent = await browser.GetAsync(toConsent.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
        var html = await consent.Content.ReadAsStringAsync();
        var decision = ResourceHost.Hidden(html);
        decision.Add(new("decision", "allow"));
        var allowed = await browser.PostAsync("/oauth/consent", new FormUrlEncodedContent(decision));
        Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);

        var location = allowed.Headers.Location!;
        Assert.Equal(redirectUri, location.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("state-123", query["state"].ToString());
        return (query["code"].ToString(), verifier, consent, html);
    }

    [Fact]
    public async Task Claude_code_connects_through_a_loopback_redirect_on_a_random_port_and_refreshes()
    {
        await using var host = await StartAsync();
        await host.CreateUserAsync(TestHost.AdminEmail, "Admin");

        var (code, verifier, consent, html) = await AuthorizeAsync(host, Redirect);

        // The page names the loopback host without the port, and its form may post on to the redirect's origin.
        Assert.Contains("Afterwards you return to localhost.", html, StringComparison.Ordinal);
        Assert.Contains("Claude Code", html, StringComparison.Ordinal);
        Assert.Contains(
            "form-action 'self' http://localhost:53123;",
            consent.Headers.GetValues("Content-Security-Policy").Single(),
            StringComparison.Ordinal);

        var redeemed = await ResourceHost.RedeemAsync(host, code, verifier, ClientId, Redirect);
        Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);
        var tokens = await ResourceHost.JsonAsync(redeemed);
        var refresh = tokens.GetProperty("refresh_token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, tokens.GetProperty("access_token").GetString())).StatusCode);

        var refreshed = await ResourceHost.RefreshAsync(host, refresh, ClientId);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = await ResourceHost.JsonAsync(refreshed);
        Assert.NotEqual(refresh, rotated.GetProperty("refresh_token").GetString());
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, rotated.GetProperty("access_token").GetString())).StatusCode);
    }

    [Theory]
    [InlineData("http://127.0.0.1:61000/callback")]
    [InlineData("http://localhost/callback")]
    [InlineData("http://127.0.0.1/callback")]
    public async Task Other_loopback_redirects_from_the_document_are_accepted(string redirectUri)
    {
        await using var host = await StartAsync();

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(Parameters(TestHost.Pkce().Challenge, redirectUri)));

        // Valid, so the user is sent on to sign in.
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/oauth/login", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://claude.ai:8443/api/mcp/auth_callback")]
    [InlineData("https://localhost:53123/callback")]
    [InlineData("http://localhost.evil.com:123/callback")]
    [InlineData("http://localhost:123/other")]
    [InlineData("http://127.0.0.2:5/callback")]
    [InlineData("http://[::1]:5/callback")]
    [InlineData("http://claude.ai/api/mcp/auth_callback")]
    [InlineData("http://example.com:53123/callback")]
    [InlineData("http://user@localhost:53123/callback")]
    [InlineData("http://localhost:53123@evil.com/callback")]
    public async Task A_redirect_uri_that_is_not_a_loopback_match_is_refused_without_a_redirect(string redirectUri)
    {
        await using var host = await StartAsync();

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(Parameters(TestHost.Pkce().Challenge, redirectUri)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task A_loopback_redirect_on_the_allowlist_but_not_in_the_document_is_refused()
    {
        // The match is against the client's registered redirects, not the global allowlist.
        await using var host = await StartAsync("http://[::1]/callback");

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(Parameters(TestHost.Pkce().Challenge, "http://[::1]:5/callback")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task A_stored_client_with_a_ported_loopback_redirect_refreshes_while_its_document_is_unavailable()
    {
        // The stub resolver stands in for the document, so the stored application keeps the ported URI.
        const string Ported = "http://localhost:8080/callback";
        await using var host = await ResourceHost.StartAsync(o => o.AllowedRedirectUris.Add(LocalhostCallback));
        host.Clients.Allow(ClientId, "Claude Code", Ported);
        await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (code, verifier, _, _) = await AuthorizeAsync(host, Redirect);
        var redeemed = await ResourceHost.RedeemAsync(host, code, verifier, ClientId, Redirect);
        Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);
        var refresh = (await ResourceHost.JsonAsync(redeemed)).GetProperty("refresh_token").GetString()!;

        host.Clients.MakeUnavailable(ClientId);
        var refreshed = await ResourceHost.RefreshAsync(host, refresh, ClientId);

        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
    }

    [Theory]
    [InlineData("http://localhost:53124/callback")]
    [InlineData("http://localhost/callback")]
    [InlineData("http://127.0.0.1:53123/callback")]
    public async Task The_token_request_must_repeat_the_redirect_uri_with_its_port(string redeemWith)
    {
        await using var host = await StartAsync();
        await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (code, verifier, _, _) = await AuthorizeAsync(host, Redirect);

        var response = await ResourceHost.RedeemAsync(host, code, verifier, ClientId, redeemWith);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_grant", (await ResourceHost.JsonAsync(response)).GetProperty("error").GetString());
    }
}
