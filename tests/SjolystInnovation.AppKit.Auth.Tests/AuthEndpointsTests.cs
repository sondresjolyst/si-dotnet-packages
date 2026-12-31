using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace SjolystInnovation.AppKit.Auth.Tests;

public sealed class AuthEndpointsTests : IAsyncDisposable
{
    private sealed class FakeEmails : IAuthEmails<IdentityTestUser>
    {
        public List<(string UserId, string Code)> Sent { get; } = [];

        public Task SendPasswordResetAsync(IdentityTestUser user, string code, CancellationToken cancellationToken)
        {
            Sent.Add((user.Id, code));
            return Task.CompletedTask;
        }

        public Task SendInviteAsync(IdentityTestUser user, string code, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Lets a number of user saves through, then changes the stored concurrency stamp right before the next one,
    // as another request that saved the user in between would.
    private sealed class StampChangedBeforeSave : SaveChangesInterceptor
    {
        private int _pass = -1;

        public void ChangeAfter(int pass) => _pass = pass;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var user = eventData.Context!.ChangeTracker.Entries<IdentityTestUser>().FirstOrDefault(e => e.State == EntityState.Modified);
            if (_pass < 0 || user is null)
                return result;
            if (_pass-- == 0)
                await eventData.Context.Database.ExecuteSqlAsync($"UPDATE AspNetUsers SET ConcurrencyStamp = 'changed' WHERE Id = {user.Entity.Id}", cancellationToken);
            return result;
        }
    }

    private const string Password = "Password1";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly FakeEmails _emails = new();
    private readonly VerificationEndpointsTests.LostRace _lostRace = new();
    private readonly StampChangedBeforeSave _stampChange = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private string? _file;
    private IHost? _host;
    private HttpClient _client = default!;

    public AuthEndpointsTests() => _connection.Open();

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        await _connection.DisposeAsync();
        if (_file is not null)
        {
            SqliteConnection.ClearAllPools();
            File.Delete(_file);
        }
    }

    private async Task StartAsync(Action<AppKitAuthEndpointOptions<IdentityTestUser>>? configure = null, string prefix = "/api/auth", bool fileDb = false, Dictionary<string, string?>? configuration = null,
        Action<IServiceCollection>? services = null, bool signInByDefault = false)
    {
        // Parallel requests need their own connections, so they run on a database file.
        if (fileDb)
            _file = Path.Combine(Path.GetTempPath(), $"appkit-auth-{Guid.NewGuid():N}.db");
        _host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:Key"] = "endpoints-test-signing-key-0123456789abcdef",
                    ["Jwt:Issuer"] = "appkit",
                }).AddInMemoryCollection(configuration ?? []))
                .ConfigureServices((context, s) =>
                {
                    s.AddDbContext<IdentityTestDbContext>(o =>
                    {
                        if (_file is null)
                            o.UseSqlite(_connection);
                        else
                            o.UseSqlite($"Data Source={_file};Pooling=False");
                        o.AddInterceptors(_lostRace, _stampChange);
                    });
                    s.AddSingleton<TimeProvider>(_time);
                    s.AddAppKitIdentity<IdentityTestUser, IdentityTestDbContext>();
                    s.AddAppKitAuth<IdentityTestDbContext>(context.Configuration.GetSection("Jwt"));
                    s.AddSingleton<IAuthEmails<IdentityTestUser>>(_emails);
                    services?.Invoke(s);
                    if (signInByDefault)
                    {
                        s.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
                        s.PostConfigure<AuthenticationOptions>(o =>
                        {
                            o.DefaultScheme = "Test";
                            o.DefaultAuthenticateScheme = "Test";
                            o.DefaultChallengeScheme = "Test";
                        });
                        s.AddAuthorization(o => o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
                    }
                    s.AddRouting();
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    if (signInByDefault)
                    {
                        app.UseAuthentication();
                        app.UseAuthorization();
                    }
                    app.UseEndpoints(e => e.MapAppKitAuth<IdentityTestUser, IdentityTestDbContext>(prefix, configure));
                }))
            .Build();
        using (var scope = _host.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<IdentityTestDbContext>().Database.EnsureCreated();
        await _host.StartAsync();
        _client = _host.GetTestClient();
    }

    private async Task<IdentityTestUser> UserAsync(string id = "u1", bool deleted = false, string password = Password)
    {
        using var scope = _host!.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityTestUser>>();
        var user = new IdentityTestUser { Id = id, UserName = id, Email = $"{id}@example.invalid", IsDeleted = deleted };
        Assert.True((await users.CreateAsync(user, password)).Succeeded);
        return user;
    }

    private T Db<T>(Func<IdentityTestDbContext, T> read)
    {
        using var scope = _host!.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<IdentityTestDbContext>());
    }

    private Task<HttpResponseMessage> PostAsync(string path, object body) => _client.PostAsJsonAsync($"/api/auth/{path}", body);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync());

    private static async Task<string> MessageAsync(HttpResponseMessage response) =>
        (await JsonAsync(response)).GetProperty("message").GetString()!;

    private static async Task<string[]> ErrorFieldsAsync(HttpResponseMessage response) =>
        (await JsonAsync(response)).GetProperty("errors").EnumerateObject().Select(p => p.Name).Order().ToArray();

    private async Task<(string Token, string RefreshToken)> LoginAsync(string id = "u1", string password = Password)
    {
        var json = await JsonAsync(await PostAsync("login", new { email = $"{id}@example.invalid", password }));
        return (json.GetProperty("token").GetString()!, json.GetProperty("refreshToken").GetString()!);
    }

    // Login

    [Fact]
    public async Task Login_gives_a_token_for_the_user_and_saves_a_refresh_token()
    {
        await StartAsync();
        await UserAsync();

        var response = await PostAsync("login", new { email = "u1@example.invalid", password = Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(json.GetProperty("token").GetString());
        Assert.Equal("u1", jwt.Subject);
        Assert.False(string.IsNullOrEmpty(json.GetProperty("refreshToken").GetString()));
        Assert.Equal(1, Db(db => db.RefreshTokens.Count(t => t.UserId == "u1" && t.Revoked == null)));
    }

    [Fact]
    public async Task Login_with_a_wrong_password_is_refused_and_counted()
    {
        await StartAsync();
        await UserAsync();

        var response = await PostAsync("login", new { email = "u1@example.invalid", password = "Wrong1234" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Invalid email or password.", await MessageAsync(response));
        Assert.Equal(AuthErrorCodes.InvalidCredentials, await ErrorJson.CodeAsync(response));
        Assert.Equal(1, Db(db => db.Users.Single().AccessFailedCount));
        Assert.Equal(0, Db(db => db.RefreshTokens.Count()));
    }

    [Fact]
    public async Task Login_for_an_unknown_email_gets_the_same_answer()
    {
        await StartAsync();

        var response = await PostAsync("login", new { email = "ghost@example.invalid", password = Password });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Invalid email or password.", await MessageAsync(response));
        Assert.Equal(AuthErrorCodes.InvalidCredentials, await ErrorJson.CodeAsync(response));
    }

    [Fact]
    public async Task Login_for_an_inactive_user_gets_the_same_answer_and_tries_no_password()
    {
        await StartAsync(o => o.IsActive = u => !u.IsDeleted);
        await UserAsync(deleted: true);

        var response = await PostAsync("login", new { email = "u1@example.invalid", password = Password });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Invalid email or password.", await MessageAsync(response));
        Assert.Equal(AuthErrorCodes.InvalidCredentials, await ErrorJson.CodeAsync(response));
        Assert.Equal(0, Db(db => db.Users.Single().AccessFailedCount));
    }

    [Fact]
    public async Task Login_locks_after_five_wrong_passwords_even_for_the_right_one()
    {
        await StartAsync();
        await UserAsync();
        for (var i = 0; i < 5; i++)
            await PostAsync("login", new { email = "u1@example.invalid", password = "Wrong1234" });

        var response = await PostAsync("login", new { email = "u1@example.invalid", password = Password });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Too many failed attempts. This login is temporarily locked, try again later.", await MessageAsync(response));
        Assert.Equal(AuthErrorCodes.LockedOut, await ErrorJson.CodeAsync(response));
    }

    [Fact]
    public async Task A_lockout_from_failed_logins_lasts_30_minutes()
    {
        await StartAsync();
        await UserAsync();
        for (var i = 0; i < 5; i++)
            await PostAsync("login", new { email = "u1@example.invalid", password = "Wrong1234" });

        _time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
        var early = await PostAsync("login", new { email = "u1@example.invalid", password = Password });
        _time.Advance(TimeSpan.FromSeconds(2));
        var late = await PostAsync("login", new { email = "u1@example.invalid", password = Password });

        Assert.Equal(HttpStatusCode.Unauthorized, early.StatusCode);
        Assert.Equal(AuthErrorCodes.LockedOut, await ErrorJson.CodeAsync(early));
        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
    }

    [Theory]
    [InlineData(null, null, "Email=required", "Password=required")]
    [InlineData("", " ", "Email=required", "Password=required")]
    [InlineData(" ", "x", "Email=required")]
    [InlineData("not-an-email", "", "Email=invalidEmail", "Password=required")]
    [InlineData("@example.invalid", "x", "Email=invalidEmail")]
    [InlineData("u1@", "x", "Email=invalidEmail")]
    [InlineData("a@b@c", "x", "Email=invalidEmail")]
    public async Task Login_with_missing_or_malformed_fields_is_a_validation_problem_with_a_code_for_each_message(string? email, string? password, params string[] codes)
    {
        await StartAsync();

        var response = await PostAsync("login", new { email, password });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(codes, await ErrorJson.FieldCodesAsync(response));
        Assert.Empty(await ErrorJson.LimitsAsync(response));
    }

    [Fact]
    public async Task Field_errors_keep_their_English_messages()
    {
        await StartAsync();

        var response = await PostAsync("login", new { email = "nope" });

        Assert.Equal(["Not a valid email address."], await ErrorJson.MessagesAsync(response, "Email"));
        Assert.Equal(["Required."], await ErrorJson.MessagesAsync(response, "Password"));
    }

    [Fact]
    public async Task Without_password_sign_in_only_refresh_and_logout_are_mapped_and_no_emails_are_needed()
    {
        await StartAsync(o => o.PasswordSignIn = false, services: s => s.RemoveAll<IAuthEmails<IdentityTestUser>>());
        await UserAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync("login", new { email = "u1@example.invalid", password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync("request-password-reset", new { email = "u1@example.invalid" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync("reset-password", new { email = "u1@example.invalid", code = "123456", newPassword = "Password2" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("refresh-token", new { token = "not-a-jwt", refreshToken = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("logout", new { refreshToken = "unknown" })).StatusCode);
    }

    [Fact]
    public async Task The_prefix_can_be_changed()
    {
        await StartAsync(prefix: "/auth");
        await UserAsync();

        var response = await _client.PostAsJsonAsync("/auth/login", new { email = "u1@example.invalid", password = Password });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // Refresh

    [Fact]
    public async Task Refresh_rotates_the_refresh_token()
    {
        await StartAsync();
        await UserAsync();
        var (token, refreshToken) = await LoginAsync();

        var response = await PostAsync("refresh-token", new { token, refreshToken });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.NotEqual(refreshToken, json.GetProperty("refreshToken").GetString());
        Assert.Equal("u1", new JwtSecurityTokenHandler().ReadJwtToken(json.GetProperty("token").GetString()).Subject);
        Assert.Equal(1, Db(db => db.RefreshTokens.Count(t => t.Revoked != null)));
    }

    [Fact]
    public async Task Refresh_with_a_token_this_app_did_not_sign_is_a_bad_request()
    {
        await StartAsync();

        var response = await PostAsync("refresh-token", new { token = "not.a.jwt", refreshToken = "x" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Invalid token", await MessageAsync(response));
        Assert.Equal(AuthErrorCodes.InvalidToken, await ErrorJson.CodeAsync(response));
    }

    [Fact]
    public async Task Refresh_for_a_user_that_is_gone_or_inactive_is_refused()
    {
        await StartAsync(o => o.IsActive = u => !u.IsDeleted);
        await UserAsync();
        var (token, refreshToken) = await LoginAsync();
        Db(db => { db.Users.Single().IsDeleted = true; return db.SaveChanges(); });

        var response = await PostAsync("refresh-token", new { token, refreshToken });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("User not found", await MessageAsync(response));
        Assert.Equal(AuthErrorCodes.UserNotFound, await ErrorJson.CodeAsync(response));
    }

    [Fact]
    public async Task Refresh_with_a_wrong_refresh_token_is_refused()
    {
        await StartAsync();
        await UserAsync();
        var (token, _) = await LoginAsync();

        var response = await PostAsync("refresh-token", new { token, refreshToken = "wrong" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Invalid or expired refresh token", await MessageAsync(response));
        Assert.Equal(AuthErrorCodes.InvalidRefreshToken, await ErrorJson.CodeAsync(response));
    }

    [Fact]
    public async Task Refresh_with_a_used_token_ends_every_session()
    {
        await StartAsync();
        await UserAsync();
        var (token, refreshToken) = await LoginAsync();
        await PostAsync("refresh-token", new { token, refreshToken });

        var replay = await PostAsync("refresh-token", new { token, refreshToken });

        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(0, Db(db => db.RefreshTokens.Count(t => t.Revoked == null)));
    }

    [Fact]
    public async Task Refresh_with_missing_fields_is_a_validation_problem()
    {
        await StartAsync();

        var response = await PostAsync("refresh-token", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(["RefreshToken", "Token"], await ErrorFieldsAsync(response));
        Assert.Equal(["RefreshToken=required", "Token=required"], await ErrorJson.FieldCodesAsync(response));
    }

    // Logout

    [Fact]
    public async Task Logout_deletes_the_refresh_token()
    {
        await StartAsync();
        await UserAsync();
        var (_, refreshToken) = await LoginAsync();

        var response = await PostAsync("logout", new { refreshToken });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(0, Db(db => db.RefreshTokens.Count()));
    }

    private sealed class SignedOutRecorder : ISignedOutHandler
    {
        public List<string> UserIds { get; } = [];

        public Task OnSignedOutAsync(string userId, CancellationToken cancellationToken)
        {
            UserIds.Add(userId);
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingSignedOutHandler : ISignedOutHandler
    {
        public Task OnSignedOutAsync(string userId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The handler failed.");
    }

    [Fact]
    public async Task Logout_runs_the_signed_out_handlers_only_for_a_live_token()
    {
        var recorder = new SignedOutRecorder();
        await StartAsync(services: s => s.AddSingleton<ISignedOutHandler>(recorder));
        await UserAsync();
        var (_, refreshToken) = await LoginAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("logout", new { refreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("logout", new { refreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("logout", new { refreshToken = "unknown" })).StatusCode);

        Assert.Equal(["u1"], recorder.UserIds);
    }

    [Fact]
    public async Task Logout_answers_204_and_runs_the_other_handlers_when_one_throws()
    {
        var recorder = new SignedOutRecorder();
        await StartAsync(services: s => s
            .AddSingleton<ISignedOutHandler>(new ThrowingSignedOutHandler())
            .AddSingleton<ISignedOutHandler>(recorder));
        await UserAsync();
        var (_, refreshToken) = await LoginAsync();

        var response = await PostAsync("logout", new { refreshToken });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(["u1"], recorder.UserIds);
        Assert.Equal(0, Db(db => db.RefreshTokens.Count()));
    }

    [Fact]
    public async Task Logout_without_a_token_is_a_validation_problem()
    {
        await StartAsync();

        var response = await PostAsync("logout", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(["RefreshToken"], await ErrorFieldsAsync(response));
        Assert.Equal(["RefreshToken=required"], await ErrorJson.FieldCodesAsync(response));
    }

    // Password reset

    [Fact]
    public async Task Requesting_a_reset_emails_a_code_and_stores_only_its_hash()
    {
        await StartAsync();
        await UserAsync();

        var response = await PostAsync("request-password-reset", new { email = "u1@example.invalid" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("If this email is registered, a reset code has been sent.", await MessageAsync(response));
        var (userId, code) = Assert.Single(_emails.Sent);
        Assert.Equal("u1", userId);
        Assert.Equal(VerificationCodes.Hash(code), Db(db => db.Users.Single().PasswordResetCodeHash));
    }

    [Fact]
    public async Task Requesting_a_reset_for_an_unknown_or_inactive_user_answers_the_same_and_sends_nothing()
    {
        await StartAsync(o => o.IsActive = u => !u.IsDeleted);
        await UserAsync(deleted: true);

        var unknown = await PostAsync("request-password-reset", new { email = "ghost@example.invalid" });
        var inactive = await PostAsync("request-password-reset", new { email = "u1@example.invalid" });

        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, inactive.StatusCode);
        Assert.Equal(await MessageAsync(unknown), await MessageAsync(inactive));
        Assert.Empty(_emails.Sent);
        Assert.Null(Db(db => db.Users.Single().PasswordResetCodeHash));
    }

    [Fact]
    public async Task Requesting_a_reset_with_a_malformed_email_is_a_validation_problem()
    {
        await StartAsync();

        var response = await PostAsync("request-password-reset", new { email = "nope" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(["Email=invalidEmail"], await ErrorJson.FieldCodesAsync(response));
    }

    // Spacing of reset codes

    private async Task<string> MessageOfRequestAsync(string id = "u1")
    {
        var response = await PostAsync("request-password-reset", new { email = $"{id}@example.invalid" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await MessageAsync(response);
    }

    [Fact]
    public async Task A_second_reset_request_inside_the_cooldown_sends_no_email_and_keeps_the_code()
    {
        await StartAsync();
        await UserAsync();
        var first = await MessageOfRequestAsync();
        var stored = Db(db => db.Users.Single().PasswordResetCodeHash);
        _time.Advance(TimeSpan.FromSeconds(59));

        var second = await MessageOfRequestAsync();

        Assert.Equal(first, second);
        Assert.Single(_emails.Sent);
        Assert.Equal(stored, Db(db => db.Users.Single().PasswordResetCodeHash));
    }

    [Fact]
    public async Task A_reset_request_after_the_cooldown_sends_a_new_code()
    {
        await StartAsync();
        await UserAsync();
        await MessageOfRequestAsync();
        _time.Advance(TimeSpan.FromMinutes(1));

        await MessageOfRequestAsync();

        Assert.Equal(2, _emails.Sent.Count);
        Assert.Equal(VerificationCodes.Hash(_emails.Sent[1].Code), Db(db => db.Users.Single().PasswordResetCodeHash));
    }

    [Fact]
    public async Task The_reset_code_cooldown_can_be_changed()
    {
        await StartAsync(configuration: new() { ["Jwt:ResetCodeCooldown"] = "00:05:00" });
        await UserAsync();
        await MessageOfRequestAsync();
        _time.Advance(TimeSpan.FromMinutes(4));
        await MessageOfRequestAsync();
        Assert.Single(_emails.Sent);

        _time.Advance(TimeSpan.FromMinutes(1));
        await MessageOfRequestAsync();

        Assert.Equal(2, _emails.Sent.Count);
    }

    [Fact]
    public async Task After_too_many_wrong_codes_a_new_code_is_issued_only_after_the_lock_time()
    {
        await StartAsync();
        await UserAsync();
        await MessageOfRequestAsync();
        var stored = Db(db => db.Users.Single().PasswordResetCodeHash);
        for (var i = 0; i < VerificationCodes.MaxAttempts; i++)
            await PostAsync("reset-password", new { email = "u1@example.invalid", code = "WRONG1", newPassword = "NewPassword2" });
        _time.Advance(PasswordResetCodes.LockDuration - TimeSpan.FromMinutes(1));

        var early = await MessageOfRequestAsync();

        Assert.Single(_emails.Sent);
        Assert.Equal(stored, Db(db => db.Users.Single().PasswordResetCodeHash));
        Assert.Equal(VerificationCodes.MaxAttempts, Db(db => db.Users.Single().PasswordResetAttempts));
        _time.Advance(TimeSpan.FromMinutes(2));

        var late = await MessageOfRequestAsync();

        Assert.Equal(early, late);
        Assert.Equal(2, _emails.Sent.Count);
        Assert.Equal(0, Db(db => db.Users.Single().PasswordResetAttempts));
    }

    [Fact]
    public async Task Every_reset_request_answers_the_same_for_unknown_cooling_down_and_locked_addresses()
    {
        await StartAsync();
        await UserAsync();
        var unknown = await PostAsync("request-password-reset", new { email = "ghost@example.invalid" });
        var issued = await PostAsync("request-password-reset", new { email = "u1@example.invalid" });
        var cooling = await PostAsync("request-password-reset", new { email = "u1@example.invalid" });
        for (var i = 0; i < VerificationCodes.MaxAttempts; i++)
            await PostAsync("reset-password", new { email = "u1@example.invalid", code = "WRONG1", newPassword = "NewPassword2" });
        _time.Advance(TimeSpan.FromMinutes(5));
        var locked = await PostAsync("request-password-reset", new { email = "u1@example.invalid" });

        var expected = await unknown.Content.ReadAsStringAsync();
        foreach (var response in new[] { issued, cooling, locked })
        {
            Assert.Equal(unknown.StatusCode, response.StatusCode);
            Assert.Equal(expected, await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task A_reset_request_for_an_address_with_a_longer_lived_code_sends_a_new_code()
    {
        await StartAsync();
        await UserAsync();
        using (var scope = _host!.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityTestUser>>();
            var user = (await users.FindByIdAsync("u1"))!;
            PasswordResetCodes.Issue(user, _time, TimeSpan.FromDays(7));
            await users.UpdateAsync(user);
        }
        _time.Advance(TimeSpan.FromMinutes(1));

        await MessageOfRequestAsync();

        var (_, code) = Assert.Single(_emails.Sent);
        Assert.Equal(VerificationCodes.Hash(code), Db(db => db.Users.Single().PasswordResetCodeHash));
        Assert.Equal(_time.GetUtcNow().UtcDateTime.Add(PasswordResetCodes.Lifetime), Db(db => db.Users.Single().PasswordResetCodeExpiration));
    }

    private async Task<string> CodeForAsync(string id = "u1")
    {
        await PostAsync("request-password-reset", new { email = $"{id}@example.invalid" });
        return _emails.Sent.Last().Code;
    }

    [Fact]
    public async Task Resetting_with_the_code_sets_the_password_and_ends_every_session()
    {
        await StartAsync();
        await UserAsync();
        await LoginAsync();
        await LoginAsync();
        var code = await CodeForAsync();

        var response = await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "NewPassword2" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Password reset successfully.", await MessageAsync(response));
        Assert.Equal(0, Db(db => db.RefreshTokens.Count(t => t.Revoked == null)));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("login", new { email = "u1@example.invalid", password = "NewPassword2" })).StatusCode);
        Assert.Null(Db(db => db.Users.Single().PasswordResetCodeHash));
    }

    [Fact]
    public async Task A_reset_lifts_the_lockout_from_failed_logins()
    {
        await StartAsync();
        await UserAsync();
        for (var i = 0; i < 5; i++)
            await PostAsync("login", new { email = "u1@example.invalid", password = "Wrong1234" });
        var code = await CodeForAsync();

        await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "NewPassword2" });

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("login", new { email = "u1@example.invalid", password = "NewPassword2" })).StatusCode);
    }

    [Fact]
    public async Task A_wrong_reset_code_whose_attempt_cannot_be_saved_answers_409_tryAgain()
    {
        await StartAsync();
        await UserAsync();
        await CodeForAsync();
        _lostRace.Active = true;

        var response = await PostAsync("reset-password", new { email = "u1@example.invalid", code = "WRONG1", newPassword = "NewPassword2" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(AuthErrorCodes.TryAgain, await ErrorJson.CodeAsync(response));
        Assert.Equal(0, Db(db => db.Users.Single().PasswordResetAttempts));
    }

    [Fact]
    public async Task A_right_reset_code_whose_password_cannot_be_saved_answers_409_tryAgain()
    {
        await StartAsync();
        await UserAsync();
        var code = await CodeForAsync();
        _lostRace.Active = true;

        var response = await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "NewPassword2" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(AuthErrorCodes.TryAgain, await ErrorJson.CodeAsync(response));
        _lostRace.Active = false;
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("login", new { email = "u1@example.invalid", password = Password })).StatusCode);
    }

    [Fact]
    public async Task A_reset_whose_completion_loses_on_the_stamp_still_ends_every_session_and_answers_409_tryAgain()
    {
        await StartAsync();
        await UserAsync();
        await LoginAsync();
        var code = await CodeForAsync();
        // The password save goes through, and another change to the user lands before the save that completes the reset.
        _stampChange.ChangeAfter(1);

        var response = await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "NewPassword2" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(AuthErrorCodes.TryAgain, await ErrorJson.CodeAsync(response));
        Assert.Equal(0, Db(db => db.RefreshTokens.Count(t => t.Revoked == null)));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("login", new { email = "u1@example.invalid", password = "NewPassword2" })).StatusCode);
    }

    [Fact]
    public async Task Parallel_wrong_reset_codes_never_get_more_invalidResetCode_answers_than_stored_attempts()
    {
        await StartAsync(fileDb: true);
        await UserAsync();
        await CodeForAsync();
        var invalid = 0;
        for (var round = 0; round < 30 && Db(db => db.Users.Single().PasswordResetAttempts) < VerificationCodes.MaxAttempts; round++)
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
                PostAsync("reset-password", new { email = "u1@example.invalid", code = $"WRONG{i}", newPassword = "NewPassword2" })));
            invalid += responses.Count(r => r.StatusCode == HttpStatusCode.BadRequest);
            Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.Conflict, HttpStatusCode.TooManyRequests }));
            Assert.True(invalid <= Db(db => db.Users.Single().PasswordResetAttempts));
        }

        Assert.Equal(VerificationCodes.MaxAttempts, Db(db => db.Users.Single().PasswordResetAttempts));
        var after = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            PostAsync("reset-password", new { email = "u1@example.invalid", code = $"LATE{i}", newPassword = "NewPassword2" })));
        Assert.All(after, r => Assert.Equal(HttpStatusCode.TooManyRequests, r.StatusCode));
    }

    [Fact]
    public async Task A_code_works_only_once()
    {
        await StartAsync();
        await UserAsync();
        var code = await CodeForAsync();
        await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "NewPassword2" });

        var again = await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "NewPassword3" });

        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }

    [Fact]
    public async Task A_wrong_code_is_refused_and_counted()
    {
        await StartAsync();
        await UserAsync();
        await CodeForAsync();

        var response = await PostAsync("reset-password", new { email = "u1@example.invalid", code = "WRONG1", newPassword = "NewPassword2" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Invalid or expired reset code.", await MessageAsync(response));
        Assert.Equal(AuthErrorCodes.InvalidResetCode, await ErrorJson.CodeAsync(response));
        Assert.Equal(1, Db(db => db.Users.Single().PasswordResetAttempts));
    }

    [Fact]
    public async Task After_five_wrong_codes_even_the_right_one_is_refused()
    {
        await StartAsync();
        await UserAsync();
        var code = await CodeForAsync();
        for (var i = 0; i < 5; i++)
            await PostAsync("reset-password", new { email = "u1@example.invalid", code = "WRONG1", newPassword = "NewPassword2" });

        var response = await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "NewPassword2" });

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("Too many attempts. Request a new reset code.", await MessageAsync(response));
        Assert.Equal(AuthErrorCodes.TooManyResetAttempts, await ErrorJson.CodeAsync(response));
    }

    [Fact]
    public async Task A_weak_password_is_a_validation_problem_and_keeps_the_code_and_sessions()
    {
        await StartAsync();
        await UserAsync();
        await LoginAsync();
        var code = await CodeForAsync();

        var weak = await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "short" });

        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Equal(["NewPassword=passwordTooShort,passwordRequiresDigit,passwordRequiresUpper"], await ErrorJson.FieldCodesAsync(weak));
        Assert.Equal(["NewPassword=8"], await ErrorJson.LimitsAsync(weak));
        Assert.Contains("Passwords must be at least 8 characters.", await ErrorJson.MessagesAsync(weak, "NewPassword"));
        Assert.Equal(1, Db(db => db.RefreshTokens.Count(t => t.Revoked == null)));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "NewPassword2" })).StatusCode);
    }

    [Fact]
    public async Task Resetting_for_an_unknown_or_inactive_user_is_refused_like_a_wrong_code()
    {
        await StartAsync(o => o.IsActive = u => !u.IsDeleted);
        await UserAsync();
        var code = await CodeForAsync();
        Db(db => { db.Users.Single().IsDeleted = true; return db.SaveChanges(); });

        var inactive = await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "NewPassword2" });
        var unknown = await PostAsync("reset-password", new { email = "ghost@example.invalid", code, newPassword = "NewPassword2" });

        Assert.Equal(HttpStatusCode.BadRequest, inactive.StatusCode);
        Assert.Equal("Invalid or expired reset code.", await MessageAsync(inactive));
        Assert.Equal(AuthErrorCodes.InvalidResetCode, await ErrorJson.CodeAsync(inactive));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("Invalid or expired reset code.", await MessageAsync(unknown));
        Assert.Equal(AuthErrorCodes.InvalidResetCode, await ErrorJson.CodeAsync(unknown));
    }

    [Fact]
    public async Task A_password_without_a_lowercase_letter_has_its_own_code_and_no_limit()
    {
        await StartAsync();
        await UserAsync();
        var code = await CodeForAsync();

        var weak = await PostAsync("reset-password", new { email = "u1@example.invalid", code, newPassword = "PASSWORD12" });

        Assert.Equal(["NewPassword=passwordRequiresLower"], await ErrorJson.FieldCodesAsync(weak));
        Assert.Empty(await ErrorJson.LimitsAsync(weak));
    }

    [Fact]
    public async Task Resetting_with_missing_fields_is_a_validation_problem()
    {
        await StartAsync();

        var response = await PostAsync("reset-password", new { email = "u1@example.invalid" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(["Code=required", "NewPassword=required"], await ErrorJson.FieldCodesAsync(response));
    }

    // The app here signs everyone in by default, as an app with a fallback policy does, so only the endpoints' own opt-out lets the calls through.
    [Fact]
    public async Task Every_endpoint_is_anonymous_and_a_post()
    {
        await StartAsync(signInByDefault: true);
        await UserAsync();

        var login = await PostAsync("login", new { email = "u1@example.invalid", password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var json = await JsonAsync(login);
        var refresh = await PostAsync("refresh-token", new { token = json.GetProperty("token").GetString(), refreshToken = json.GetProperty("refreshToken").GetString() });
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var refreshToken = (await JsonAsync(refresh)).GetProperty("refreshToken").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("logout", new { refreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("request-password-reset", new { email = "u1@example.invalid" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("reset-password", new { email = "u1@example.invalid", code = "WRONG1", newPassword = "NewPassword2" })).StatusCode);

        // A signed-in caller, so the fallback policy does not answer the GET first.
        foreach (var path in new[] { "login", "refresh-token", "logout", "request-password-reset", "reset-password" })
        {
            using var get = new HttpRequestMessage(HttpMethod.Get, $"/api/auth/{path}");
            get.Headers.Add("X-Test-User", "u1");
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _client.SendAsync(get)).StatusCode);
        }
    }
}
