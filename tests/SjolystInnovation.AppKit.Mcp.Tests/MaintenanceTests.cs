using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;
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
    public async Task The_daily_tick_prunes_each_revoked_entry_on_the_day_it_passes_the_threshold()
    {
        await using var host = await ResourceHost.StartAsync();

        // Half a day off whole days, so no tick lands exactly on the threshold. The row aged 13.5 days goes on day 1.
        var ages = new[] { 13.5, 12.5, 11.5, 10.5 };
        using (var scope = host.Services.CreateScope())
        {
            var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
            var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
            for (var row = 0; row < ages.Length; row++)
            {
                var created = host.Time.GetUtcNow() - TimeSpan.FromDays(ages[row]);
                var authorization = await authorizations.CreateAsync(new OpenIddictAuthorizationDescriptor
                {
                    Subject = $"row-{row}",
                    Status = Statuses.Revoked,
                    Type = AuthorizationTypes.Permanent,
                    CreationDate = created,
                });
                await tokens.CreateAsync(new OpenIddictTokenDescriptor
                {
                    AuthorizationId = await authorizations.GetIdAsync(authorization),
                    Subject = $"row-{row}",
                    Status = Statuses.Revoked,
                    Type = TokenTypeHints.RefreshToken,
                    CreationDate = created,
                });
            }
        }

        for (var day = 1; day <= ages.Length; day++)
        {
            host.Time.Advance(TimeSpan.FromDays(1));
            var due = $"row-{day - 1}";
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (await CountAsync(host, due) != (0, 0) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }

            Assert.True(await CountAsync(host, due) == (0, 0), $"{due} was not pruned on day {day}.");
            for (var row = day; row < ages.Length; row++)
            {
                Assert.True(await CountAsync(host, $"row-{row}") == (1, 1), $"row-{row} was pruned early, on day {day}.");
            }
        }
    }
}
