using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace SjolystInnovation.AppKit.Hosting.Tests;

public sealed class ProbeDbContext(DbContextOptions<ProbeDbContext> options) : DbContext(options);

internal sealed class NoTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
}

public sealed class HealthChecksTests : IDisposable
{
    // Kept open so the in-memory database lives for the whole test.
    private readonly SqliteConnection _memory = new("Data Source=:memory:");

    public HealthChecksTests() => _memory.Open();

    public void Dispose() => _memory.Dispose();

    private Task<TestApp> StartAsync(bool databaseUp) => TestApp.StartAsync(_ => { }, s =>
    {
        s.AddDbContext<ProbeDbContext>(o =>
        {
            if (databaseUp)
                o.UseSqlite(_memory);
            else
                o.UseSqlite("Data Source=Z:/no/such/folder/probe.db;Mode=ReadOnly");
        });
        s.AddAppKitHealthChecks<ProbeDbContext>();
        s.AddAuthentication("NoToken").AddScheme<AuthenticationSchemeOptions, NoTokenHandler>("NoToken", null);
        s.AddAuthorization(o => o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
    }, endpoints: e =>
    {
        e.MapAppKitHealthChecks();
        e.MapGet("/api/private", () => "private");
    }, afterRouting: app =>
    {
        app.UseAuthentication();
        app.UseAuthorization();
    });

    [Fact]
    public async Task Both_probes_pass_while_the_database_is_up()
    {
        await using var app = await StartAsync(databaseUp: true);

        Assert.Equal(StatusCodes.Status200OK, (await app.SendAsync("/health")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await app.SendAsync("/health/ready")).Response.StatusCode);
    }

    [Fact]
    public async Task Without_the_database_only_readiness_fails()
    {
        await using var app = await StartAsync(databaseUp: false);

        Assert.Equal(StatusCodes.Status200OK, (await app.SendAsync("/health")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await app.SendAsync("/health/ready")).Response.StatusCode);
    }

    [Fact]
    public async Task Both_probes_answer_callers_without_a_token_behind_a_fallback_policy()
    {
        await using var app = await StartAsync(databaseUp: true);

        Assert.Equal(StatusCodes.Status401Unauthorized, (await app.SendAsync("/api/private")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await app.SendAsync("/health")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await app.SendAsync("/health/ready")).Response.StatusCode);
    }
}
