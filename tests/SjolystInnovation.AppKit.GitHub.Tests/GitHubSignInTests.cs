using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using SjolystInnovation.AppKit.Auth;
using Xunit;

namespace SjolystInnovation.AppKit.GitHub.Tests;

public class GitHubTestUser : IdentityUser, IPasswordResetUser
{
    public string? PasswordResetCodeHash { get; set; }
    public DateTime? PasswordResetCodeExpiration { get; set; }
    public int PasswordResetAttempts { get; set; }

    public string? GitHubLogin { get; set; }
}

public class GitHubTestDbContext(DbContextOptions<GitHubTestDbContext> options)
    : IdentityDbContext<GitHubTestUser>(options), IAuthDbContext
{
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.AddAppKitRefreshTokens<GitHubTestUser>();
    }
}

public sealed class GitHubSignInTests : IAsyncDisposable
{
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public string ExchangeBody { get; set; } =
            """{"access_token":"ghu_first","refresh_token":"ghr_first","expires_in":28800,"refresh_token_expires_in":15897600,"token_type":"bearer"}""";

        public string UserBody { get; set; } = """{"id":42,"login":"octo","name":"Octo Cat","email":"octo@example.com"}""";

        public string EmailsBody { get; set; } = """[{"email":"octo@example.com","primary":true,"verified":true}]""";

        public bool TimeOut { get; set; }

        /// <summary>The path the API is served under, such as <c>/api/v3</c> on GitHub Enterprise Server.</summary>
        public string ApiPath { get; set; } = string.Empty;

        public string? ExchangeForm { get; private set; }

        public HttpRequestMessage? ExchangeRequest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (TimeOut)
                throw new TaskCanceledException("The request timed out.");
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/login/oauth/access_token")
            {
                ExchangeForm = await request.Content!.ReadAsStringAsync(cancellationToken);
                ExchangeRequest = request;
                return Json(ExchangeBody);
            }
            if (request.Method == HttpMethod.Get && path == ApiPath + "/user")
                return Json(UserBody);
            if (request.Method == HttpMethod.Get && path == ApiPath + "/user/emails")
                return Json(EmailsBody);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    private static readonly object ValidBody = new { code = "abc", codeVerifier = "verifier", redirectUri = "https://app.example/callback" };

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly FakeGitHub _github = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["GitHub:ApiUrl"] = "https://api.github.test",
        ["GitHub:WebUrl"] = "https://github.test",
    };
    private Action<GitHubTestUser, GitHubUser>? _updateUser = (u, g) => u.GitHubLogin = g.Login;
    private IHost? _host;
    private HttpClient _client = default!;

    public GitHubSignInTests() => _connection.Open();

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        await _connection.DisposeAsync();
    }

    private async Task StartAsync(params long[] allowed)
    {
        _host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:Key"] = "github-test-signing-key-0123456789abcdef",
                    ["Jwt:Issuer"] = "appkit",
                    ["GitHub:ClientId"] = "client-id",
                    ["GitHub:ClientSecret"] = "client-secret",
                }.Concat(_settings).Concat(allowed.Select((id, i) => KeyValuePair.Create<string, string?>($"GitHub:AllowedUserIds:{i}", id.ToString(System.Globalization.CultureInfo.InvariantCulture))))))
                .ConfigureServices((context, s) =>
                {
                    s.AddDbContext<GitHubTestDbContext>(o => o.UseSqlite(_connection));
                    s.AddAppKitIdentity<GitHubTestUser, GitHubTestDbContext>();
                    s.AddAppKitAuth<GitHubTestDbContext>(context.Configuration.GetSection("Jwt"));
                    s.AddSingleton<IAuthEmails<GitHubTestUser>>(new NoEmails());
                    s.AddSingleton<TimeProvider>(_time);
                    s.AddAppKitGitHubSignIn(context.Configuration.GetSection("GitHub"), g => new GitHubTestUser { GitHubLogin = g.Login },
                        _updateUser);
                    s.AddHttpClient<GitHubOAuthClient>().ConfigurePrimaryHttpMessageHandler(() => _github);
                    s.AddRouting();
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapAppKitAuth<GitHubTestUser, GitHubTestDbContext>()
                        .MapAppKitExternalSignIn<GitHubTestUser, GitHubTestDbContext>());
                }))
            .Build();
        using (var scope = _host.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<GitHubTestDbContext>().Database.EnsureCreated();
        await _host.StartAsync();
        _client = _host.GetTestClient();
    }

    private sealed class NoEmails : IAuthEmails<GitHubTestUser>
    {
        public Task SendPasswordResetAsync(GitHubTestUser user, string code, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendInviteAsync(GitHubTestUser user, string code, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private Task<HttpResponseMessage> SignInAsync() => _client.PostAsJsonAsync("/api/auth/external/github", ValidBody);

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        var json = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        return json.GetProperty("code").GetString();
    }

    private async Task<T> WithScopeAsync<T>(Func<UserManager<GitHubTestUser>, Task<T>> action)
    {
        using var scope = _host!.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<UserManager<GitHubTestUser>>());
    }

    private string Unprotect(string value) =>
        _host!.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("SjolystInnovation.AppKit.GitHub.Tokens").Unprotect(value);

    private Task<int> UserCountAsync() => WithScopeAsync(u => u.Users.CountAsync());

    private Task<string?> TokenAsync(string name) => WithScopeAsync(async users =>
    {
        var user = (await users.FindByLoginAsync("GitHub", "42"))!;
        return await users.GetAuthenticationTokenAsync(user, "GitHub", name);
    });

    [Fact]
    public async Task First_sign_in_creates_the_user_links_github_and_stores_encrypted_tokens()
    {
        await StartAsync(42);

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = await WithScopeAsync(u => u.FindByLoginAsync("GitHub", "42"));
        Assert.NotNull(user);
        Assert.Equal("octo@example.com", user.Email);
        Assert.Equal("octo@example.com", user.UserName);
        Assert.True(user.EmailConfirmed);
        var access = await TokenAsync("access_token");
        var refresh = await TokenAsync("refresh_token");
        Assert.NotEqual("ghu_first", access);
        Assert.NotEqual("ghr_first", refresh);
        Assert.Equal("ghu_first", Unprotect(access!));
        Assert.Equal("ghr_first", Unprotect(refresh!));
        Assert.Equal("2026-12-20T20:00:00.0000000Z", await TokenAsync("access_token_expires_at"));
        Assert.Equal("2027-06-22T12:00:00.0000000Z", await TokenAsync("refresh_token_expires_at"));
    }

    [Fact]
    public async Task Sign_in_stores_the_sign_in_time()
    {
        await StartAsync(42);

        Assert.Equal(HttpStatusCode.OK, (await SignInAsync()).StatusCode);

        Assert.Equal("2026-12-20T12:00:00.0000000Z", await TokenAsync("signed_in_at"));
    }

    [Fact]
    public async Task Second_sign_in_finds_the_linked_user_and_replaces_tokens()
    {
        await StartAsync(42);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync()).StatusCode);
        _github.ExchangeBody = """{"access_token":"ghu_second","refresh_token":"ghr_second","expires_in":28800,"refresh_token_expires_in":15897600}""";

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, await UserCountAsync());
        Assert.Equal("ghu_second", Unprotect((await TokenAsync("access_token"))!));
        Assert.Equal("ghr_second", Unprotect((await TokenAsync("refresh_token"))!));
    }

    [Fact]
    public async Task Logout_removes_the_github_tokens()
    {
        await StartAsync(42);
        var signIn = JsonElement.Parse(await (await SignInAsync()).Content.ReadAsStringAsync());

        var response = await _client.PostAsJsonAsync("/api/auth/logout", new { refreshToken = signIn.GetProperty("refreshToken").GetString() });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        foreach (var name in new[] { "access_token", "refresh_token", "access_token_expires_at", "refresh_token_expires_at", "signed_in_at" })
            Assert.Null(await TokenAsync(name));
    }

    [Fact]
    public async Task Logout_of_a_password_only_user_writes_nothing()
    {
        await StartAsync(42);
        await WithScopeAsync(async users =>
        {
            var user = new GitHubTestUser { UserName = "pw@example.com", Email = "pw@example.com" };
            Assert.True((await users.CreateAsync(user, "Password1")).Succeeded);
            return user.Id;
        });
        var login = JsonElement.Parse(await (await _client.PostAsJsonAsync("/api/auth/login", new { email = "pw@example.com", password = "Password1" })).Content.ReadAsStringAsync());
        var before = await WithScopeAsync(async u => (await u.FindByEmailAsync("pw@example.com"))!.ConcurrencyStamp);

        var response = await _client.PostAsJsonAsync("/api/auth/logout", new { refreshToken = login.GetProperty("refreshToken").GetString() });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(before, await WithScopeAsync(async u => (await u.FindByEmailAsync("pw@example.com"))!.ConcurrencyStamp));
    }

    [Fact]
    public async Task Every_sign_in_updates_the_user_from_the_github_profile()
    {
        await StartAsync(42);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync()).StatusCode);
        _github.UserBody = """{"id":42,"login":"octo-renamed","name":"Octo Cat"}""";

        Assert.Equal(HttpStatusCode.OK, (await SignInAsync()).StatusCode);

        var user = await WithScopeAsync(u => u.FindByLoginAsync("GitHub", "42"));
        Assert.Equal("octo-renamed", user!.GitHubLogin);
    }

    [Fact]
    public async Task Locked_user_gets_no_new_github_tokens()
    {
        await StartAsync(42);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync()).StatusCode);
        await WithScopeAsync(async users =>
        {
            var user = (await users.FindByLoginAsync("GitHub", "42"))!;
            Assert.True((await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1))).Succeeded);
            return true;
        });
        _github.ExchangeBody = """{"access_token":"ghu_second","refresh_token":"ghr_second","expires_in":28800,"refresh_token_expires_in":15897600}""";

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("lockedOut", await ErrorCodeAsync(response));
        Assert.Equal("ghu_first", Unprotect((await TokenAsync("access_token"))!));
        Assert.Equal("ghr_first", Unprotect((await TokenAsync("refresh_token"))!));
        _github.UserBody = """{"id":42,"login":"octo-renamed","name":"Octo Cat"}""";
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync()).StatusCode);
        var stored = await WithScopeAsync(u => u.FindByLoginAsync("GitHub", "42"));
        Assert.Equal("octo", stored!.GitHubLogin);
    }

    [Fact]
    public async Task Failed_profile_update_gives_400_and_no_tokens()
    {
        _updateUser = (_, _) => throw new InvalidOperationException("The profile could not be applied.");
        await StartAsync(42);

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("externalSignInFailed", await ErrorCodeAsync(response));
        using var scope = _host!.Services.CreateScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<GitHubTestDbContext>().RefreshTokens.CountAsync());
        Assert.Null(await TokenAsync("access_token"));
        Assert.Null(await TokenAsync("refresh_token"));
    }

    [Fact]
    public async Task Sign_in_works_without_update_user()
    {
        _updateUser = null;
        await StartAsync(42);

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = await WithScopeAsync(u => u.FindByLoginAsync("GitHub", "42"));
        Assert.Equal("octo", user!.GitHubLogin);
        Assert.Equal("ghu_first", Unprotect((await TokenAsync("access_token"))!));
    }

    [Fact]
    public async Task Enterprise_server_api_path_is_kept()
    {
        _settings["GitHub:ApiUrl"] = "https://ghe.test/api/v3";
        _settings["GitHub:WebUrl"] = "https://ghe.test";
        _github.ApiPath = "/api/v3";
        await StartAsync(42);

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://ghe.test/login/oauth/access_token", _github.ExchangeRequest!.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Code_exchange_error_in_a_200_body_fails()
    {
        await StartAsync(42);
        _github.ExchangeBody = """{"error":"bad_verification_code","error_description":"The code passed is incorrect or expired."}""";

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("externalSignInFailed", await ErrorCodeAsync(response));
        Assert.Equal(0, await UserCountAsync());
    }

    [Fact]
    public async Task User_not_on_the_allowlist_is_refused()
    {
        await StartAsync(7);

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("notAllowed", await ErrorCodeAsync(response));
        Assert.Equal(0, await UserCountAsync());
    }

    [Fact]
    public async Task Empty_allowlist_refuses_everyone()
    {
        await StartAsync();

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("notAllowed", await ErrorCodeAsync(response));
        Assert.Equal(0, await UserCountAsync());
    }

    [Fact]
    public async Task Email_comes_from_the_primary_verified_address_not_the_profile()
    {
        await StartAsync(42);
        _github.UserBody = """{"id":42,"login":"octo","name":null,"email":"profile@example.com"}""";
        _github.EmailsBody = """
            [{"email":"other@example.com","primary":false,"verified":true},
             {"email":"unverified@example.com","primary":false,"verified":false},
             {"email":"primary@example.com","primary":true,"verified":true}]
            """;

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = await WithScopeAsync(u => u.FindByLoginAsync("GitHub", "42"));
        Assert.Equal("primary@example.com", user!.Email);
    }

    [Fact]
    public async Task No_primary_verified_email_is_refused()
    {
        await StartAsync(42);
        _github.UserBody = """{"id":42,"login":"octo","name":null,"email":null}""";
        _github.EmailsBody = """
            [{"email":"primary@example.com","primary":true,"verified":false},
             {"email":"other@example.com","primary":false,"verified":true}]
            """;

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("emailUnavailable", await ErrorCodeAsync(response));
        Assert.Equal(0, await UserCountAsync());
    }

    [Fact]
    public async Task Existing_local_user_with_the_same_email_is_not_linked()
    {
        await StartAsync(42);
        var local = new GitHubTestUser { UserName = "octo@example.com", Email = "octo@example.com" };
        Assert.True((await WithScopeAsync(u => u.CreateAsync(local, "Passw0rdPassw0rd"))).Succeeded);

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("emailTaken", await ErrorCodeAsync(response));
        Assert.Null(await WithScopeAsync(u => u.FindByLoginAsync("GitHub", "42")));
        Assert.Equal(1, await UserCountAsync());
    }

    [Fact]
    public async Task GitHub_timeout_fails_without_a_server_error()
    {
        await StartAsync(42);
        _github.TimeOut = true;

        var response = await SignInAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("externalSignInFailed", await ErrorCodeAsync(response));
        Assert.Equal(0, await UserCountAsync());
    }

    [Fact]
    public async Task Exchange_sends_the_pkce_verifier_and_redirect_uri()
    {
        await StartAsync(42);

        await SignInAsync();

        var form = System.Web.HttpUtility.ParseQueryString(_github.ExchangeForm!);
        Assert.Equal("verifier", form["code_verifier"]);
        Assert.Equal("https://app.example/callback", form["redirect_uri"]);
        Assert.Equal("client-id", form["client_id"]);
        Assert.Equal("client-secret", form["client_secret"]);
        Assert.Equal("abc", form["code"]);
        Assert.Contains(_github.ExchangeRequest!.Headers.Accept, a => a.MediaType == "application/json");
    }
}
