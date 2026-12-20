using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server.AspNetCore;
using SjolystInnovation.AppKit.Auth;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public sealed class AuthorizationServerTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync());

    private static string[] Strings(JsonElement element) =>
        [.. element.EnumerateArray().Select(e => e.GetString()!)];

    private static async Task<OpenIddictApplicationDescriptor?> StoredApplicationAsync(TestHost host, string clientId)
    {
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var application = await manager.FindByClientIdAsync(clientId);
        if (application is null)
        {
            return null;
        }

        var descriptor = new OpenIddictApplicationDescriptor();
        await manager.PopulateAsync(descriptor, application);
        return descriptor;
    }

    [Theory]
    [InlineData("/.well-known/oauth-authorization-server")]
    [InlineData("/.well-known/openid-configuration")]
    public async Task Metadata_advertises_public_clients_pkce_cimd_and_issuer_in_responses(string path)
    {
        await using var host = await TestHost.StartAsync();

        var response = await host.Client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.Equal(TestHost.Issuer, json.GetProperty("issuer").GetString());
        Assert.Equal("https://localhost/oauth/authorize", json.GetProperty("authorization_endpoint").GetString());
        Assert.Equal("https://localhost/oauth/token", json.GetProperty("token_endpoint").GetString());
        Assert.Equal(["S256"], Strings(json.GetProperty("code_challenge_methods_supported")));
        Assert.Equal(["none"], Strings(json.GetProperty("token_endpoint_auth_methods_supported")));
        Assert.True(json.GetProperty("client_id_metadata_document_supported").GetBoolean());
        Assert.True(json.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        Assert.Equal(["authorization_code", "refresh_token"], Strings(json.GetProperty("grant_types_supported")).Order());
        Assert.Equal(["code"], Strings(json.GetProperty("response_types_supported")));
        Assert.Equal(
            ["content:read", "content:write", "offline_access"],
            Strings(json.GetProperty("scopes_supported")).Order(StringComparer.Ordinal));
        Assert.False(json.TryGetProperty("registration_endpoint", out _));
    }

    [Fact]
    public async Task A_valid_authorize_request_redirects_to_login_with_the_whole_request_kept()
    {
        await using var host = await TestHost.StartAsync();
        var url = TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge));

        var response = await host.Client.GetAsync(url);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal("/oauth/login", location.OriginalString.Split('?')[0]);
        var query = QueryHelpers.ParseQuery(location.OriginalString.Split('?', 2)[1]);
        Assert.Equal(url, query["ReturnUrl"].ToString());
    }

    [Fact]
    public async Task A_posted_authorize_request_redirects_to_login_with_its_form_as_the_query()
    {
        await using var host = await TestHost.StartAsync();
        var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);

        var response = await host.Client.PostAsync("/oauth/authorize",
            new FormUrlEncodedContent(parameters.Select(p => new KeyValuePair<string, string>(p.Key, p.Value!))));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var returnUrl = QueryHelpers.ParseQuery(response.Headers.Location!.OriginalString.Split('?', 2)[1])["ReturnUrl"].ToString();
        Assert.Equal(TestHost.AuthorizeUrl(parameters), returnUrl);
    }

    [Fact]
    public async Task The_login_path_is_configurable()
    {
        await using var host = await TestHost.StartAsync(o => o.LoginPath = "/connect/sign-in");

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge)));

        Assert.StartsWith("/connect/sign-in?ReturnUrl=", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_client_is_refused_and_not_stored()
    {
        await using var host = await TestHost.StartAsync();
        var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);
        parameters["client_id"] = "https://evil.example/client";

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(parameters));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_request", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(await StoredApplicationAsync(host, "https://evil.example/client"));
    }

    [Theory]
    [InlineData("code_challenge", null)]
    [InlineData("code_challenge_method", null)]
    [InlineData("code_challenge_method", "plain")]
    public async Task Authorize_without_s256_pkce_is_refused(string parameter, string? value)
    {
        await using var host = await TestHost.StartAsync();
        var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);
        parameters[parameter] = value;

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(parameters));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_request", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://localhost/other")]
    [InlineData("https://localhost/mcp/")]
    public async Task Authorize_for_any_resource_but_the_mcp_url_is_refused(string? resource)
    {
        await using var host = await TestHost.StartAsync();
        var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);
        parameters["resource"] = resource;

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(parameters));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_target", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Authorize_with_two_resources_is_refused()
    {
        await using var host = await TestHost.StartAsync();
        var url = TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge)) + "&resource=" + Uri.EscapeDataString("https://localhost/other");

        var response = await host.Client.GetAsync(url);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_target", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Authorize_with_a_redirect_uri_the_client_may_not_use_is_refused()
    {
        await using var host = await TestHost.StartAsync();
        var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);
        parameters["redirect_uri"] = "https://claude.ai/other";

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(parameters));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("content:read catalog:write")]
    [InlineData("openid content:read")]
    public async Task Authorize_with_an_unknown_scope_is_refused(string scope)
    {
        await using var host = await TestHost.StartAsync();
        var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);
        parameters["scope"] = scope;

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(parameters));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_scope", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_allowed_client_is_stored_as_a_public_pkce_application_with_its_allowed_redirects()
    {
        await using var host = await TestHost.StartAsync();

        await host.Client.GetAsync(TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge)));

        var stored = await StoredApplicationAsync(host, TestHost.ClientId);
        Assert.NotNull(stored);
        Assert.Equal("Claude", stored.DisplayName);
        Assert.Equal(ClientTypes.Public, stored.ClientType);
        Assert.Equal(ConsentTypes.Explicit, stored.ConsentType);
        Assert.Null(stored.ClientSecret);
        Assert.Equal([TestHost.Callback], stored.RedirectUris.Select(u => u.OriginalString));
        Assert.Equal(
            new[]
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
                Permissions.Prefixes.Scope + AppKitMcpScopes.ContentRead,
                Permissions.Prefixes.Scope + AppKitMcpScopes.ContentWrite,
                Permissions.Prefixes.Resource + TestHost.ResourceUrl,
            }.Order(StringComparer.Ordinal),
            stored.Permissions.Order(StringComparer.Ordinal));
        Assert.Equal([Requirements.Features.ProofKeyForCodeExchange], stored.Requirements);
    }

    [Fact]
    public async Task A_changed_metadata_document_updates_the_stored_application()
    {
        await using var host = await TestHost.StartAsync(o => o.AllowedRedirectUris.Add("https://claude.ai/second"));
        await host.Client.GetAsync(TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge)));

        host.Clients.Allow(TestHost.ClientId, "Claude 2", "https://claude.ai/second");
        var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);
        parameters["redirect_uri"] = "https://claude.ai/second";
        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(parameters));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var stored = await StoredApplicationAsync(host, TestHost.ClientId);
        Assert.Equal("Claude 2", stored!.DisplayName);
        Assert.Equal(["https://claude.ai/second"], stored.RedirectUris.Select(u => u.OriginalString));

        var old = await host.Client.GetAsync(TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge)));
        Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);
    }

    [Fact]
    public async Task A_stored_client_that_is_no_longer_allowed_is_refused()
    {
        await using var host = await TestHost.StartAsync();
        var url = TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge));
        Assert.Equal(HttpStatusCode.Redirect, (await host.Client.GetAsync(url)).StatusCode);

        host.Clients.Refuse(TestHost.ClientId);

        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.GetAsync(url)).StatusCode);
        var token = await host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = TestHost.ClientId,
            ["refresh_token"] = "anything",
        }));
        Assert.Equal(HttpStatusCode.Unauthorized, token.StatusCode);
        Assert.Equal("invalid_client", (await JsonAsync(token)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_token_request_from_an_unknown_client_is_invalid_client()
    {
        await using var host = await TestHost.StartAsync();

        var response = await host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "https://evil.example/client",
            ["code"] = "x",
            ["redirect_uri"] = TestHost.Callback,
            ["code_verifier"] = TestHost.Pkce().Verifier,
        }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_client", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_token_request_for_an_unsupported_grant_is_refused()
    {
        await using var host = await TestHost.StartAsync();

        var response = await host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = TestHost.ClientId,
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("unsupported_grant_type", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    private const string StampClaim = "AspNet.Identity.SecurityStamp";

    // Stands in for the login and consent step: signs in the user with TestHost.AdminEmail and the scopes the
    // request asked for, as Task 4's consent step will. It sets no resources, no offline_access and no security
    // stamp, so the tests show the server adds all three. With leakStamp it also puts a stamp claim marked for the
    // access token, to show the server replaces it with one that stays out of access tokens.
    private static Action<IEndpointRouteBuilder> MapSignInAuthorize(bool leakStamp = false) => endpoints =>
        endpoints.MapMethods("/oauth/authorize", ["GET", "POST"], async (HttpContext http, UserManager<McpTestUser> users) =>
        {
            var request = http.GetOpenIddictServerRequest()!;
            var user = await users.FindByEmailAsync(TestHost.AdminEmail);
            var identity = new ClaimsIdentity(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme, Claims.Name, Claims.Role);
            identity.SetClaim(Claims.Subject, user!.Id);
            if (leakStamp)
            {
                identity.SetClaim(StampClaim, await users.GetSecurityStampAsync(user));
            }

            identity.SetScopes(request.GetScopes());
            identity.SetDestinations(_ => [Destinations.AccessToken]);
            return Results.SignIn(new ClaimsPrincipal(identity), authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        });

    private static async Task<(TestHost Host, string UserId)> StartSignedInAsync(
        Action<IServiceCollection>? services = null, bool leakStamp = false)
    {
        var host = await TestHost.StartAsync(services: services, endpoints: MapSignInAuthorize(leakStamp));
        return (host, await host.CreateUserAsync(TestHost.AdminEmail, "Admin"));
    }

    // Runs inside the token endpoint after OpenIddict has read the code or refresh token, before the user check.
    private static Action<IServiceCollection> OnTokenPrincipal(Action<ClaimsPrincipal> action) => services =>
        services.AddOpenIddict().AddServer(server => server.AddEventHandler<OpenIddict.Server.OpenIddictServerEvents.HandleTokenRequestContext>(handler =>
            handler.UseInlineHandler(context =>
                {
                    if (context.Principal is not null)
                    {
                        action(context.Principal);
                    }

                    return default;
                })
                .SetOrder(OpenIddict.Server.OpenIddictServerHandlers.Exchange.AttachPrincipal.Descriptor.Order + 100)));

    private static async Task<(string Code, Dictionary<string, string> Query)> AuthorizeAsync(TestHost host, string challenge)
    {
        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(challenge)));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(TestHost.Callback + "?", location.AbsoluteUri, StringComparison.Ordinal);
        var query = QueryHelpers.ParseQuery(location.Query).ToDictionary(p => p.Key, p => p.Value.ToString());
        return (query["code"], query);
    }

    private static Task<HttpResponseMessage> RedeemAsync(TestHost host, string code, string verifier) =>
        host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = TestHost.ClientId,
            ["code"] = code,
            ["redirect_uri"] = TestHost.Callback,
            ["code_verifier"] = verifier,
        }));

    private static Task<HttpResponseMessage> RefreshAsync(TestHost host, string refreshToken) =>
        host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = TestHost.ClientId,
            ["refresh_token"] = refreshToken,
        }));

    [Fact]
    public async Task The_authorization_response_carries_the_issuer_and_state()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;

        var (_, query) = await AuthorizeAsync(host, TestHost.Pkce().Challenge);

        Assert.Equal(TestHost.Issuer, query["iss"]);
        Assert.Equal("state-123", query["state"]);
    }

    [Fact]
    public async Task The_code_redeems_with_its_verifier_for_a_signed_access_token_for_the_mcp_resource()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var (verifier, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);

        var response = await RedeemAsync(host, code, verifier);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.True(json.TryGetProperty("refresh_token", out _));
        var token = new JsonWebToken(json.GetProperty("access_token").GetString());
        Assert.Equal([TestHost.ResourceUrl], token.Audiences);
        Assert.Equal(TestHost.Issuer, token.Issuer);
        Assert.Equal(userId, token.Subject);
        Assert.Equal(TestHost.ClientId, token.GetClaim("client_id").Value);
        Assert.False(token.TryGetClaim(StampClaim, out _));
        Assert.Equal(TimeSpan.FromHours(1), token.ValidTo - token.IssuedAt);
        Assert.Equal("at+jwt", token.Typ);
        Assert.InRange(json.GetProperty("expires_in").GetInt32(), 3590, 3600);
    }

    [Fact]
    public async Task The_code_does_not_redeem_with_another_verifier()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var (_, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);

        var response = await RedeemAsync(host, code, TestHost.Pkce().Verifier);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_grant", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_refresh_rotates_the_refresh_token_and_the_old_one_stops_working()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var (verifier, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);
        var first = (await JsonAsync(await RedeemAsync(host, code, verifier))).GetProperty("refresh_token").GetString()!;

        var refreshed = await RefreshAsync(host, first);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var json = await JsonAsync(refreshed);
        var second = json.GetProperty("refresh_token").GetString()!;
        Assert.NotEqual(first, second);
        Assert.Equal([TestHost.ResourceUrl], new JsonWebToken(json.GetProperty("access_token").GetString()).Audiences);

        // OpenIddict accepts a redeemed refresh token again for a short leeway, for a client whose response was lost.
        host.Time.Advance(TimeSpan.FromMinutes(1));
        var reused = await RefreshAsync(host, first);
        Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
        Assert.Equal("invalid_grant", (await JsonAsync(reused)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_token_endpoint_refuses_a_resource_other_than_the_mcp_url()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var (verifier, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);

        var response = await host.Client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = TestHost.ClientId,
            ["code"] = code,
            ["redirect_uri"] = TestHost.Callback,
            ["code_verifier"] = verifier,
            ["resource"] = "https://localhost/other",
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_target", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    private static async Task<string> RefreshTokenAsync(TestHost host)
    {
        var (verifier, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);
        var response = await RedeemAsync(host, code, verifier);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("refresh_token").GetString()!;
    }

    private static async Task AssertInvalidGrantAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_grant", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_refresh_after_the_role_is_removed_is_invalid_grant()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        await host.ChangeUserAsync(userId, (users, user) => users.RemoveFromRoleAsync(user, "Admin"));

        await AssertInvalidGrantAsync(await RefreshAsync(host, refreshToken));
    }

    [Fact]
    public async Task A_refresh_after_a_permanent_lockout_is_invalid_grant()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        await host.ChangeUserAsync(userId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue));

        await AssertInvalidGrantAsync(await RefreshAsync(host, refreshToken));
    }

    [Fact]
    public async Task A_refresh_after_a_temporary_lockout_still_works()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        await host.ChangeUserAsync(userId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(1)));

        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(host, refreshToken)).StatusCode);
    }

    [Fact]
    public async Task A_code_is_not_redeemed_after_a_permanent_lockout()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var (verifier, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);

        await host.ChangeUserAsync(userId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue));

        await AssertInvalidGrantAsync(await RedeemAsync(host, code, verifier));
    }

    [Fact]
    public async Task A_code_is_redeemed_after_a_temporary_lockout()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var (verifier, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);

        await host.ChangeUserAsync(userId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddMinutes(30)));

        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(host, code, verifier)).StatusCode);
    }

    [Fact]
    public async Task A_refresh_after_the_security_stamp_changes_is_invalid_grant()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        await host.ChangeUserAsync(userId, (users, user) => users.UpdateSecurityStampAsync(user));

        await AssertInvalidGrantAsync(await RefreshAsync(host, refreshToken));
    }

    [Fact]
    public async Task A_refresh_after_the_user_is_deleted_is_invalid_grant()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        await host.ChangeUserAsync(userId, (users, user) => users.DeleteAsync(user));

        await AssertInvalidGrantAsync(await RefreshAsync(host, refreshToken));
    }

    [Fact]
    public async Task A_refresh_for_a_user_who_is_not_active_is_invalid_grant()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        host.Services.GetRequiredService<McpUserCheckOptions<McpTestUser>>().IsActive = u => u.Id != userId;

        await AssertInvalidGrantAsync(await RefreshAsync(host, refreshToken));
    }

    [Fact]
    public async Task A_code_is_not_redeemed_after_the_role_is_removed()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var (verifier, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);

        await host.ChangeUserAsync(userId, (users, user) => users.RemoveFromRoleAsync(user, "Admin"));

        await AssertInvalidGrantAsync(await RedeemAsync(host, code, verifier));
    }

    [Fact]
    public async Task The_grant_carries_the_security_stamp_but_the_access_token_does_not()
    {
        var seen = new List<string?>();
        var (host, userId) = await StartSignedInAsync(
            OnTokenPrincipal(principal => seen.Add(principal.GetClaim(StampClaim))), leakStamp: true);
        await using var disposeHost = host;
        var (verifier, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);

        var response = await RedeemAsync(host, code, verifier);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.False(new JsonWebToken(json.GetProperty("access_token").GetString()).TryGetClaim(StampClaim, out _));
        string? stamp = null;
        await host.ChangeUserAsync(userId, async (users, user) =>
        {
            stamp = await users.GetSecurityStampAsync(user);
            return IdentityResult.Success;
        });
        Assert.Equal([stamp], seen);

        var refreshed = await RefreshAsync(host, json.GetProperty("refresh_token").GetString()!);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Equal([stamp, stamp], seen);
    }

    [Fact]
    public async Task A_grant_without_a_security_stamp_is_invalid_grant()
    {
        var (host, _) = await StartSignedInAsync(OnTokenPrincipal(principal =>
            ((ClaimsIdentity)principal.Identity!).RemoveClaims(StampClaim)));
        await using var disposeHost = host;
        var (verifier, challenge) = TestHost.Pkce();
        var (code, _) = await AuthorizeAsync(host, challenge);

        await AssertInvalidGrantAsync(await RedeemAsync(host, code, verifier));
    }

    [Fact]
    public async Task A_refused_refresh_does_not_use_up_the_refresh_token()
    {
        var (host, userId) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        await host.ChangeUserAsync(userId, (users, user) => users.RemoveFromRoleAsync(user, "Admin"));
        await AssertInvalidGrantAsync(await RefreshAsync(host, refreshToken));

        await host.ChangeUserAsync(userId, (users, user) => users.AddToRoleAsync(user, "Admin"));
        var again = await RefreshAsync(host, refreshToken);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task Authorize_while_the_metadata_document_is_unavailable_shows_temporarily_unavailable()
    {
        await using var host = await TestHost.StartAsync();
        host.Clients.MakeUnavailable(TestHost.ClientId);

        var response = await host.Client.GetAsync(TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Contains("temporarily_unavailable", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refresh_while_the_metadata_document_is_unavailable_uses_the_stored_client()
    {
        var (host, _) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        host.Clients.MakeUnavailable(TestHost.ClientId);
        var response = await RefreshAsync(host, refreshToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_refresh_while_unavailable_after_the_grace_period_is_temporarily_unavailable()
    {
        var (host, _) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        host.Clients.MakeUnavailable(TestHost.ClientId);
        host.Time.Advance(TimeSpan.FromHours(23));
        var inside = await RefreshAsync(host, refreshToken);
        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);

        host.Time.Advance(TimeSpan.FromHours(2));
        var response = await RefreshAsync(host, (await JsonAsync(inside)).GetProperty("refresh_token").GetString()!);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("60", response.Headers.GetValues("Retry-After").Single());
        Assert.Equal("temporarily_unavailable", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_refresh_while_unavailable_with_a_confirmation_time_in_the_future_is_temporarily_unavailable()
    {
        var (host, _) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        using (var scope = host.Services.CreateScope())
        {
            var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var application = (await applications.FindByClientIdAsync(TestHost.ClientId))!;
            var descriptor = new OpenIddictApplicationDescriptor();
            await applications.PopulateAsync(descriptor, application);
            descriptor.Properties[McpClientRegistration<McpTestDbContext>.ConfirmedAtProperty] = JsonSerializer.SerializeToElement(
                host.Time.GetUtcNow().AddYears(1).UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            await applications.UpdateAsync(application, descriptor);
        }

        host.Clients.MakeUnavailable(TestHost.ClientId);
        var response = await RefreshAsync(host, refreshToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("temporarily_unavailable", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_refresh_while_unavailable_for_a_client_with_a_redirect_no_longer_allowed_is_invalid_client()
    {
        var (host, _) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        host.Clients.MakeUnavailable(TestHost.ClientId);
        host.Services.GetRequiredService<IOptions<AppKitMcpOptions>>().Value.AllowedRedirectUris.Clear();
        var response = await RefreshAsync(host, refreshToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_client", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_confirmation_time_is_written_at_most_once_an_hour()
    {
        await using var host = await TestHost.StartAsync();
        var url = TestHost.AuthorizeUrl(TestHost.AuthorizeParameters(TestHost.Pkce().Challenge));

        async Task<(string? ConfirmedAt, string? Stamp)> StoredAsync()
        {
            using var scope = host.Services.CreateScope();
            var row = await scope.ServiceProvider.GetRequiredService<McpTestDbContext>()
                .Set<OpenIddictEntityFrameworkCoreApplication>().AsNoTracking()
                .SingleAsync(a => a.ClientId == TestHost.ClientId);
            var properties = JsonElement.Parse(row.Properties!);
            return (properties.GetProperty("appkit_mcp_confirmed_at").GetString(), row.ConcurrencyToken);
        }

        await host.Client.GetAsync(url);
        var first = await StoredAsync();
        Assert.Equal(host.Time.GetUtcNow(), DateTimeOffset.Parse(first.ConfirmedAt!, System.Globalization.CultureInfo.InvariantCulture));

        host.Time.Advance(TimeSpan.FromMinutes(59));
        await host.Client.GetAsync(url);
        Assert.Equal(first, await StoredAsync());

        host.Time.Advance(TimeSpan.FromMinutes(2));
        await host.Client.GetAsync(url);
        var later = await StoredAsync();
        Assert.Equal(host.Time.GetUtcNow(), DateTimeOffset.Parse(later.ConfirmedAt!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotEqual(first.Stamp, later.Stamp);
    }

    [Fact]
    public async Task A_refresh_for_a_refused_client_is_invalid_client_even_with_a_stored_application()
    {
        var (host, _) = await StartSignedInAsync();
        await using var disposeHost = host;
        var refreshToken = await RefreshTokenAsync(host);

        host.Clients.Refuse(TestHost.ClientId);
        var response = await RefreshAsync(host, refreshToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_client", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_token_request_while_unavailable_without_a_stored_application_is_invalid_client()
    {
        await using var host = await TestHost.StartAsync();
        host.Clients.MakeUnavailable(TestHost.ClientId);

        var response = await RefreshAsync(host, "anything");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_client", (await JsonAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Parallel_first_authorize_requests_for_a_new_client_all_succeed()
    {
        await using var host = await TestHost.StartAsync();

        for (var round = 0; round < 5; round++)
        {
            var clientId = $"https://claude.ai/oauth/client-{round}";
            host.Clients.Allow(clientId, "Claude", TestHost.Callback);
            var parameters = TestHost.AuthorizeParameters(TestHost.Pkce().Challenge);
            parameters["client_id"] = clientId;
            var url = TestHost.AuthorizeUrl(parameters);

            var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => host.Client.GetAsync(url)));

            Assert.All(responses, r => Assert.Equal(HttpStatusCode.Redirect, r.StatusCode));
            Assert.NotNull(await StoredApplicationAsync(host, clientId));
        }
    }

    [Fact]
    public async Task Production_starts_with_the_configured_certificates()
    {
        await using var host = await TestHost.StartAsync(
            o =>
            {
                o.SigningCertificate = TestCertificates.Signing;
                o.EncryptionCertificate = TestCertificates.Encryption;
            },
            environment: "Production");

        var response = await host.Client.GetAsync("/.well-known/jwks");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single((await JsonAsync(response)).GetProperty("keys").EnumerateArray());
    }

    [Fact]
    public async Task Production_does_not_start_without_certificates()
    {
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() =>
            TestHost.StartAsync(environment: "Production"));

        Assert.Contains(error.Failures, f => f.Contains("SigningCertificate", StringComparison.Ordinal));
    }

    [Fact]
    public void Adding_the_server_leaves_the_default_authentication_schemes_alone()
    {
        static AuthenticationOptions Build(bool withMcp)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IHostEnvironment>(new FakeEnvironment());
            services.AddDbContext<McpTestDbContext>(o => o.UseNpgsql("Host=unused"));
            services.AddAppKitIdentity<McpTestUser, McpTestDbContext>();
            if (withMcp)
            {
                services.AddAppKitMcp<McpTestUser, McpTestDbContext>(new ConfigurationBuilder().Build().GetSection("Mcp"));
            }

            return services.BuildServiceProvider().GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        }

        var without = Build(false);
        var with = Build(true);

        Assert.Equal(without.DefaultScheme, with.DefaultScheme);
        Assert.Equal(without.DefaultAuthenticateScheme, with.DefaultAuthenticateScheme);
        Assert.Equal(without.DefaultChallengeScheme, with.DefaultChallengeScheme);
        Assert.Equal(without.DefaultForbidScheme, with.DefaultForbidScheme);
        Assert.Equal(without.DefaultSignInScheme, with.DefaultSignInScheme);
        Assert.Equal(without.DefaultSignOutScheme, with.DefaultSignOutScheme);
        Assert.Contains(with.Schemes, s => s.Name == OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    [Fact]
    public void Adding_the_server_registers_the_metadata_document_resolver()
    {
        var services = new ServiceCollection();
        services.AddDbContext<McpTestDbContext>(o => o.UseNpgsql("Host=unused"));
        services.AddAppKitMcp<McpTestUser, McpTestDbContext>(new ConfigurationBuilder().Build().GetSection("Mcp"));

        Assert.Contains(services, d => d.ServiceType == typeof(IMcpClientResolver) && d.ImplementationType == typeof(CimdClientResolver));
    }

    [Fact]
    public void The_model_gets_the_openiddict_tables()
    {
        using var db = new McpTestDbContext(new DbContextOptionsBuilder<McpTestDbContext>().UseNpgsql("Host=unused").Options);

        Assert.Equal("OpenIddictApplications", db.Model.FindEntityType(typeof(OpenIddictEntityFrameworkCoreApplication))!.GetTableName());
        Assert.Equal("OpenIddictAuthorizations", db.Model.FindEntityType(typeof(OpenIddictEntityFrameworkCoreAuthorization))!.GetTableName());
        Assert.Equal("OpenIddictScopes", db.Model.FindEntityType(typeof(OpenIddictEntityFrameworkCoreScope))!.GetTableName());
        Assert.Equal("OpenIddictTokens", db.Model.FindEntityType(typeof(OpenIddictEntityFrameworkCoreToken))!.GetTableName());
    }

    private sealed class FakeEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
