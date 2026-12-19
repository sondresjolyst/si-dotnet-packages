using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenIddict.Abstractions;
using SjolystInnovation.AppKit.Auth;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public sealed class MaintenanceTests
{
    private static async Task<(int Authorizations, int Tokens)> CountAsync(TestHost host, string subject)
    {
        using var scope = host.Services.CreateScope();
        var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        return ((await authorizations.FindBySubjectAsync(subject).ToListAsync()).Count,
            (await tokens.FindBySubjectAsync(subject).ToListAsync()).Count);
    }

    [Fact]
    public async Task Deleting_an_account_removes_its_authorizations_and_tokens()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var other = await host.CreateUserAsync("other@example.com", "Admin");
        var (access, refresh) = await ResourceHost.ConnectAsync(host);
        await ResourceHost.ConnectAsync(host, "other@example.com");
        var before = await CountAsync(host, admin);
        Assert.True(before.Authorizations > 0 && before.Tokens > 0);

        using (var scope = host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<McpTestUser>>();
            await scope.ServiceProvider.GetRequiredService<IAccountDeleter<McpTestUser>>()
                .DeleteAsync((await users.FindByIdAsync(admin))!);
        }

        Assert.Equal((0, 0), await CountAsync(host, admin));
        var others = await CountAsync(host, other);
        Assert.True(others.Authorizations > 0 && others.Tokens > 0);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResourceHost.RefreshAsync(host, refresh)).StatusCode);
    }

    [Fact]
    public async Task Add_app_kit_mcp_registers_the_account_data_eraser()
    {
        await using var host = await ResourceHost.StartAsync();
        using var scope = host.Services.CreateScope();

        Assert.Contains(
            scope.ServiceProvider.GetServices<IAccountDataEraser<McpTestUser>>(),
            e => e.GetType().Name.StartsWith("McpAccountDataEraser", StringComparison.Ordinal));
    }

    [Fact]
    public void Calling_add_app_kit_mcp_twice_registers_the_eraser_once()
    {
        var services = new ServiceCollection();
        var section = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build().GetSection("Mcp");

        services.AddAppKitMcp<McpTestUser, McpTestDbContext>(section);
        services.AddAppKitMcp<McpTestUser, McpTestDbContext>(section);

        Assert.Single(services, d => d.ServiceType == typeof(IAccountDataEraser<McpTestUser>));
    }

    [Fact]
    public async Task Pruning_removes_revoked_entries_older_than_the_threshold_and_keeps_live_ones()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var other = await host.CreateUserAsync("other@example.com", "Admin");
        await ResourceHost.ConnectAsync(host);
        var appKitToken = await ResourceHost.AppKitTokenAsync(host, admin);
        var id = (await ResourceHost.JsonAsync(await host.Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/mcp/connections").WithBearer(appKitToken))))[0].GetProperty("id").GetString();
        await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/mcp/connections/" + id).WithBearer(appKitToken));
        var pruner = host.Services.GetServices<IHostedService>().OfType<McpPruningService>().Single();

        // Stop the daily loop, so a tick from the clock jumps below does not prune at the same time as these calls.
        await pruner.StopAsync(CancellationToken.None);

        // Younger than the threshold, nothing goes.
        host.Time.Advance(TimeSpan.FromDays(13));
        await pruner.PruneAsync(CancellationToken.None);
        Assert.NotEqual((0, 0), await CountAsync(host, admin));

        // A live connection made now is kept, the old revoked one goes.
        await ResourceHost.ConnectAsync(host, "other@example.com");
        var live = await CountAsync(host, other);
        Assert.True(live.Authorizations > 0 && live.Tokens > 0);
        host.Time.Advance(TimeSpan.FromDays(2));
        await pruner.PruneAsync(CancellationToken.None);

        Assert.Equal((0, 0), await CountAsync(host, admin));
        Assert.Equal(live, await CountAsync(host, other));
    }

    [Fact]
    public async Task The_pruning_service_prunes_on_its_daily_tick()
    {
        Assert.Equal(TimeSpan.FromDays(1), McpPruningService.Interval);
        Assert.Equal(TimeSpan.FromDays(14), McpPruningService.Threshold);
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        await ResourceHost.ConnectAsync(host);
        var appKitToken = await ResourceHost.AppKitTokenAsync(host, admin);
        var id = (await ResourceHost.JsonAsync(await host.Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/mcp/connections").WithBearer(appKitToken))))[0].GetProperty("id").GetString();
        await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/mcp/connections/" + id).WithBearer(appKitToken));

        // Move to 14 days and 1 hour on, one day at a time, so the timer ticks each day.
        for (var day = 0; day < 14; day++)
        {
            host.Time.Advance(TimeSpan.FromDays(1));
        }

        host.Time.Advance(TimeSpan.FromHours(1));
        host.Time.Advance(TimeSpan.FromDays(1));

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await CountAsync(host, admin) != (0, 0) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
        }

        Assert.Equal((0, 0), await CountAsync(host, admin));
    }
}
