using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace SjolystInnovation.AppKit.GitHub.Tests;

public class GitHubTokenTestDbContext(DbContextOptions<GitHubTokenTestDbContext> options)
    : IdentityDbContext<GitHubTestUser>(options);

public sealed class GitHubUserTokensTests : IAsyncDisposable
{
    private sealed class FakeGitHub : HttpMessageHandler
    {
        private int _calls;

        public string RefreshBody { get; set; } =
            """{"access_token":"ghu_new","refresh_token":"ghr_new","expires_in":28800,"refresh_token_expires_in":15897600}""";

        public int Calls => _calls;

        /// <summary>Answers for the next calls, in order. After that RefreshBody answers with 200.</summary>
        public Queue<(HttpStatusCode Status, string Body)> Script { get; } = new();

        /// <summary>Runs while GitHub is answering, to simulate another process.</summary>
        public Func<Task>? DuringRequest { get; set; }

        public string? Form { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri!.AbsolutePath != "/login/oauth/access_token")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            Interlocked.Increment(ref _calls);
            Form = await request.Content!.ReadAsStringAsync(cancellationToken);
            await Task.Delay(100, cancellationToken);
            if (DuringRequest is { } during)
                await during();
            var (status, body) = Script.TryDequeue(out var next) ? next : (HttpStatusCode.OK, RefreshBody);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly FakeGitHub _github = new();
    private readonly FakeTimeProvider _time = new(Now);
    private ServiceProvider _services = default!;
    private string _userId = default!;

    public GitHubUserTokensTests() => _connection.Open();

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task StartAsync(DateTimeOffset accessExpires, DateTimeOffset? refreshExpires = null,
        TimeSpan? maxAge = null, DateTimeOffset? signedIn = null, bool noSignedIn = false, long allowed = 42)
    {
        var settings = new Dictionary<string, string?>
        {
            ["GitHub:ClientId"] = "client-id",
            ["GitHub:ClientSecret"] = "client-secret",
            ["GitHub:ApiUrl"] = "https://api.github.test",
            ["GitHub:WebUrl"] = "https://github.test",
            ["GitHub:AllowedUserIds:0"] = allowed.ToString(CultureInfo.InvariantCulture),
        };
        if (maxAge is { } cap)
            settings["GitHub:TokenMaxAge"] = cap.ToString("c", CultureInfo.InvariantCulture);
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddDbContext<GitHubTokenTestDbContext>(o => o.UseSqlite(_connection));
        s.AddIdentityCore<GitHubTestUser>().AddEntityFrameworkStores<GitHubTokenTestDbContext>();
        s.AddSingleton<TimeProvider>(_time);
        s.AddAppKitGitHubSignIn(config.GetSection("GitHub"), g => new GitHubTestUser());
        s.AddHttpClient<GitHubOAuthClient>().ConfigurePrimaryHttpMessageHandler(() => _github);
        _services = s.BuildServiceProvider();

        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<GitHubTokenTestDbContext>().Database.EnsureCreated();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<GitHubTestUser>>();
        var user = new GitHubTestUser { UserName = "octo@example.com", Email = "octo@example.com" };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        Assert.True((await users.AddLoginAsync(user, new UserLoginInfo("GitHub", "42", "GitHub"))).Succeeded);
        _userId = user.Id;
        var protector = Protector();
        await SetAsync(users, user, "access_token", protector.Protect("ghu_old"));
        await SetAsync(users, user, "refresh_token", protector.Protect("ghr_old"));
        await SetAsync(users, user, "access_token_expires_at", Iso(accessExpires));
        if (refreshExpires is { } r)
            await SetAsync(users, user, "refresh_token_expires_at", Iso(r));
        if (!noSignedIn)
            await SetAsync(users, user, "signed_in_at", Iso(signedIn ?? Now.AddMinutes(-10)));
    }

    private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static async Task SetAsync(UserManager<GitHubTestUser> users, GitHubTestUser user, string name, string value) =>
        Assert.True((await users.SetAuthenticationTokenAsync(user, "GitHub", name, value)).Succeeded);

    private IDataProtector Protector() =>
        _services.GetRequiredService<IDataProtectionProvider>().CreateProtector("SjolystInnovation.AppKit.GitHub.Tokens");

    private async Task<string?> GetAsync(string? userId = null)
    {
        using var scope = _services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IGitHubUserTokens>()
            .GetAccessTokenAsync(userId ?? _userId, CancellationToken.None);
    }

    private async Task<string?> StoredAsync(string name)
    {
        using var scope = _services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<GitHubTestUser>>();
        var user = (await users.FindByIdAsync(_userId))!;
        return await users.GetAuthenticationTokenAsync(user, "GitHub", name);
    }

    [Fact]
    public async Task Valid_token_is_returned_without_a_refresh()
    {
        await StartAsync(Now.AddHours(1), Now.AddDays(100));

        Assert.Equal("ghu_old", await GetAsync());
        Assert.Equal(0, _github.Calls);
    }

    [Fact]
    public async Task Token_near_expiry_is_refreshed_and_the_new_refresh_token_is_stored()
    {
        await StartAsync(Now.AddMinutes(2), Now.AddDays(100));

        Assert.Equal("ghu_new", await GetAsync());

        Assert.Equal(1, _github.Calls);
        Assert.Contains("grant_type=refresh_token", _github.Form);
        Assert.Contains("refresh_token=ghr_old", _github.Form);
        Assert.Equal("ghu_new", Protector().Unprotect((await StoredAsync("access_token"))!));
        Assert.Equal("ghr_new", Protector().Unprotect((await StoredAsync("refresh_token"))!));
        Assert.Equal("2026-12-20T20:00:00.0000000Z", await StoredAsync("access_token_expires_at"));
    }

    [Fact]
    public async Task Rejected_refresh_token_removes_the_stored_tokens()
    {
        await StartAsync(Now.AddMinutes(2), Now.AddDays(100));
        _github.RefreshBody = """{"error":"bad_refresh_token"}""";

        Assert.Null(await GetAsync());

        Assert.Null(await StoredAsync("access_token"));
        Assert.Null(await StoredAsync("refresh_token"));
        Assert.Null(await StoredAsync("access_token_expires_at"));
    }

    [Fact]
    public async Task Transient_refresh_failure_keeps_tokens_and_the_next_call_refreshes()
    {
        await StartAsync(Now.AddMinutes(2), Now.AddDays(100));
        _github.Script.Enqueue((HttpStatusCode.InternalServerError, "{}"));

        Assert.Null(await GetAsync());

        Assert.Equal("ghu_old", Protector().Unprotect((await StoredAsync("access_token"))!));
        Assert.Equal("ghr_old", Protector().Unprotect((await StoredAsync("refresh_token"))!));
        Assert.Equal("ghu_new", await GetAsync());
        Assert.Equal(2, _github.Calls);
    }

    [Fact]
    public async Task Rejected_refresh_after_another_process_rotated_keeps_the_new_tokens()
    {
        await StartAsync(Now.AddMinutes(2), Now.AddDays(100));
        _github.RefreshBody = """{"error":"bad_refresh_token"}""";
        _github.DuringRequest = async () =>
        {
            using var scope = _services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<GitHubTestUser>>();
            var user = (await users.FindByIdAsync(_userId))!;
            await SetAsync(users, user, "access_token", Protector().Protect("ghu_other"));
            await SetAsync(users, user, "refresh_token", Protector().Protect("ghr_other"));
            await SetAsync(users, user, "access_token_expires_at", Iso(Now.AddHours(8)));
        };

        Assert.Equal("ghu_other", await GetAsync());

        Assert.Equal("ghr_other", Protector().Unprotect((await StoredAsync("refresh_token"))!));
    }

    [Fact]
    public async Task Missing_access_token_is_refreshed_with_the_refresh_token()
    {
        await StartAsync(Now.AddHours(1), Now.AddDays(100));
        using (var scope = _services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<GitHubTestUser>>();
            var user = (await users.FindByIdAsync(_userId))!;
            await users.RemoveAuthenticationTokenAsync(user, "GitHub", "access_token");
        }

        Assert.Equal("ghu_new", await GetAsync());
    }

    [Fact]
    public async Task Parallel_calls_share_one_refresh()
    {
        await StartAsync(Now.AddMinutes(2), Now.AddDays(100));

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => GetAsync())));

        Assert.All(results, r => Assert.Equal("ghu_new", r));
        Assert.Equal(1, _github.Calls);
    }

    [Fact]
    public async Task Expired_refresh_token_returns_null_without_calling_github()
    {
        await StartAsync(Now.AddMinutes(-1), Now.AddDays(-1));

        Assert.Null(await GetAsync());
        Assert.Equal(0, _github.Calls);
    }

    [Fact]
    public async Task Tokens_past_the_max_age_are_removed_without_calling_github()
    {
        await StartAsync(Now.AddMinutes(2), Now.AddDays(100), maxAge: TimeSpan.FromHours(1), signedIn: Now.AddHours(-2));

        Assert.Null(await GetAsync());

        Assert.Equal(0, _github.Calls);
        await AssertNoTokensAsync();
    }

    [Fact]
    public async Task Missing_sign_in_time_counts_as_past_the_max_age()
    {
        await StartAsync(Now.AddHours(1), Now.AddDays(100), maxAge: TimeSpan.FromHours(1), noSignedIn: true);

        Assert.Null(await GetAsync());

        await AssertNoTokensAsync();
    }

    [Fact]
    public async Task Tokens_inside_the_max_age_are_used()
    {
        await StartAsync(Now.AddMinutes(2), Now.AddDays(100), maxAge: TimeSpan.FromHours(1), signedIn: Now.AddMinutes(-30));

        Assert.Equal("ghu_new", await GetAsync());
        Assert.NotNull(await StoredAsync("refresh_token"));
    }

    [Fact]
    public async Task Without_a_max_age_old_sign_ins_keep_their_tokens()
    {
        await StartAsync(Now.AddHours(1), Now.AddDays(100), signedIn: Now.AddDays(-90));

        Assert.Equal("ghu_old", await GetAsync());
    }

    [Fact]
    public async Task Remove_tokens_deletes_every_stored_github_token()
    {
        await StartAsync(Now.AddHours(1), Now.AddDays(100));

        using (var scope = _services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IGitHubUserTokens>().RemoveTokensAsync(_userId, CancellationToken.None);

        await AssertNoTokensAsync();
    }

    private async Task AssertNoTokensAsync()
    {
        foreach (var name in new[] { "access_token", "refresh_token", "access_token_expires_at", "refresh_token_expires_at", "signed_in_at" })
            Assert.Null(await StoredAsync(name));
    }

    [Fact]
    public async Task Tokens_of_a_github_user_no_longer_allowed_are_removed()
    {
        await StartAsync(Now.AddHours(1), Now.AddDays(100), allowed: 7);

        Assert.Null(await GetAsync());

        Assert.Equal(0, _github.Calls);
        await AssertNoTokensAsync();
    }

    [Fact]
    public async Task Unreadable_access_token_expiry_counts_as_expired()
    {
        await StartAsync(Now.AddHours(1), Now.AddDays(100));
        using (var scope = _services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<GitHubTestUser>>();
            await SetAsync(users, (await users.FindByIdAsync(_userId))!, "access_token_expires_at", "not a time");
        }

        Assert.Equal("ghu_new", await GetAsync());
        Assert.Equal(1, _github.Calls);
    }

    [Fact]
    public async Task Cancelled_caller_during_a_refresh_throws()
    {
        await StartAsync(Now.AddMinutes(2), Now.AddDays(100));
        using var cancel = new CancellationTokenSource();
        _github.DuringRequest = () =>
        {
            cancel.Cancel();
            return Task.CompletedTask;
        };

        using var scope = _services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<IGitHubUserTokens>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tokens.GetAccessTokenAsync(_userId, cancel.Token));
        Assert.Equal("ghr_old", Protector().Unprotect((await StoredAsync("refresh_token"))!));
    }

    [Fact]
    public async Task User_without_github_tokens_gets_null_and_nothing_is_written()
    {
        await StartAsync(Now.AddHours(1));
        string id, before;
        using (var scope = _services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<GitHubTestUser>>();
            var user = new GitHubTestUser { UserName = "pw@example.com", Email = "pw@example.com" };
            Assert.True((await users.CreateAsync(user)).Succeeded);
            (id, before) = (user.Id, user.ConcurrencyStamp!);
        }

        Assert.Null(await GetAsync(id));

        using (var scope = _services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<GitHubTestUser>>();
            Assert.Equal(before, (await users.FindByIdAsync(id))!.ConcurrencyStamp);
        }
    }

    [Fact]
    public async Task Unknown_user_returns_null()
    {
        await StartAsync(Now.AddHours(1));

        Assert.Null(await GetAsync("missing"));
    }

    [Fact]
    public async Task Tokens_that_cannot_be_decrypted_return_null()
    {
        await StartAsync(Now.AddHours(1));
        using (var scope = _services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<GitHubTestUser>>();
            var user = (await users.FindByIdAsync(_userId))!;
            await SetAsync(users, user, "access_token", "not-protected");
            await SetAsync(users, user, "refresh_token", "not-protected");
        }

        Assert.Null(await GetAsync());
        Assert.Equal(0, _github.Calls);
    }
}
