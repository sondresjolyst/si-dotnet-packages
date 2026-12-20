using System.Net;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

/// <summary>The app's JWT bearer, the default scheme, leaves the MCP endpoint alone and still guards the rest.</summary>
public sealed class McpBearerSkipTests
{
    private sealed class BearerCounts
    {
        public int MessageReceived;
        public int Failed;
    }

    private static async Task<(TestHost Host, string UserId, BearerCounts Counts)> StartAsync()
    {
        var counts = new BearerCounts();
        var host = await ResourceHost.StartAsync(
            services: s => s.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure(o =>
            {
                // Runs after AddAppKitJwtBearer sets its events and before the MCP skip wraps them.
                var received = o.Events.OnMessageReceived;
                o.Events.OnMessageReceived = context =>
                {
                    Interlocked.Increment(ref counts.MessageReceived);
                    return received(context);
                };
                var failed = o.Events.OnAuthenticationFailed;
                o.Events.OnAuthenticationFailed = context =>
                {
                    Interlocked.Increment(ref counts.Failed);
                    return failed(context);
                };
            }),
            endpoints: app =>
            {
                app.MapAppKitMcpOAuth();
                app.MapAppKitMcp();
                app.MapGet("/admin/ping", () => "pong").RequireAuthorization("Admin");
            });
        return (host, await host.CreateUserAsync(TestHost.AdminEmail, "Admin"), counts);
    }

    [Fact]
    public async Task Mcp_with_a_valid_token_does_not_run_the_app_bearer()
    {
        var (host, _, counts) = await StartAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);
        counts.Failed = 0;
        counts.MessageReceived = 0;

        var response = await ResourceHost.PostMcpAsync(host, access);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, counts.Failed);
        Assert.Equal(0, counts.MessageReceived);
    }

    [Fact]
    public async Task Admin_with_an_invalid_app_token_still_fails_the_app_bearer()
    {
        var (host, userId, counts) = await StartAsync();
        await using var disposeHost = host;
        var (access, _) = await ResourceHost.ConnectAsync(host);
        counts.Failed = 0;
        counts.MessageReceived = 0;

        // The MCP access token is not an app token: wrong issuer and key.
        var refused = await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/admin/ping").WithBearer(access));

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(1, counts.Failed);
        Assert.Equal(1, counts.MessageReceived);

        var app = await ResourceHost.AppKitTokenAsync(host, userId);
        var allowed = await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/admin/ping").WithBearer(app));

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("pong", await allowed.Content.ReadAsStringAsync());
        Assert.Equal(1, counts.Failed);
        Assert.Equal(2, counts.MessageReceived);
    }

    [Fact]
    public async Task Mcp_without_a_token_is_still_challenged_with_the_resource_metadata()
    {
        var (host, _, counts) = await StartAsync();
        await using var disposeHost = host;

        var response = await ResourceHost.PostMcpAsync(host, token: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(
            "Bearer resource_metadata=\"https://localhost/.well-known/oauth-protected-resource/mcp\"",
            Assert.Single(response.Headers.WwwAuthenticate).ToString());
        Assert.Equal(0, counts.MessageReceived);
    }
}
