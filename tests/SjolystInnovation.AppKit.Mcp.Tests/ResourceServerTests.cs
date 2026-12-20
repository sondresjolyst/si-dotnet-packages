using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using Xunit;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public sealed class ResourceServerTests
{
    private const string MetadataUrl = "https://localhost/.well-known/oauth-protected-resource/mcp";

    private static async Task<(TestHost Host, string UserId)> StartWithAdminAsync(
        Func<McpTestUser, bool>? isActive = null, Action<IServiceCollection>? services = null)
    {
        var host = await ResourceHost.StartAsync(services: services, isActive: isActive);
        return (host, await host.CreateUserAsync(TestHost.AdminEmail, "Admin"));
    }

    private static void AssertChallenge(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(
            $"Bearer resource_metadata=\"{MetadataUrl}\"",
            Assert.Single(response.Headers.WwwAuthenticate).ToString());
    }

    [Fact]
    public async Task Mcp_without_a_token_is_401_with_the_resource_metadata_url()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var disposeHost = host;

        AssertChallenge(await ResourceHost.PostMcpAsync(host, token: null));
    }

    [Fact]
    public async Task Mcp_with_a_garbage_token_is_401()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var disposeHost = host;

        AssertChallenge(await ResourceHost.PostMcpAsync(host, "not-a-token"));
    }

    [Fact]
    public async Task Mcp_with_a_valid_token_answers()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);

        var response = await ResourceHost.PostMcpAsync(host, access);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_token_in_the_query_string_or_the_form_is_not_read()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);

        AssertChallenge(await ResourceHost.PostMcpAsync(host, token: null, path: "/mcp?access_token=" + access));

        // The endpoint takes JSON only, so routing refuses a form with or without a token in it.
        HttpRequestMessage Form(string? value) => new(HttpMethod.Post, "/mcp")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["access_token"] = value ?? "" }),
        };
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await host.Client.SendAsync(Form(null))).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await host.Client.SendAsync(Form(access))).StatusCode);
    }

    [Fact]
    public async Task Protected_resource_metadata_names_the_resource_and_the_issuer()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var disposeHost = host;

        var response = await host.Client.GetAsync("/.well-known/oauth-protected-resource/mcp");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await ResourceHost.JsonAsync(response);
        Assert.Equal(TestHost.ResourceUrl, json.GetProperty("resource").GetString());
        var server = Assert.Single(json.GetProperty("authorization_servers").EnumerateArray()).GetString();
        var metadata = await ResourceHost.JsonAsync(await host.Client.GetAsync("/.well-known/oauth-authorization-server"));
        Assert.Equal(metadata.GetProperty("issuer").GetString(), server);
        Assert.Equal(TestHost.Issuer, server);
        Assert.Equal(
            ["content:read", "content:write"],
            json.GetProperty("scopes_supported").EnumerateArray().Select(e => e.GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Protected_resource_metadata_uses_the_normalized_issuer()
    {
        await using var host = await ResourceHost.StartAsync(o => o.Issuer = "https://localhost");

        var json = await ResourceHost.JsonAsync(await host.Client.GetAsync("/.well-known/oauth-protected-resource/mcp"));
        var metadata = await ResourceHost.JsonAsync(await host.Client.GetAsync("/.well-known/oauth-authorization-server"));

        Assert.Equal("https://localhost/", Assert.Single(json.GetProperty("authorization_servers").EnumerateArray()).GetString());
        Assert.Equal("https://localhost/", metadata.GetProperty("issuer").GetString());
    }

    [Fact]
    public async Task Protected_resource_metadata_is_served_only_for_the_mcp_resource()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var disposeHost = host;

        var other = await host.Client.GetAsync("/.well-known/oauth-protected-resource/other");

        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public async Task Protected_resource_metadata_is_open_under_a_fallback_policy()
    {
        await using var host = await ResourceHost.StartAsync(services: s =>
            s.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build()));

        var response = await host.Client.GetAsync("/.well-known/oauth-protected-resource/mcp");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task An_appkit_admin_token_is_refused_on_mcp()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var appKitToken = await ResourceHost.AppKitTokenAsync(host, userId);

        // The same token works on the app's own admin API, so it is valid there.
        var connections = await host.Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/mcp/connections").WithBearer(appKitToken));
        Assert.Equal(HttpStatusCode.OK, connections.StatusCode);

        AssertChallenge(await ResourceHost.PostMcpAsync(host, appKitToken));
    }

    [Fact]
    public async Task A_token_for_another_audience_is_refused()
    {
        var (host, _) = await StartWithAdminAsync(services: s => s.AddOpenIddict().AddServer(server =>
            server.AddEventHandler<ProcessSignInContext>(b => b
                .UseInlineHandler(context =>
                {
                    context.AccessTokenPrincipal?.SetAudiences("https://localhost/other");
                    return ValueTask.CompletedTask;
                })
                .SetOrder(OpenIddictServerHandlers.PrepareAccessTokenPrincipal.Descriptor.Order + 1))));
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);
        Assert.Equal(["https://localhost/other"], new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(access).Audiences);

        AssertChallenge(await ResourceHost.PostMcpAsync(host, access));
    }

    [Fact]
    public async Task A_token_without_content_read_is_forbidden()
    {
        // The authorize endpoint refuses a request without content:read, so the token loses it after the grant.
        var (host, _) = await StartWithAdminAsync(services: s => s.AddOpenIddict().AddServer(server =>
            server.AddEventHandler<ProcessSignInContext>(b => b
                .UseInlineHandler(context =>
                {
                    context.AccessTokenPrincipal?.SetScopes(AppKitMcpScopes.ContentWrite);
                    return ValueTask.CompletedTask;
                })
                .SetOrder(OpenIddictServerHandlers.PrepareAccessTokenPrincipal.Descriptor.Order + 1))));
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);

        var response = await ResourceHost.PostMcpAsync(host, access);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_read_only_token_cannot_call_a_write_tool()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host, scope: "content:read");
        await using var client = await ResourceHost.McpClientAsync(host, access);

        var tools = await client.ListToolsAsync();
        Assert.Equal(["read_item"], tools.Select(t => t.Name));

        var read = await client.CallToolAsync("read_item");
        Assert.NotEqual(true, read.IsError);

        var refused = await Record.ExceptionAsync(async () =>
        {
            var result = await client.CallToolAsync("write_item");
            Assert.True(result.IsError);
        });
        Assert.True(refused is null or McpException, refused?.ToString());
    }

    [Fact]
    public async Task A_read_and_write_token_can_call_both_tools()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);
        await using var client = await ResourceHost.McpClientAsync(host, access);

        var tools = await client.ListToolsAsync();
        Assert.Equal(["read_item", "write_item"], tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        var write = await client.CallToolAsync("write_item");
        Assert.NotEqual(true, write.IsError);
        Assert.Contains("write ok", JsonSerializer.Serialize(write.Content), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_removed_role_is_refused_after_the_cache_window()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);

        await host.ChangeUserAsync(userId, (users, user) => users.RemoveFromRoleAsync(user, "Admin"));

        host.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);
        host.Time.Advance(TimeSpan.FromSeconds(31));
        AssertChallenge(await ResourceHost.PostMcpAsync(host, access));
    }

    [Fact]
    public async Task A_deactivated_user_is_refused_after_the_cache_window()
    {
        var (host, userId) = await StartWithAdminAsync(isActive: u => !u.Disabled);
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);

        await host.ChangeUserAsync(userId, (users, user) =>
        {
            user.Disabled = true;
            return users.UpdateAsync(user);
        });

        host.Time.Advance(TimeSpan.FromSeconds(61));
        AssertChallenge(await ResourceHost.PostMcpAsync(host, access));
    }

    [Fact]
    public async Task A_permanently_locked_out_user_is_refused_after_the_cache_window()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);

        await host.ChangeUserAsync(userId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue));

        host.Time.Advance(TimeSpan.FromSeconds(61));
        AssertChallenge(await ResourceHost.PostMcpAsync(host, access));
    }

    [Fact]
    public async Task A_temporarily_locked_out_user_keeps_the_connection()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);

        await host.ChangeUserAsync(userId, (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddMinutes(30)));

        host.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);
    }

    [Fact]
    public async Task A_deleted_user_row_is_refused_after_the_cache_window()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);

        using (var scope = host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<McpTestUser>>();
            Assert.True((await users.DeleteAsync((await users.FindByIdAsync(userId))!)).Succeeded);
        }

        host.Time.Advance(TimeSpan.FromSeconds(61));
        AssertChallenge(await ResourceHost.PostMcpAsync(host, access));
    }

    [Fact]
    public async Task A_security_stamp_change_is_refused_after_the_cache_window()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);

        // A password change or "sign out everywhere" rotates the stamp.
        await host.ChangeUserAsync(userId, (users, user) => users.UpdateSecurityStampAsync(user));

        host.Time.Advance(TimeSpan.FromSeconds(61));
        AssertChallenge(await ResourceHost.PostMcpAsync(host, access));
    }

    [Fact]
    public async Task After_a_stamp_change_a_new_token_works_and_the_old_one_is_refused()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (oldAccess, _) = await ResourceHost.ConnectAsync(host);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, oldAccess)).StatusCode);

        await host.ChangeUserAsync(userId, (users, user) => users.UpdateSecurityStampAsync(user));
        host.Time.Advance(TimeSpan.FromSeconds(61));

        // The new token's check is cached as allowed. The old token's hash must not share that entry.
        var (newAccess, _) = await ResourceHost.ConnectAsync(host);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, newAccess)).StatusCode);
        AssertChallenge(await ResourceHost.PostMcpAsync(host, oldAccess));
    }

    [Fact]
    public async Task The_access_token_carries_a_hash_of_the_stamp_and_not_the_stamp()
    {
        var (host, userId) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);
        string stamp;
        using (var scope = host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<McpTestUser>>();
            stamp = await users.GetSecurityStampAsync((await users.FindByIdAsync(userId))!);
        }

        var jwt = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(access);

        Assert.Equal(
            Microsoft.AspNetCore.WebUtilities.Base64UrlTextEncoder.Encode(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stamp))),
            jwt.GetClaim("appkit_mcp_sh").Value);
        Assert.DoesNotContain(jwt.Claims, c => c.Value.Contains(stamp, StringComparison.Ordinal));
        Assert.False(jwt.TryGetClaim("AspNet.Identity.SecurityStamp", out _));
    }

    [Fact]
    public async Task An_access_token_without_the_stamp_hash_is_refused()
    {
        var (host, _) = await StartWithAdminAsync(services: s => s.AddOpenIddict().AddServer(server =>
            server.AddEventHandler<ProcessSignInContext>(b => b
                .UseInlineHandler(context =>
                {
                    context.AccessTokenPrincipal?.RemoveClaims("appkit_mcp_sh");
                    return ValueTask.CompletedTask;
                })
                .SetOrder(OpenIddictServerHandlers.PrepareAccessTokenPrincipal.Descriptor.Order + 1))));
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);
        Assert.False(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(access).TryGetClaim("appkit_mcp_sh", out _));

        AssertChallenge(await ResourceHost.PostMcpAsync(host, access));
    }

    [Fact]
    public async Task An_mcp_token_is_refused_by_the_connections_api()
    {
        var (host, _) = await StartWithAdminAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);

        var response = await host.Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/mcp/connections").WithBearer(access));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Mapping_mcp_on_a_path_other_than_the_resource_url_fails()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await ResourceHost.StartAsync(endpoints: app => app.MapAppKitMcp("/other"));
        });

        Assert.Contains("ResourceUrl", error.Message, StringComparison.Ordinal);
    }
}
