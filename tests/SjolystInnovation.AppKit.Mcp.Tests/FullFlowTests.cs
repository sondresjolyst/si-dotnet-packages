using System.Net;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public sealed class FullFlowTests
{
    [Fact]
    public async Task A_client_connects_uses_tools_refreshes_and_is_cut_off_when_revoked()
    {
        await using var host = await ResourceHost.StartAsync();
        var userId = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");

        // The client is identified by its metadata document URL, and the user signs in and allows it.
        var (code, _) = await ResourceHost.AuthorizeAsync(host);

        var wrong = await ResourceHost.RedeemAsync(host, code, TestHost.Pkce().Verifier);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("invalid_grant", (await ResourceHost.JsonAsync(wrong)).GetProperty("error").GetString());

        var (code2, verifier2) = await ResourceHost.AuthorizeAsync(host);
        var redeemed = await ResourceHost.RedeemAsync(host, code2, verifier2);
        Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);
        var tokens = await ResourceHost.JsonAsync(redeemed);
        var access = tokens.GetProperty("access_token").GetString()!;
        var refresh = tokens.GetProperty("refresh_token").GetString()!;

        await using (var client = await ResourceHost.McpClientAsync(host, access))
        {
            var tools = await client.ListToolsAsync();
            Assert.Equal(["read_item", "write_item"], tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        }

        // Refresh rotates the refresh token, and the new access token works.
        var refreshed = await ResourceHost.RefreshAsync(host, refresh);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = await ResourceHost.JsonAsync(refreshed);
        var newRefresh = rotated.GetProperty("refresh_token").GetString()!;
        var newAccess = rotated.GetProperty("access_token").GetString()!;
        Assert.NotEqual(refresh, newRefresh);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, newAccess)).StatusCode);

        // The admin revokes the connection in the app.
        var appKitToken = await ResourceHost.AppKitTokenAsync(host, userId);
        var list = await ResourceHost.JsonAsync(await host.Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/mcp/connections").WithBearer(appKitToken)));
        // Both connects reuse the one permanent authorization for this user, client and scopes.
        var connection = Assert.Single(list.EnumerateArray());
        Assert.Equal("claude.ai", connection.GetProperty("clientHost").GetString());
        var revoke = await host.Client.SendAsync(new HttpRequestMessage(
            HttpMethod.Delete, "/api/mcp/connections/" + connection.GetProperty("id").GetString()).WithBearer(appKitToken));
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);

        // The next MCP call and the next refresh fail at once, with no cache window.
        Assert.Equal(HttpStatusCode.Unauthorized, (await ResourceHost.PostMcpAsync(host, newAccess)).StatusCode);
        var afterRevoke = await ResourceHost.RefreshAsync(host, newRefresh);
        Assert.Equal(HttpStatusCode.BadRequest, afterRevoke.StatusCode);
        Assert.Equal("invalid_grant", (await ResourceHost.JsonAsync(afterRevoke)).GetProperty("error").GetString());

        // The old refresh token is refused too, once the reuse leeway has passed.
        host.Time.Advance(TimeSpan.FromSeconds(31));
        var reused = await ResourceHost.RefreshAsync(host, refresh);
        Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
        Assert.Equal("invalid_grant", (await ResourceHost.JsonAsync(reused)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Replaying_a_used_refresh_token_after_the_leeway_ends_the_connections_tokens()
    {
        await using var host = await ResourceHost.StartAsync();
        await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (_, refresh) = await ResourceHost.ConnectAsync(host);
        var rotated = await ResourceHost.JsonAsync(await ResourceHost.RefreshAsync(host, refresh));
        var newAccess = rotated.GetProperty("access_token").GetString()!;
        var newRefresh = rotated.GetProperty("refresh_token").GetString()!;

        host.Time.Advance(TimeSpan.FromSeconds(31));
        var reused = await ResourceHost.RefreshAsync(host, refresh);

        Assert.Equal("invalid_grant", (await ResourceHost.JsonAsync(reused)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await ResourceHost.PostMcpAsync(host, newAccess)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResourceHost.RefreshAsync(host, newRefresh)).StatusCode);
    }
}
