using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace SjolystInnovation.AppKit.Auth.Tests;

public sealed class PasswordChangeEndsTokensTests : IAsyncDisposable
{
    private sealed class QuietRegistrationEmails : IRegistrationEmails<IdentityTestUser>
    {
        public Task SendVerificationAsync(IdentityTestUser user, string code, string? locale, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendAlreadyRegisteredAsync(IdentityTestUser user, string? locale, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendRemovalReminderAsync(IdentityTestUser user, string code, DateTime removalAt, string? locale, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RevokeThatFails(IRefreshTokenService inner, PasswordChangeEndsTokensTests test) : IRefreshTokenService
    {
        public Task<string> IssueAsync(string userId, CancellationToken cancellationToken = default) => inner.IssueAsync(userId, cancellationToken);
        public Task<RotationResult> RotateAsync(string userId, string rawToken, CancellationToken cancellationToken = default) => inner.RotateAsync(userId, rawToken, cancellationToken);
        public Task<bool> RevokeAsync(string rawToken, CancellationToken cancellationToken = default) => inner.RevokeAsync(rawToken, cancellationToken);

        public Task<int> RevokeAllForUserAsync(string userId, CancellationToken cancellationToken = default) =>
            test._failRevoke ? throw new InvalidOperationException("revoke failed") : inner.RevokeAllForUserAsync(userId, cancellationToken);
    }

    private const string Key = "password-change-test-signing-key-0123456789abcdef";
    private const string Password = "Password1";
    private const string NewPassword = "NewPassword2";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private bool _failRevoke;
    private IHost _host = default!;
    private HttpClient _client = default!;

    public PasswordChangeEndsTokensTests() => _connection.Open();

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        await _connection.DisposeAsync();
    }

    private async Task StartAsync()
    {
        _host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .UseEnvironment("Production")
                .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = Key, ["Jwt:Issuer"] = "appkit" }))
                .ConfigureServices((context, s) =>
                {
                    s.AddSingleton<TimeProvider>(_time);
                    s.AddDbContext<RegistrationTestDbContext>(o => o.UseSqlite(_connection));
                    s.AddAppKitIdentity<IdentityTestUser, RegistrationTestDbContext>();
                    s.AddAppKitAuth<RegistrationTestDbContext>(context.Configuration.GetSection("Jwt"));
                    s.AddScoped<IRefreshTokenService>(sp => new RevokeThatFails(ActivatorUtilities.CreateInstance<RefreshTokenService<RegistrationTestDbContext>>(sp), this));
                    s.AddAppKitJwtBearer<IdentityTestUser>(u => !u.IsDeleted);
                    s.AddAppKitAccounts<IdentityTestUser, RegistrationTestDbContext>();
                    s.AddAppKitSelfRegistration<IdentityTestUser, RegistrationTestDbContext>(o =>
                    {
                        o.NewUser = r => new IdentityTestUser { Email = r.Email, UserName = r.UserName };
                        o.RunCleanupInBackground = false;
                    });
                    s.AddSingleton<IRegistrationEmails<IdentityTestUser>>(new QuietRegistrationEmails());
                    s.AddAuthorization();
                    s.AddRouting();
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e =>
                    {
                        e.MapAppKitAuth<IdentityTestUser, RegistrationTestDbContext>();
                        e.MapAppKitAccount<IdentityTestUser>();
                        e.MapGet("/me", () => "ok").RequireAuthorization();
                    });
                }))
            .Build();
        using (var scope = _host.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<RegistrationTestDbContext>().Database.EnsureCreated();
        await _host.StartAsync();
        _client = _host.GetTestClient();
    }

    private async Task SeedAsync(string id)
    {
        using var scope = _host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityTestUser>>();
        var user = new IdentityTestUser { Id = id, UserName = id, Email = $"{id}@example.invalid", EmailConfirmed = true };
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
    }

    private async Task<string> LoginAsync(string id, string password)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { email = $"{id}@example.invalid", password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonElement.Parse(await response.Content.ReadAsStringAsync()).GetProperty("token").GetString()!;
    }

    private async Task<HttpStatusCode> MeAsync(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (await _client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task An_access_token_from_before_a_password_change_is_refused_after_it_and_one_from_after_works()
    {
        await StartAsync();
        await SeedAsync("u1");
        var before = await LoginAsync("u1", Password);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(before));
        var cache = _host.Services.GetRequiredService<IMemoryCache>();
        Assert.True(cache.TryGetValue(IdentityAndBearerExtensions.UserCheckKey("u1"), out _));

        var request = new HttpRequestMessage(HttpMethod.Put, "/api/users/u1/password") { Content = JsonContent.Create(new { currentPassword = Password, newPassword = NewPassword }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", before);
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(request)).StatusCode);

        Assert.False(cache.TryGetValue(IdentityAndBearerExtensions.UserCheckKey("u1"), out _));
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(before));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(await LoginAsync("u1", NewPassword)));
    }

    [Fact]
    public async Task A_password_change_whose_session_ending_fails_still_drops_the_user_check_from_the_cache()
    {
        await StartAsync();
        await SeedAsync("u1");
        var before = await LoginAsync("u1", Password);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(before));
        var cache = _host.Services.GetRequiredService<IMemoryCache>();
        Assert.True(cache.TryGetValue(IdentityAndBearerExtensions.UserCheckKey("u1"), out _));
        _failRevoke = true;

        var request = new HttpRequestMessage(HttpMethod.Put, "/api/users/u1/password") { Content = JsonContent.Create(new { currentPassword = Password, newPassword = NewPassword }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", before);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _client.SendAsync(request));

        Assert.False(cache.TryGetValue(IdentityAndBearerExtensions.UserCheckKey("u1"), out _));
        _failRevoke = false;
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(before));
    }
}
