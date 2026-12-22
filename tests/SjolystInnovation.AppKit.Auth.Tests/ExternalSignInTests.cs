using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace SjolystInnovation.AppKit.Auth.Tests;

public sealed class ExternalSignInTests : IAsyncDisposable
{
    private sealed class FakeProvider : IAppKitExternalSignIn<IdentityTestUser>
    {
        public string Provider => "github";

        public ExternalSignInRequest? Received { get; private set; }

        public Func<ExternalSignInRequest, ExternalSignInResult<IdentityTestUser>> Answer { get; set; } =
            _ => ExternalSignInResult<IdentityTestUser>.Failure("externalSignInFailed", 400);

        public IdentityTestUser? Completed { get; private set; }

        public bool CompleteFails { get; set; }

        /// <summary>When set, the completion runs it first, so a test can make the completion throw or wait.</summary>
        public Func<CancellationToken, Task>? CompleteRuns { get; set; }

        /// <summary>When set, runs before the answer, so a test can make the exchange throw or wait.</summary>
        public Func<CancellationToken, Task>? Before { get; set; }

        // A success gets a completion that records the user. It throws when CompleteFails is set or CompleteRuns throws.
        public async Task<ExternalSignInResult<IdentityTestUser>> SignInAsync(ExternalSignInRequest request, CancellationToken cancellationToken)
        {
            Received = request;
            if (Before is { } before)
                await before(cancellationToken);
            var answer = Answer(request);
            return answer.User is { } user ? ExternalSignInResult<IdentityTestUser>.Success(user, CompleteAsync) : answer;
        }

        private async Task CompleteAsync(IdentityTestUser user, CancellationToken cancellationToken)
        {
            if (CompleteFails)
                throw new InvalidOperationException("The provider could not store its tokens.");
            if (CompleteRuns is { } runs)
                await runs(cancellationToken);
            Completed = user;
        }
    }

    private sealed class FakePendingConsents : IPendingConsentReader
    {
        public Task<IReadOnlyList<PendingConsent>> GetPendingAsync(string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PendingConsent>>([new PendingConsent("terms", "2")]);
    }

    private sealed class NoEmails : IAuthEmails<IdentityTestUser>
    {
        public Task SendPasswordResetAsync(IdentityTestUser user, string code, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendInviteAsync(IdentityTestUser user, string code, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static readonly object ValidBody = new { code = "abc", codeVerifier = "verifier", redirectUri = "https://app.example/callback" };

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly FakeProvider _provider = new();

    // What the request pipeline ended with: null for an answer, or the exception it let through.
    private readonly TaskCompletionSource<Exception?> _served = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IHost? _host;
    private HttpClient _client = default!;

    public ExternalSignInTests() => _connection.Open();

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        await _connection.DisposeAsync();
    }

    private async Task StartAsync(Action<AppKitAuthEndpointOptions<IdentityTestUser>>? configure = null, Action<IdentityOptions>? identity = null,
        Action<AppKitAuthEndpointOptions<IdentityTestUser>>? authConfigure = null, Action<IServiceCollection>? services = null)
    {
        _host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:Key"] = "endpoints-test-signing-key-0123456789abcdef",
                    ["Jwt:Issuer"] = "appkit",
                }))
                .ConfigureServices((context, s) =>
                {
                    s.AddDbContext<IdentityTestDbContext>(o => o.UseSqlite(_connection));
                    s.AddAppKitIdentity<IdentityTestUser, IdentityTestDbContext>();
                    s.AddAppKitAuth<IdentityTestDbContext>(context.Configuration.GetSection("Jwt"));
                    s.AddSingleton<IAuthEmails<IdentityTestUser>>(new NoEmails());
                    s.AddSingleton<IAppKitExternalSignIn<IdentityTestUser>>(_provider);
                    if (identity is not null)
                        s.Configure(identity);
                    services?.Invoke(s);
                    s.AddRouting();
                })
                .Configure(app =>
                {
                    app.Use(async (context, next) =>
                    {
                        try
                        {
                            await next(context);
                            _served.TrySetResult(null);
                        }
                        catch (Exception e)
                        {
                            _served.TrySetResult(e);
                            throw;
                        }
                    });
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapAppKitAuth<IdentityTestUser, IdentityTestDbContext>(configure: authConfigure)
                        .MapAppKitExternalSignIn<IdentityTestUser, IdentityTestDbContext>(configure));
                }))
            .Build();
        using (var scope = _host.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<IdentityTestDbContext>().Database.EnsureCreated();
        await _host.StartAsync();
        _client = _host.GetTestClient();
    }

    private async Task<IdentityTestUser> UserAsync(string id = "u1", bool confirmed = false, DateTimeOffset? lockoutEnd = null)
    {
        using var scope = _host!.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityTestUser>>();
        var user = new IdentityTestUser { Id = id, UserName = id, Email = $"{id}@example.invalid", EmailConfirmed = confirmed, LockoutEnd = lockoutEnd };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        return user;
    }

    private int RefreshTokenCount()
    {
        using var scope = _host!.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IdentityTestDbContext>().RefreshTokens.Count();
    }

    private Task<HttpResponseMessage> PostAsync(string provider, object body) =>
        _client.PostAsJsonAsync($"/api/auth/external/{provider}", body);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync());

    [Fact]
    public async Task External_sign_in_gives_tokens_and_saves_a_refresh_token()
    {
        await StartAsync();
        var user = await UserAsync();
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal("u1", new JwtSecurityTokenHandler().ReadJwtToken(body.GetProperty("token").GetString()).Subject);
        Assert.False(string.IsNullOrEmpty(body.GetProperty("refreshToken").GetString()));
        Assert.Equal(new ExternalSignInRequest("abc", "verifier", "https://app.example/callback"), _provider.Received);
        Assert.Equal(1, RefreshTokenCount());
        Assert.Equal("u1", _provider.Completed?.Id);
    }

    [Fact]
    public async Task Route_matches_the_provider_ignoring_case()
    {
        await StartAsync();
        var user = await UserAsync();
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);

        var response = await PostAsync("GitHub", ValidBody);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task External_sign_in_adds_the_sign_up_state_when_the_app_opted_in()
    {
        await StartAsync(services: s => s.AddScoped<IPendingConsentReader, FakePendingConsents>());
        var user = await UserAsync(confirmed: true);
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.True(body.GetProperty("emailVerified").GetBoolean());
        var pending = Assert.Single(body.GetProperty("pendingConsents").EnumerateArray().ToArray());
        Assert.Equal("terms", pending.GetProperty("document").GetString());
        Assert.Equal("2", pending.GetProperty("version").GetString());
    }

    [Fact]
    public async Task IsActive_from_MapAppKitAuth_applies_when_external_sign_in_has_no_options()
    {
        await StartAsync(authConfigure: o => o.IsActive = _ => false);
        var user = await UserAsync();
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("inactiveAccount", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Null(_provider.Completed);
    }

    [Fact]
    public async Task Failed_completion_answers_400_and_issues_no_tokens()
    {
        await StartAsync();
        var user = await UserAsync();
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);
        _provider.CompleteFails = true;

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("externalSignInFailed", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Equal(0, RefreshTokenCount());
    }

    public static TheoryData<string> ProviderExceptions => ["throws", "times out"];

    [Theory]
    [MemberData(nameof(ProviderExceptions))]
    public async Task A_provider_that_throws_answers_400_externalSignInFailed(string kind)
    {
        await StartAsync();
        _provider.Before = _ => kind == "throws"
            ? throw new HttpRequestException("The provider is down.")
            : throw new TaskCanceledException("The provider timed out.");

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("externalSignInFailed", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Null(await _served.Task);
        Assert.Equal(0, RefreshTokenCount());
    }

    [Fact]
    public async Task A_provider_cancelled_with_the_request_is_let_through()
    {
        await StartAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Before = async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        using var cancellation = new CancellationTokenSource();

        var post = _client.PostAsJsonAsync("/api/auth/external/github", ValidBody, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => post);
        Assert.IsAssignableFrom<OperationCanceledException>(await _served.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, RefreshTokenCount());
    }

    [Fact]
    public async Task A_completion_that_times_out_answers_400_externalSignInFailed()
    {
        await StartAsync();
        var user = await UserAsync();
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);
        _provider.CompleteRuns = _ => throw new TaskCanceledException("The provider timed out.");

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("externalSignInFailed", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Null(await _served.Task);
        Assert.Equal(0, RefreshTokenCount());
    }

    [Fact]
    public async Task A_completion_cancelled_with_the_request_is_let_through()
    {
        await StartAsync();
        var user = await UserAsync();
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.CompleteRuns = async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        using var cancellation = new CancellationTokenSource();

        var post = _client.PostAsJsonAsync("/api/auth/external/github", ValidBody, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        // The client gave up on the request, so its call throws whatever the server does. The middleware shows what
        // the endpoint let through.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => post);
        Assert.IsAssignableFrom<OperationCanceledException>(await _served.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(_provider.Completed);
        Assert.Equal(0, RefreshTokenCount());
    }

    [Fact]
    public void Failure_needs_an_error_status() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ExternalSignInResult<IdentityTestUser>.Failure("notAllowed", 200));

    [Fact]
    public async Task Unknown_provider_gives_404_unknownProvider()
    {
        await StartAsync();

        var response = await PostAsync("gitlab", ValidBody);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("unknownProvider", (await JsonAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Provider_failure_passes_code_and_status_through()
    {
        await StartAsync();
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Failure("notAllowed", 403);

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("notAllowed", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Equal(0, RefreshTokenCount());
    }

    [Fact]
    public async Task Inactive_user_is_refused()
    {
        await StartAsync(o => o.IsActive = _ => false);
        var user = await UserAsync();
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("inactiveAccount", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Equal(0, RefreshTokenCount());
    }

    [Fact]
    public async Task Missing_code_or_redirect_uri_gives_field_errors()
    {
        await StartAsync();

        var response = await PostAsync("github", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await JsonAsync(response)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("Code", out _));
        Assert.True(errors.TryGetProperty("RedirectUri", out _));
        Assert.Null(_provider.Received);
    }

    [Fact]
    public async Task Locked_out_user_is_refused()
    {
        await StartAsync();
        var user = await UserAsync(lockoutEnd: DateTimeOffset.UtcNow.AddHours(1));
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("lockedOut", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Equal(0, RefreshTokenCount());
        Assert.Null(_provider.Completed);
    }

    [Fact]
    public async Task IsActive_is_checked_before_the_lockout()
    {
        await StartAsync(o => o.IsActive = _ => false);
        var user = await UserAsync(lockoutEnd: DateTimeOffset.UtcNow.AddHours(1));
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("inactiveAccount", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Null(_provider.Completed);
    }

    [Fact]
    public async Task User_who_cannot_sign_in_is_refused()
    {
        await StartAsync(identity: o => o.SignIn.RequireConfirmedEmail = true);
        var user = await UserAsync(confirmed: false);
        _provider.Answer = _ => ExternalSignInResult<IdentityTestUser>.Success(user);

        var response = await PostAsync("github", ValidBody);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("inactiveAccount", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Equal(0, RefreshTokenCount());
        Assert.Null(_provider.Completed);
    }
}
