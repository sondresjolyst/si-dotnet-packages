using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;
using SjolystInnovation.AppKit.Auth;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

/// <summary>Two tools for the scope policies: one that reads and one that writes.</summary>
[McpServerToolType]
public sealed class TestTools
{
    [McpServerTool(Name = "read_item"), Description("Reads an item.")]
    [Authorize(Policy = AppKitMcpPolicies.Read)]
    public static string ReadItem() => "read ok";

    [McpServerTool(Name = "write_item"), Description("Writes an item.")]
    [Authorize(Policy = AppKitMcpPolicies.Write)]
    public static string WriteItem() => "write ok";
}

/// <summary>
/// A <see cref="TestHost"/> set up like the consuming API: AppKit's JWT bearer as the default scheme, an Admin
/// policy, account deletion, the MCP server with <see cref="TestTools"/>, and the OAuth, MCP and connections
/// endpoints. Also the full browser flow that connects a client.
/// </summary>
internal static partial class ResourceHost
{
    public const string JwtKey = "a-test-signing-key-that-is-long-enough-1234";

    public static Task<TestHost> StartAsync(
        Action<AppKitMcpOptions>? configure = null,
        Action<IServiceCollection>? services = null,
        Func<McpTestUser, bool>? isActive = null,
        Action<IEndpointRouteBuilder>? endpoints = null) =>
        TestHost.StartAsync(
            configure,
            s =>
            {
                var jwt = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:Key"] = JwtKey,
                    ["Jwt:Issuer"] = "https://localhost/app",
                }).Build().GetSection("Jwt");
                s.AddAppKitAuth<McpTestDbContext>(jwt);
                s.AddAppKitJwtBearer<McpTestUser>();
                s.AddAppKitAccounts<McpTestUser, McpTestDbContext>();
                s.AddAuthorizationBuilder().AddPolicy("Admin", p => p.RequireRole("Admin"));
                s.AddAppKitMcpServer().WithTools<TestTools>();
                services?.Invoke(s);
            },
            endpoints ?? (app =>
            {
                app.MapAppKitMcpOAuth();
                app.MapAppKitMcp();
                app.MapAppKitMcpConnections();
            }),
            isActive: isActive);

    /// <summary>An AppKit access token for the user, as the app's own sign-in would issue.</summary>
    public static async Task<string> AppKitTokenAsync(TestHost host, string userId)
    {
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<McpTestUser>>();
        var user = (await users.FindByIdAsync(userId))!;
        return scope.ServiceProvider.GetRequiredService<IJwtTokenService>().Build(user, await users.GetRolesAsync(user));
    }

    public static HttpRequestMessage WithBearer(this HttpRequestMessage request, string? token)
    {
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    /// <summary>A raw MCP tools/list POST, the way a client sends it.</summary>
    public static Task<HttpResponseMessage> PostMcpAsync(TestHost host, string? token, string path = "/mcp")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return host.Client.SendAsync(request.WithBearer(token));
    }

    /// <summary>An MCP client over the test server that sends <paramref name="token"/>.</summary>
    public static async Task<McpClient> McpClientAsync(TestHost host, string token)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(TestHost.ResourceUrl),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
            },
            host.Client,
            loggerFactory: null,
            ownsHttpClient: false);
        return await McpClient.CreateAsync(transport);
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenInput();

    public static List<KeyValuePair<string, string>> Hidden(string html) =>
        [.. HiddenInput().Matches(html).Select(m => new KeyValuePair<string, string>(
            WebUtility.HtmlDecode(m.Groups[1].Value), WebUtility.HtmlDecode(m.Groups[2].Value)))];

    /// <summary>
    /// Runs the browser part of a connect: authorize, login, consent and Allow. Returns the code and the PKCE verifier.
    /// </summary>
    public static async Task<(string Code, string Verifier)> AuthorizeAsync(
        TestHost host, string email = TestHost.AdminEmail, string scope = "content:read content:write")
    {
        var (verifier, challenge) = TestHost.Pkce();
        var parameters = TestHost.AuthorizeParameters(challenge);
        parameters["scope"] = scope;
        var authorizeUrl = TestHost.AuthorizeUrl(parameters);
        using var browser = host.CreateBrowser();

        var toLogin = await browser.GetAsync(authorizeUrl);
        Assert.Equal(HttpStatusCode.Redirect, toLogin.StatusCode);
        var loginPage = await browser.GetAsync(toLogin.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
        var fields = Hidden(await loginPage.Content.ReadAsStringAsync());
        fields.Add(new("Email", email));
        fields.Add(new("Password", TestHost.Password));
        var login = await browser.PostAsync("/oauth/login", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);

        var toConsent = await browser.GetAsync(login.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Redirect, toConsent.StatusCode);
        var consent = await browser.GetAsync(toConsent.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
        var decision = Hidden(await consent.Content.ReadAsStringAsync());
        decision.Add(new("decision", "allow"));
        var allowed = await browser.PostAsync("/oauth/consent", new FormUrlEncodedContent(decision));
        Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);

        var query = QueryHelpers.ParseQuery(allowed.Headers.Location!.Query);
        return (query["code"].ToString(), verifier);
    }

    public static Task<HttpResponseMessage> RedeemAsync(
        TestHost host, string code, string verifier,
        string clientId = TestHost.ClientId, string redirectUri = TestHost.Callback) =>
        host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = verifier,
        }));

    public static Task<HttpResponseMessage> RefreshAsync(TestHost host, string refreshToken, string clientId = TestHost.ClientId) =>
        host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = clientId,
            ["refresh_token"] = refreshToken,
        }));

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync());

    /// <summary>Connects a client for the user and returns its access and refresh tokens.</summary>
    public static async Task<(string Access, string Refresh)> ConnectAsync(
        TestHost host, string email = TestHost.AdminEmail, string scope = "content:read content:write")
    {
        var (code, verifier) = await AuthorizeAsync(host, email, scope);
        var response = await RedeemAsync(host, code, verifier);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        return (json.GetProperty("access_token").GetString()!, json.GetProperty("refresh_token").GetString()!);
    }
}
