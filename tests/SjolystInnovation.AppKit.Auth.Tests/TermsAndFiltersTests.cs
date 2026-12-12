using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace SjolystInnovation.AppKit.Auth.Tests;

/// <summary>Records every command and can refuse the ones that touch the consent tables.</summary>
internal sealed class CommandLog : DbCommandInterceptor
{
    private readonly List<string> _texts = [];

    public volatile bool FailOnConsentTables;

    // The SELECT commands that read the user table, which is what a user check does on a cache miss.
    public int UserReads
    {
        get
        {
            lock (_texts)
                return _texts.Count(t => t.StartsWith("SELECT", StringComparison.Ordinal) && t.Contains("\"AspNetUsers\"", StringComparison.Ordinal));
        }
    }

    public void Clear()
    {
        lock (_texts)
            _texts.Clear();
    }

    public int ConsentCommands
    {
        get
        {
            lock (_texts)
                return _texts.Count(IsConsent);
        }
    }

    private static bool IsConsent(string text) =>
        text.Contains("AccountConsents", StringComparison.Ordinal) || text.Contains("ConsentRequirements", StringComparison.Ordinal);

    private void Record(DbCommand command)
    {
        lock (_texts)
            _texts.Add(command.CommandText);
        if (FailOnConsentTables && IsConsent(command.CommandText))
            throw new InvalidOperationException("A consent table was queried: " + command.CommandText);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Record(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Record(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}

// A second authentication scheme, standing for any sign-in the bearer check never sees. It signs in whoever sends the header.
internal sealed class OtherSchemeHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "Other";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(Request.Headers.ContainsKey("X-Other")
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "other")], Name)), Name))
            : AuthenticateResult.NoResult());
}

public sealed partial class TermsAndFiltersTests : IAsyncDisposable
{
    private sealed class CurrentVersion : IConsentVersionSource
    {
        public string? Current { get; set; } = "v2";

        public List<string?> Locales { get; } = [];

        // Runs once, on the first read, like a source that is slow while the app marks a requirement.
        public Func<Task>? OnFirstRead { get; set; }

        // A source whose version differs per language. A locale it does not know gets the first language.
        public bool PerLocale { get; set; }

        // A source that gives no version for a locale it does not know, and one for a request without a locale.
        public bool NullForUnknownLocale { get; set; }

        // The version of a document other than the terms, by document name. A document not named here gets the terms version.
        public Dictionary<string, string?> PerDocument { get; } = [];

        public async Task<string?> GetCurrentVersionAsync(string document, string? locale, CancellationToken cancellationToken)
        {
            Locales.Add(locale);
            var current = PerDocument.TryGetValue(document, out var own) ? own : PerLocale ? (locale == "en" ? "en-1" : "nb-1") : Current;
            if (NullForUnknownLocale && locale is not null and not "nb" and not "en")
                current = null;
            if (OnFirstRead is { } hook)
            {
                OnFirstRead = null;
                await hook();
            }
            return current;
        }
    }

    private sealed class QuietEmails : IRegistrationEmails<IdentityTestUser>
    {
        public Task SendVerificationAsync(IdentityTestUser user, string code, string? locale, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendAlreadyRegisteredAsync(IdentityTestUser user, string? locale, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendRemovalReminderAsync(IdentityTestUser user, string code, DateTime removalAt, string? locale, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private const string Key = "terms-test-signing-key-0123456789abcdef";
    private const string Password = "Password1";
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    // Tokens are checked against the real clock, so tokens are made before the fake clock moves.
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly CurrentVersion _version = new();
    private readonly CommandLog _commands = new();
    private readonly DateTime _start;
    private string? _file;
    private IHost? _host;
    private HttpClient _client = default!;

    public TermsAndFiltersTests()
    {
        _start = _time.GetUtcNow().UtcDateTime;
        _connection.Open();
    }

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

    private async Task StartAsync(bool optIn = true, bool fileDb = false, bool filters = true, bool versionSource = true, Action<AppKitRegistrationOptions<IdentityTestUser>>? configure = null)
    {
        if (fileDb)
            _file = Path.Combine(Path.GetTempPath(), $"appkit-auth-{Guid.NewGuid():N}.db");
        _host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .UseEnvironment("Production")
                .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = Key, ["Jwt:Issuer"] = "appkit" }))
                .ConfigureServices((context, s) =>
                {
                    s.AddSingleton<TimeProvider>(_time);
                    s.AddDbContext<RegistrationTestDbContext>(o =>
                    {
                        if (_file is null)
                            o.UseSqlite(_connection);
                        else
                            o.UseSqlite($"Data Source={_file};Pooling=False");
                        o.AddInterceptors(_commands);
                    });
                    s.AddAppKitIdentity<IdentityTestUser, RegistrationTestDbContext>();
                    s.AddAppKitAuth<RegistrationTestDbContext>(context.Configuration.GetSection("Jwt"));
                    s.AddAppKitJwtBearer<IdentityTestUser>(u => !u.IsDeleted);
                    s.AddAppKitAccounts<IdentityTestUser, RegistrationTestDbContext>();
                    s.AddAuthentication().AddScheme<AuthenticationSchemeOptions, OtherSchemeHandler>(OtherSchemeHandler.Name, _ => { });
                    s.AddAuthorization();
                    s.AddRouting();
                    if (optIn)
                    {
                        s.AddAppKitSelfRegistration<IdentityTestUser, RegistrationTestDbContext>(o =>
                        {
                            o.NewUser = r => new IdentityTestUser { Email = r.Email, UserName = r.UserName };
                            // The hosted cleanup would otherwise read the shared connection while the test uses it.
                            o.RunCleanupInBackground = false;
                            o.ResendCooldown = TimeSpan.Zero;
                            configure?.Invoke(o);
                        });
                        s.AddSingleton<IRegistrationEmails<IdentityTestUser>>(new QuietEmails());
                        if (versionSource)
                            s.AddSingleton<IConsentVersionSource>(_version);
                    }
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e =>
                    {
                        if (optIn)
                            e.MapAppKitRegistration<IdentityTestUser, RegistrationTestDbContext>();
                        e.MapAppKitAuth<IdentityTestUser, RegistrationTestDbContext>();
                        e.MapAppKitAccount<IdentityTestUser>();
                        e.MapGet("/me", () => "ok").RequireAuthorization();
                        if (filters)
                        {
                            e.MapGet("/verified", () => "ok").RequireAuthorization().RequireVerifiedEmail();
                            e.MapGet("/terms", () => "ok").RequireAuthorization().RequireCurrentTerms();
                            e.MapGet("/both", () => "ok").RequireAuthorization().RequireVerifiedEmail().RequireCurrentTerms();
                            e.MapGet("/other", () => "ok").RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = OtherSchemeHandler.Name }).RequireCurrentTerms();
                            e.MapGet("/open", () => "ok").AllowAnonymous().RequireVerifiedEmail().RequireCurrentTerms();
                            var group = e.MapGroup("/group").RequireAuthorization().RequireVerifiedEmail();
                            group.MapGet("a", () => "ok");
                            group.MapGet("b", () => "ok");
                        }
                        e.MapGet("/facts", (ClaimsPrincipal user) => new { verified = user.IsEmailVerified(), pending = user.GetPendingConsents(), pendingChecked = user.HasCheckedPendingConsents() }).RequireAuthorization();
                    });
                }))
            .Build();
        using (var scope = _host.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<RegistrationTestDbContext>().Database.EnsureCreated();
        await _host.StartAsync();
        _client = _host.GetTestClient();
        _commands.Clear();
    }

    private T Db<T>(Func<RegistrationTestDbContext, T> read)
    {
        using var scope = _host!.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<RegistrationTestDbContext>());
    }

    private List<AccountConsent> Rows(string userId) =>
        Db(db => db.AccountConsents.AsNoTracking().Where(c => c.UserId == userId).OrderBy(c => c.Id).ToList());

    // Creates the user with the password, and returns the verification code when the email is not confirmed.
    private async Task<string> SeedAsync(string id, bool verified = true)
    {
        using var scope = _host!.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityTestUser>>();
        var user = new IdentityTestUser { Id = id, UserName = id, Email = $"{id}@example.invalid", EmailConfirmed = verified };
        var code = verified ? string.Empty : EmailVerificationCodes.Issue(user, _time);
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
        return code;
    }

    private async Task<string> TokenAsync(string id)
    {
        using var scope = _host!.Services.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<IdentityTestUser>>().FindByIdAsync(id);
        return scope.ServiceProvider.GetRequiredService<IJwtTokenService>().Build(user!, []);
    }

    private async Task RequireAsync(DateTime effectiveFrom, string document = "terms")
    {
        using var scope = _host!.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IConsentRequirements>().RequireAcceptanceAsync(document, effectiveFrom);
    }

    private Task<HttpResponseMessage> RegisterAsync(string email, string termsVersion) =>
        _client.PostAsJsonAsync("/api/auth/register", new { email, password = Password, ageConfirmed = true, termsAccepted = true, termsVersion });

    private Task<HttpResponseMessage> RegisterInAsync(string email, string termsVersion, string locale) =>
        _client.PostAsJsonAsync("/api/auth/register", new { email, password = Password, ageConfirmed = true, termsAccepted = true, termsVersion, locale });

    private void Accept(string userId, string version, DateTime at, string document = "terms", string? locale = null)
    {
        using var scope = _host!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RegistrationTestDbContext>();
        db.AccountConsents.Add(new AccountConsent { UserId = userId, Document = document, Version = version, Source = "register", AcceptedAt = at, Locale = locale });
        db.SaveChanges();
    }

    // The bearer check keeps its result for a minute. This is what the passing of that minute does.
    private void ExpireUserCheck(string userId) =>
        _host!.Services.GetRequiredService<IMemoryCache>().Remove(IdentityAndBearerExtensions.UserCheckKey(userId));

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, string? bearer)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> GetAsync(string path, string? bearer = null) => SendAsync(HttpMethod.Get, path, null, bearer);

    private Task<HttpResponseMessage> AcceptTermsAsync(object? body, string? bearer) => SendAsync(HttpMethod.Post, "/api/auth/accept-terms", body, bearer);

    private async Task<string> LoginBodyAsync(string id) => await LoginBodyByEmailAsync($"{id}@example.invalid");

    private async Task<JsonElement> LoginByEmailAsync(string email) => JsonElement.Parse(await LoginBodyByEmailAsync(email));

    private async Task<string> LoginBodyByEmailAsync(string email)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<JsonElement> LoginAsync(string id) => JsonElement.Parse(await LoginBodyAsync(id));

    private static string[] Pending(JsonElement login) =>
        login.GetProperty("pendingConsents").EnumerateArray().Select(p => $"{p.GetProperty("document").GetString()}={p.GetProperty("version").GetString()}").ToArray();

    // accept-terms

    [Fact]
    public async Task Accepting_the_current_version_records_a_reaccept_row_and_answers_204()
    {
        await StartAsync();
        await SeedAsync("u1");
        var token = await TokenAsync("u1");
        _time.Advance(TimeSpan.FromHours(2));

        var response = await AcceptTermsAsync(new { termsVersion = "v2", locale = "nb" }, token);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var row = Assert.Single(Rows("u1"));
        Assert.Equal(("terms", "v2", "reaccept", "nb"), (row.Document, row.Version, row.Source, row.Locale));
        Assert.Equal(_time.GetUtcNow().UtcDateTime, row.AcceptedAt);
    }

    [Fact]
    public async Task Accepting_asks_the_version_source_in_the_locale_as_sent_and_stores_it()
    {
        await StartAsync();
        await SeedAsync("u1");

        await AcceptTermsAsync(new { termsVersion = "v2", locale = "nb" }, await TokenAsync("u1"));

        Assert.NotEmpty(_version.Locales);
        Assert.All(_version.Locales, l => Assert.Equal("nb", l));
        Assert.Equal("nb", Assert.Single(Rows("u1")).Locale);
    }

    [Fact]
    public async Task Accepting_with_no_locale_asks_the_version_source_with_no_locale()
    {
        await StartAsync();
        await SeedAsync("u1");

        await AcceptTermsAsync(new { termsVersion = "v2" }, await TokenAsync("u1"));

        Assert.NotEmpty(_version.Locales);
        Assert.All(_version.Locales, Assert.Null);
    }

    [Theory]
    [InlineData("nb", "nb-1")]
    [InlineData("en", "en-1")]
    public async Task A_sign_up_with_a_locale_and_the_version_of_that_language_is_accepted_and_stored_with_both(string locale, string version)
    {
        await StartAsync();
        _version.PerLocale = true;

        var response = await RegisterInAsync("new@example.invalid", version, locale);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var row = Db(db => db.AccountConsents.Single(c => c.Document == "terms"));
        Assert.Equal((version, locale), (row.Version, row.Locale));
        Assert.Contains(locale, _version.Locales);
    }

    [Theory]
    [InlineData("en", "nb-1")]
    [InlineData("nb", "en-1")]
    public async Task A_sign_up_with_the_version_of_another_language_answers_409_termsChanged(string locale, string version)
    {
        await StartAsync();
        _version.PerLocale = true;

        var response = await RegisterInAsync("new@example.invalid", version, locale);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("termsChanged", await ErrorJson.CodeAsync(response));
        Assert.Empty(Db(db => db.AccountConsents.ToList()));
    }

    [Fact]
    public async Task A_locale_the_source_does_not_know_is_checked_against_the_version_without_a_locale()
    {
        await StartAsync();
        _version.PerLocale = true;
        _version.NullForUnknownLocale = true;
        await SeedAsync("u1");
        var token = await TokenAsync("u1");

        var wrong = await AcceptTermsAsync(new { termsVersion = "anything", locale = "zz" }, token);
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Equal("termsChanged", await ErrorJson.CodeAsync(wrong));
        Assert.Empty(Rows("u1"));

        var right = await AcceptTermsAsync(new { termsVersion = "nb-1", locale = "zz" }, token);
        Assert.Equal(HttpStatusCode.NoContent, right.StatusCode);
        Assert.Equal("nb-1", Assert.Single(Rows("u1")).Version);

        var signUp = await RegisterInAsync("new@example.invalid", "anything", "zz");
        Assert.Equal(HttpStatusCode.Conflict, signUp.StatusCode);
    }

    [Theory]
    [InlineData("nb", "nb-1")]
    [InlineData("en", "en-1")]
    public async Task Accepting_with_a_locale_and_the_version_of_that_language_is_accepted(string locale, string version)
    {
        await StartAsync();
        _version.PerLocale = true;
        await SeedAsync("u1");

        var response = await AcceptTermsAsync(new { termsVersion = version, locale }, await TokenAsync("u1"));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var row = Assert.Single(Rows("u1"));
        Assert.Equal((version, locale), (row.Version, row.Locale));
    }

    [Theory]
    [InlineData("en", "nb-1")]
    [InlineData("nb", "en-1")]
    public async Task Accepting_with_the_version_of_another_language_answers_409_termsChanged_and_records_nothing(string locale, string version)
    {
        await StartAsync();
        _version.PerLocale = true;
        await SeedAsync("u1");

        var response = await AcceptTermsAsync(new { termsVersion = version, locale }, await TokenAsync("u1"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("termsChanged", await ErrorJson.CodeAsync(response));
        Assert.Empty(Rows("u1"));
    }

    [Fact]
    public async Task The_pending_list_names_the_version_in_the_language_of_the_latest_acceptance_of_the_document()
    {
        await StartAsync();
        _version.PerLocale = true;
        foreach (var id in new[] { "swedish", "english", "switched", "none", "other" })
            await SeedAsync(id);
        Accept("english", "en-1", _start, locale: "en");
        Accept("swedish", "nb-1", _start, locale: "nb");
        Accept("switched", "nb-1", _start, locale: "nb");
        Accept("switched", "en-1", _start.AddMinutes(1), locale: "en");
        // The age row has its own language and never decides the terms.
        Accept("switched", "16", _start.AddMinutes(2), "age", "nb");
        Accept("other", "x", _start, locale: "xx");
        _time.Advance(TimeSpan.FromDays(1));
        await RequireAsync(_start);

        Assert.Equal(["terms=nb-1"], Pending(await LoginAsync("swedish")));
        Assert.Equal(["terms=en-1"], Pending(await LoginAsync("english")));
        Assert.Equal(["terms=en-1"], Pending(await LoginAsync("switched")));
        Assert.Equal(["terms=nb-1"], Pending(await LoginAsync("none")));
        Assert.Equal(["terms=nb-1"], Pending(await LoginAsync("other")));
    }

    [Fact]
    public async Task The_pending_list_of_a_refresh_names_the_version_of_the_own_language()
    {
        await StartAsync();
        _version.PerLocale = true;
        await SeedAsync("english");
        Accept("english", "en-1", _start, locale: "en");
        _time.Advance(TimeSpan.FromDays(1));
        await RequireAsync(_start);
        var login = await LoginAsync("english");

        var response = await _client.PostAsJsonAsync("/api/auth/refresh-token", new { token = login.GetProperty("token").GetString(), refreshToken = login.GetProperty("refreshToken").GetString() });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["terms=en-1"], Pending(JsonElement.Parse(await response.Content.ReadAsStringAsync())));
    }

    [Fact]
    public async Task A_version_that_is_not_the_current_one_answers_409_termsChanged_and_records_nothing()
    {
        await StartAsync();
        await SeedAsync("u1");

        var response = await AcceptTermsAsync(new { termsVersion = "v1" }, await TokenAsync("u1"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("termsChanged", await ErrorJson.CodeAsync(response));
        Assert.Empty(Rows("u1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_version_is_a_required_field_error(string? version)
    {
        await StartAsync();
        await SeedAsync("u1");

        var response = await AcceptTermsAsync(new { termsVersion = version }, await TokenAsync("u1"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(["TermsVersion=required"], await ErrorJson.FieldCodesAsync(response));
        Assert.Empty(Rows("u1"));
    }

    [Fact]
    public async Task Without_a_token_accept_terms_answers_401()
    {
        await StartAsync();
        await SeedAsync("u1");

        var response = await AcceptTermsAsync(new { termsVersion = "v2" }, null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(Rows("u1"));
    }

    [Fact]
    public async Task Accepting_removes_the_user_check_from_the_cache()
    {
        await StartAsync();
        await SeedAsync("u1");
        var token = await TokenAsync("u1");
        await GetAsync("/me", token);
        var cache = _host!.Services.GetRequiredService<IMemoryCache>();
        Assert.True(cache.TryGetValue(IdentityAndBearerExtensions.UserCheckKey("u1"), out _));

        await AcceptTermsAsync(new { termsVersion = "v2" }, token);

        Assert.False(cache.TryGetValue(IdentityAndBearerExtensions.UserCheckKey("u1"), out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_source_version_accept_terms_records_the_marker_whatever_version_is_sent(bool sourceRegistered)
    {
        await StartAsync(versionSource: sourceRegistered);
        await SeedAsync("u1");
        _version.Current = null;
        var token = await TokenAsync("u1");

        var response = await AcceptTermsAsync(new { termsVersion = "anything" }, token);
        var again = await AcceptTermsAsync(new { termsVersion = "other" }, token);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        var row = Assert.Single(Rows("u1"));
        Assert.Equal((AccountConsent.Unversioned, "reaccept"), (row.Version, row.Source));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_source_version_a_requirement_makes_the_user_pending_and_accept_terms_clears_it_with_the_marker(bool sourceRegistered)
    {
        await StartAsync(versionSource: sourceRegistered);
        _version.Current = null;
        var registered = await RegisterAsync("new@example.invalid", "whatever");
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var id = Db(db => db.Users.Single(u => u.Email == "new@example.invalid").Id);
        Assert.Equal([AccountConsent.Unversioned], Rows(id).Where(r => r.Document == "terms").Select(r => r.Version));
        Assert.Empty(Pending(await LoginByEmailAsync("new@example.invalid")));
        var token = await TokenAsync(id);
        _time.Advance(TimeSpan.FromHours(1));

        await RequireAsync(_start);
        ExpireUserCheck(id);
        Assert.Equal(["terms=unversioned"], Pending(await LoginByEmailAsync("new@example.invalid")));

        Assert.Equal(HttpStatusCode.NoContent, (await AcceptTermsAsync(new { termsVersion = "anything" }, token)).StatusCode);
        ExpireUserCheck(id);
        Assert.Empty(Pending(await LoginByEmailAsync("new@example.invalid")));
        Assert.Equal([AccountConsent.Unversioned, AccountConsent.Unversioned], Rows(id).Where(r => r.Document == "terms").Select(r => r.Version));
    }

    [Fact]
    public async Task A_user_with_an_older_version_is_pending_once_the_new_one_is_marked_and_only_the_source_version_clears_it()
    {
        await StartAsync();
        await SeedAsync("u1");
        Accept("u1", "v1", _start.AddDays(-30));
        var token = await TokenAsync("u1");
        _time.Advance(TimeSpan.FromDays(1));

        await RequireAsync(_start);
        ExpireUserCheck("u1");
        Assert.Equal(["terms=v2"], Pending(await LoginAsync("u1")));

        var old = await AcceptTermsAsync(new { termsVersion = "v1" }, token);
        Assert.Equal(HttpStatusCode.Conflict, old.StatusCode);
        Assert.Equal("termsChanged", await ErrorJson.CodeAsync(old));
        Assert.Equal(["v1"], Rows("u1").Select(r => r.Version));
        Assert.Equal(["terms=v2"], Pending(await LoginAsync("u1")));

        Assert.Equal(HttpStatusCode.NoContent, (await AcceptTermsAsync(new { termsVersion = "v2" }, token)).StatusCode);
        Assert.Equal(["v1", "v2"], Rows("u1").Select(r => r.Version));
        Assert.Empty(Pending(await LoginAsync("u1")));
    }

    [Fact]
    public async Task A_user_who_accepted_the_current_version_before_the_mark_is_pending_and_a_second_acceptance_adds_a_row()
    {
        await StartAsync();
        await SeedAsync("u1");
        Accept("u1", "v2", _start.AddDays(-30));
        var token = await TokenAsync("u1");
        _time.Advance(TimeSpan.FromDays(1));

        await RequireAsync(_start);
        ExpireUserCheck("u1");
        Assert.Equal(["terms=v2"], Pending(await LoginAsync("u1")));
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/terms", token)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await AcceptTermsAsync(new { termsVersion = "v2" }, token)).StatusCode);

        Assert.Equal(["v2", "v2"], Rows("u1").Select(r => r.Version));
        Assert.Empty(Pending(await LoginAsync("u1")));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/terms", token)).StatusCode);
    }

    [Fact]
    public async Task An_acceptance_of_any_version_made_after_the_mark_meets_the_requirement()
    {
        await StartAsync();
        await SeedAsync("u1");
        await RequireAsync(_start);
        _time.Advance(TimeSpan.FromHours(1));
        Accept("u1", "made-up", _start.AddHours(1));
        ExpireUserCheck("u1");

        Assert.Empty(Pending(await LoginAsync("u1")));
    }

    [Fact]
    public async Task An_acceptance_is_dated_before_a_mark_that_came_while_the_source_was_read_and_the_user_is_pending()
    {
        await StartAsync();
        await SeedAsync("u1");
        Accept("u1", "v1", _start.AddDays(-30));
        var token = await TokenAsync("u1");
        _version.OnFirstRead = async () =>
        {
            _time.Advance(TimeSpan.FromHours(1));
            await RequireAsync(_time.GetUtcNow().UtcDateTime);
        };

        Assert.Equal(HttpStatusCode.NoContent, (await AcceptTermsAsync(new { termsVersion = "v2" }, token)).StatusCode);

        var requirement = Db(db => db.ConsentRequirements.AsNoTracking().Single());
        Assert.True(Rows("u1").Single(r => r.Version == "v2").AcceptedAt < requirement.MarkedAt);
        ExpireUserCheck("u1");
        Assert.Equal(["terms=v2"], Pending(await LoginAsync("u1")));
    }

    [Fact]
    public async Task A_user_who_holds_the_current_version_accepts_again_before_the_requirement_takes_effect_and_is_clear_on_the_day()
    {
        await StartAsync();
        await SeedAsync("u1");
        Accept("u1", "v2", _start.AddDays(-30));
        var token = await TokenAsync("u1");
        await RequireAsync(_start.AddDays(7));
        _time.Advance(TimeSpan.FromDays(1));

        Assert.Equal(HttpStatusCode.NoContent, (await AcceptTermsAsync(new { termsVersion = "v2" }, token)).StatusCode);

        Assert.Equal(["v2", "v2"], Rows("u1").Select(r => r.Version));
        _time.Advance(TimeSpan.FromDays(7));
        ExpireUserCheck("u1");
        Assert.Empty(Pending(await LoginAsync("u1")));
    }

    [Fact]
    public async Task A_user_who_holds_an_older_version_accepts_the_current_one_before_the_requirement_takes_effect_and_is_clear_on_the_day()
    {
        await StartAsync();
        await SeedAsync("u1");
        Accept("u1", "v1", _start.AddDays(-30));
        var token = await TokenAsync("u1");
        await RequireAsync(_start.AddDays(7));
        _time.Advance(TimeSpan.FromDays(1));

        Assert.Equal(HttpStatusCode.NoContent, (await AcceptTermsAsync(new { termsVersion = "v2" }, token)).StatusCode);

        Assert.Equal(["v1", "v2"], Rows("u1").Select(r => r.Version));
        _time.Advance(TimeSpan.FromDays(7));
        ExpireUserCheck("u1");
        Assert.Empty(Pending(await LoginAsync("u1")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_double_click_on_accept_terms_adds_one_row(bool requirement)
    {
        await StartAsync();
        await SeedAsync("u1");
        var token = await TokenAsync("u1");
        var existing = await PrepareHeldVersionAsync(requirement);

        var first = await AcceptTermsAsync(new { termsVersion = "v2" }, token);
        var second = await AcceptTermsAsync(new { termsVersion = "v2" }, token);

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Equal(existing + 1, Rows("u1").Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eight_parallel_accepts_of_one_user_all_answer_204_and_leave_the_user_clear(bool requirement)
    {
        await StartAsync(fileDb: true);
        await SeedAsync("u1");
        var token = await TokenAsync("u1");
        var existing = await PrepareHeldVersionAsync(requirement);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => AcceptTermsAsync(new { termsVersion = "v2" }, token)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.NoContent, r.StatusCode));
        Assert.InRange(Rows("u1").Count, existing + 1, existing + 8);
        ExpireUserCheck("u1");
        Assert.Empty(Pending(await LoginAsync("u1")));
    }

    // With a requirement, the user holds v2 from before the mark, so the acceptance that follows is a new one. Without one, the
    // user holds nothing. Returns how many rows the user holds.
    private async Task<int> PrepareHeldVersionAsync(bool requirement)
    {
        if (!requirement)
            return 0;
        Accept("u1", "v2", _start.AddDays(-1));
        await RequireAsync(_start);
        _time.Advance(TimeSpan.FromHours(1));
        return 1;
    }

    [Fact]
    public async Task A_requirement_that_takes_effect_in_30_days_binds_nobody_before_the_day_and_an_acceptance_after_the_mark_holds_on_the_day()
    {
        await StartAsync();
        await SeedAsync("u1");
        await SeedAsync("u2");
        Accept("u1", "v1", _start.AddDays(-30));
        Accept("u2", "v1", _start.AddDays(-30));
        var token = await TokenAsync("u1");
        await RequireAsync(_start.AddDays(30));

        foreach (var day in new[] { 1, 15, 29 })
        {
            _time.SetUtcNow(new DateTimeOffset(_start.AddDays(day)));
            ExpireUserCheck("u1");
            ExpireUserCheck("u2");
            Assert.Empty(Pending(await LoginAsync("u1")));
            Assert.Empty(Pending(await LoginAsync("u2")));
            Assert.Equal(HttpStatusCode.OK, (await RegisterAsync($"day{day}@example.invalid", "v2")).StatusCode);
            Assert.NotNull(Db(db => db.Users.SingleOrDefault(u => u.Email == $"day{day}@example.invalid")));
            if (day == 15)
                Assert.Equal(HttpStatusCode.NoContent, (await AcceptTermsAsync(new { termsVersion = "v2" }, token)).StatusCode);
        }

        _time.SetUtcNow(new DateTimeOffset(_start.AddDays(31)));
        ExpireUserCheck("u1");
        ExpireUserCheck("u2");
        Assert.Empty(Pending(await LoginAsync("u1")));
        Assert.Equal(["terms=v2"], Pending(await LoginAsync("u2")));
        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync("day31@example.invalid", "v2")).StatusCode);
    }

    [Fact]
    public async Task A_person_can_register_with_the_source_version_whatever_requirements_exist_and_no_other_version()
    {
        await StartAsync();
        await RequireAsync(_start);
        await RequireAsync(_start.AddDays(7));
        _time.Advance(TimeSpan.FromDays(1));
        await RequireAsync(_start.AddDays(3));

        var old = await RegisterAsync("new@example.invalid", "v1");
        Assert.Equal(HttpStatusCode.Conflict, old.StatusCode);
        Assert.Equal("termsChanged", await ErrorJson.CodeAsync(old));
        Assert.Equal(0, Db(db => db.Users.Count()));

        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync("new@example.invalid", "v2")).StatusCode);
        var id = Db(db => db.Users.Single().Id);
        Assert.Equal(["v2"], Rows(id).Where(r => r.Document == "terms").Select(r => r.Version));
        _time.Advance(TimeSpan.FromDays(10));
        ExpireUserCheck(id);
        Assert.Empty(Pending(await LoginByEmailAsync("new@example.invalid")));
    }

    // The default IConsentRequirements

    [Fact]
    public async Task Requiring_acceptance_writes_a_row_marked_now_with_the_source_version_as_a_record()
    {
        await StartAsync();
        var effective = _start.AddDays(7);

        await RequireAsync(effective);

        var row = Assert.Single(Db(db => db.ConsentRequirements.AsNoTracking().ToList()));
        Assert.Equal(("terms", "v2", _start, effective), (row.Document, row.Version, row.MarkedAt, row.EffectiveFrom));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requiring_acceptance_without_a_source_version_records_the_marker(bool sourceRegistered)
    {
        await StartAsync(versionSource: sourceRegistered);
        _version.Current = null;

        await RequireAsync(_start);

        Assert.Equal(AccountConsent.Unversioned, Assert.Single(Db(db => db.ConsentRequirements.AsNoTracking().ToList())).Version);
    }

    [Fact]
    public async Task Requiring_acceptance_twice_for_the_same_document_and_effective_time_changes_nothing()
    {
        await StartAsync();
        var effective = _start.AddDays(7);
        await RequireAsync(effective);
        _time.Advance(TimeSpan.FromHours(1));
        _version.Current = "v3";

        await RequireAsync(effective);

        var row = Assert.Single(Db(db => db.ConsentRequirements.AsNoTracking().ToList()));
        Assert.Equal(("v2", _start), (row.Version, row.MarkedAt));
    }

    [Fact]
    public async Task Requiring_acceptance_for_another_effective_time_or_document_adds_a_row()
    {
        await StartAsync(configure: o => o.AdditionalDocuments = ["privacy"]);
        await RequireAsync(_start);

        await RequireAsync(_start.AddDays(1));
        await RequireAsync(_start, "privacy");

        Assert.Equal(3, Db(db => db.ConsentRequirements.Count()));
    }

    [Fact]
    public async Task Requiring_acceptance_clears_the_cached_requirement_rows()
    {
        await StartAsync();
        await SeedAsync("u1");
        var token = await TokenAsync("u1");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/terms", token)).StatusCode);
        ExpireUserCheck("u1");

        await RequireAsync(_start);
        ExpireUserCheck("u1");

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/terms", token)).StatusCode);
    }

    // The terms filter

    [Fact]
    public async Task A_requirement_before_its_effective_time_blocks_nobody_and_after_it_the_filter_answers_403_and_login_lists_it()
    {
        await StartAsync();
        await SeedAsync("u1");
        Accept("u1", "v1", _start);
        var token = await TokenAsync("u1");
        _time.Advance(TimeSpan.FromDays(1));
        await RequireAsync(_start.AddDays(8));

        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/terms", token)).StatusCode);
        Assert.Empty(Pending(await LoginAsync("u1")));

        _time.Advance(TimeSpan.FromDays(8));
        ExpireUserCheck("u1");
        var response = await GetAsync("/terms", token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("termsAcceptanceRequired", await ErrorJson.CodeAsync(response));
        Assert.Equal(["terms=v2"], Pending(await LoginAsync("u1")));
    }

    [Fact]
    public async Task The_terms_answer_has_a_message_and_the_code_and_nothing_else()
    {
        await StartAsync();
        await SeedAsync("u1");
        await RequireAsync(_start);

        var response = await GetAsync("/terms", await TokenAsync("u1"));

        var json = JsonElement.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["message", "code"], json.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task A_user_with_no_acceptance_at_all_is_pending_once_a_requirement_is_in_effect()
    {
        await StartAsync();
        await SeedAsync("u1");
        var token = await TokenAsync("u1");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/terms", token)).StatusCode);
        ExpireUserCheck("u1");

        await RequireAsync(_start);

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/terms", token)).StatusCode);
    }

    [Fact]
    public async Task An_acceptance_made_between_the_marking_and_the_effective_time_counts()
    {
        await StartAsync();
        await SeedAsync("u1");
        var token = await TokenAsync("u1");
        await RequireAsync(_start.AddDays(7));
        _time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(HttpStatusCode.NoContent, (await AcceptTermsAsync(new { termsVersion = "v2" }, token)).StatusCode);

        _time.Advance(TimeSpan.FromDays(7));
        ExpireUserCheck("u1");

        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/terms", token)).StatusCode);
        Assert.Empty(Pending(await LoginAsync("u1")));
    }

    [Fact]
    public async Task Accepting_clears_the_pending_state_at_once()
    {
        await StartAsync();
        await SeedAsync("u1");
        await RequireAsync(_start);
        var token = await TokenAsync("u1");
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("/terms", token)).StatusCode);
        Assert.Equal(["terms=v2"], Pending(await LoginAsync("u1")));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.NoContent, (await AcceptTermsAsync(new { termsVersion = "v2" }, token)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/terms", token)).StatusCode);
        Assert.Empty(Pending(await LoginAsync("u1")));
    }

    // The newest mark among the requirements in effect decides. The first is marked on day 0 and takes
    // effect on day 10. The second is marked later, on day 1, and takes effect earlier, on day 5. The user accepted between the two marks.
    [Theory]
    [InlineData(2, false)]
    [InlineData(6, true)]
    [InlineData(11, true)]
    public async Task The_newest_mark_among_the_requirements_in_effect_decides(int day, bool pending)
    {
        await StartAsync();
        await SeedAsync("u1");
        await RequireAsync(_start.AddDays(10));
        Accept("u1", "v1", _start.AddHours(12));
        _time.Advance(TimeSpan.FromDays(1));
        await RequireAsync(_start.AddDays(5));

        _time.SetUtcNow(new DateTimeOffset(_start.AddDays(day)));
        ExpireUserCheck("u1");

        string[] expected = pending ? ["terms=v2"] : [];
        Assert.Equal(expected, Pending(await LoginAsync("u1")));
    }

    // The email filter

    [Fact]
    public async Task An_unverified_user_gets_403_emailNotVerified_and_a_verified_user_passes_right_after_verifying()
    {
        await StartAsync();
        var code = await SeedAsync("u1", verified: false);
        var before = await TokenAsync("u1");
        var blocked = await GetAsync("/verified", before);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal("emailNotVerified", await ErrorJson.CodeAsync(blocked));
        var json = JsonElement.Parse(await blocked.Content.ReadAsStringAsync());
        Assert.Equal(["message", "code"], json.EnumerateObject().Select(p => p.Name).ToArray());

        var verified = await SendAsync(HttpMethod.Post, "/api/auth/verify-email", new { code }, before);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/verified", await TokenAsync("u1"))).StatusCode);
    }

    [Fact]
    public async Task A_verified_user_passes_the_email_filter_and_the_helpers_say_so()
    {
        await StartAsync();
        await SeedAsync("u1");
        var token = await TokenAsync("u1");

        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/verified", token)).StatusCode);
        var facts = JsonElement.Parse(await (await GetAsync("/facts", token)).Content.ReadAsStringAsync());
        Assert.True(facts.GetProperty("verified").GetBoolean());
        Assert.Equal(0, facts.GetProperty("pending").GetArrayLength());
    }

    [Fact]
    public async Task The_helpers_give_the_two_facts_without_a_filter()
    {
        await StartAsync();
        await SeedAsync("u1", verified: false);
        await RequireAsync(_start);

        var facts = JsonElement.Parse(await (await GetAsync("/facts", await TokenAsync("u1"))).Content.ReadAsStringAsync());

        Assert.False(facts.GetProperty("verified").GetBoolean());
        var pending = Assert.Single(facts.GetProperty("pending").EnumerateArray());
        Assert.Equal(("terms", "v2"), (pending.GetProperty("document").GetString(), pending.GetProperty("version").GetString()));
    }

    [Fact]
    public async Task The_pending_check_is_known_for_a_user_from_the_bearer_check_with_and_without_pending_documents()
    {
        await StartAsync();
        await SeedAsync("u1");
        var token = await TokenAsync("u1");

        var clean = JsonElement.Parse(await (await GetAsync("/facts", token)).Content.ReadAsStringAsync());
        Assert.True(clean.GetProperty("pendingChecked").GetBoolean());
        Assert.Equal(0, clean.GetProperty("pending").GetArrayLength());

        await RequireAsync(_start);
        ExpireUserCheck("u1");
        var pending = JsonElement.Parse(await (await GetAsync("/facts", token)).Content.ReadAsStringAsync());
        Assert.True(pending.GetProperty("pendingChecked").GetBoolean());
        Assert.Equal(1, pending.GetProperty("pending").GetArrayLength());
    }

    [Fact]
    public void The_pending_check_is_unknown_for_a_principal_that_did_not_come_from_the_bearer_check()
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        var signedIn = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u1")], "Test"));

        Assert.False(anonymous.HasCheckedPendingConsents());
        Assert.False(signedIn.HasCheckedPendingConsents());
        Assert.Empty(signedIn.GetPendingConsents());
    }

    [Fact]
    public async Task An_anonymous_request_is_left_to_the_normal_authorization_answer()
    {
        await StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("/verified")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("/terms")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/open")).StatusCode);
    }

    // The user check keeps a user for a minute, so after a verify or a reset another instance may still hold the old stamp.

    private async Task RotateStampAsync(string userId)
    {
        using var scope = _host!.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityTestUser>>();
        Assert.True((await users.UpdateSecurityStampAsync((await users.FindByIdAsync(userId))!)).Succeeded);
    }

    private async Task<HttpStatusCode> MeAsync(string token) => (await GetAsync("/me", token)).StatusCode;

    [Fact]
    public async Task A_fresh_token_is_not_refused_by_a_cache_entry_with_an_older_stamp()
    {
        await StartAsync();
        await SeedAsync("u1");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(await TokenAsync("u1")));
        await RotateStampAsync("u1");

        Assert.Equal(HttpStatusCode.OK, await MeAsync(await TokenAsync("u1")));
    }

    [Fact]
    public async Task A_token_with_an_older_stamp_is_still_refused_after_the_refresh()
    {
        await StartAsync();
        await SeedAsync("u1");
        var old = await TokenAsync("u1");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(old));
        await RotateStampAsync("u1");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(await TokenAsync("u1")));

        _time.Advance(TimeSpan.FromSeconds(6));
        _commands.Clear();
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(old));
        Assert.Equal(1, _commands.UserReads);
    }

    [Fact]
    public async Task A_stale_cache_entry_is_looked_at_again_once_per_interval_and_not_more_often()
    {
        await StartAsync();
        await SeedAsync("u1");
        var old = await TokenAsync("u1");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(old));
        await RotateStampAsync("u1");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(await TokenAsync("u1")));

        // A burst of old tokens inside the interval reads nothing. After it, the first reads once and the rest read nothing.
        _commands.Clear();
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(old));
        Assert.Equal(0, _commands.UserReads);
        _time.Advance(TimeSpan.FromSeconds(6));
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(old));
        Assert.Equal(1, _commands.UserReads);

        // The stamp changes again inside the interval, so the fresh token waits for the next look.
        await RotateStampAsync("u1");
        var third = await TokenAsync("u1");
        _commands.Clear();
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(third));
        Assert.Equal(0, _commands.UserReads);
        _time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(third));
        Assert.Equal(1, _commands.UserReads);
    }

    [Fact]
    public async Task A_token_with_the_current_stamp_causes_no_extra_read()
    {
        await StartAsync();
        await SeedAsync("u1");
        var token = await TokenAsync("u1");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(token));
        _commands.Clear();

        Assert.Equal(HttpStatusCode.OK, await MeAsync(token));
        Assert.Equal(0, _commands.UserReads);
    }

    [Fact]
    public async Task An_app_that_did_not_opt_in_does_no_extra_read_for_a_token_with_another_stamp()
    {
        await StartAsync(optIn: false, filters: false);
        await SeedAsync("u1");
        var token = Craft("u1", "not-the-stamp");
        Assert.Equal(HttpStatusCode.OK, await MeAsync(token));
        _commands.Clear();

        Assert.Equal(HttpStatusCode.OK, await MeAsync(token));
        Assert.Equal(0, _commands.UserReads);
    }

    private static string Craft(string id, string stampClaim)
    {
        var handler = new JwtSecurityTokenHandler { SetDefaultTimesOnTokenCreation = false };
        var now = DateTime.UtcNow;
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([new Claim("sub", id), new Claim("sst", stampClaim)]),
            IssuedAt = now,
            NotBefore = now.AddSeconds(-5),
            Expires = now.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256Signature),
            Issuer = "appkit",
            Audience = "appkit",
        }));
    }

    [Fact]
    public async Task A_signed_in_principal_the_bearer_check_never_saw_is_refused_by_the_terms_filter()
    {
        await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, "/other");
        request.Headers.Add("X-Other", "1");

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("termsAcceptanceRequired", await ErrorJson.CodeAsync(response));
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("/other")).StatusCode);
    }

    [Fact]
    public async Task A_user_the_bearer_check_saw_with_nothing_pending_passes_the_terms_filter()
    {
        await StartAsync();
        await SeedAsync("u1");

        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/terms", await TokenAsync("u1"))).StatusCode);
    }

    [Theory]
    [InlineData("/group/a")]
    [InlineData("/group/b")]
    public async Task A_filter_on_a_group_covers_its_endpoints(string path)
    {
        await StartAsync();
        await SeedAsync("u1", verified: false);

        var response = await GetAsync(path, await TokenAsync("u1"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("emailNotVerified", await ErrorJson.CodeAsync(response));
    }

    [Fact]
    public async Task A_filter_in_an_app_that_did_not_opt_in_fails_with_a_clear_message_when_the_endpoints_are_built()
    {
        // The endpoints are built when the host starts, or at the first request at the latest.
        var error = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await StartAsync(optIn: false);
            await GetAsync("/me");
        });

        Assert.Contains("AddAppKitSelfRegistration", error.ToString(), StringComparison.Ordinal);
    }

    // Login and refresh

    [GeneratedRegex("""^\{"token":"[^"]+","refreshToken":"[^"]+"\}$""")]
    private static partial Regex OldLoginBody();

    [GeneratedRegex("""^\{"token":"[^"]+","refreshToken":"[^"]+","emailVerified":(true|false),"pendingConsents":\[\]\}$""")]
    private static partial Regex NewLoginBodyWithoutPending();

    [Fact]
    public async Task An_app_that_did_not_opt_in_gets_the_old_login_and_refresh_body_and_touches_no_consent_table()
    {
        await StartAsync(optIn: false, filters: false);
        await SeedAsync("u1");
        _commands.FailOnConsentTables = true;

        var body = await LoginBodyAsync("u1");

        Assert.Matches(OldLoginBody(), body);
        var login = JsonElement.Parse(body);
        var token = login.GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/me", token)).StatusCode);
        var refreshed = await _client.PostAsJsonAsync("/api/auth/refresh-token", new { token, refreshToken = login.GetProperty("refreshToken").GetString() });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Matches(OldLoginBody(), await refreshed.Content.ReadAsStringAsync());
        Assert.Equal(0, _commands.ConsentCommands);
    }

    [Fact]
    public async Task An_opted_in_app_adds_the_two_fields_to_login_and_refresh()
    {
        await StartAsync();
        await SeedAsync("u1");

        var body = await LoginBodyAsync("u1");

        Assert.Matches(NewLoginBodyWithoutPending(), body);
        var login = JsonElement.Parse(body);
        var token = login.GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/me", token)).StatusCode);
        Assert.True(_commands.ConsentCommands > 0);
        var refreshed = await _client.PostAsJsonAsync("/api/auth/refresh-token", new { token, refreshToken = login.GetProperty("refreshToken").GetString() });
        Assert.Matches(NewLoginBodyWithoutPending(), await refreshed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Login_and_refresh_tell_an_unverified_user_with_a_pending_document_both_facts()
    {
        await StartAsync();
        await SeedAsync("u1", verified: false);
        await RequireAsync(_start);

        var login = await LoginAsync("u1");

        Assert.False(login.GetProperty("emailVerified").GetBoolean());
        Assert.Equal(["terms=v2"], Pending(login));
        var refreshed = await _client.PostAsJsonAsync("/api/auth/refresh-token",
            new { token = login.GetProperty("token").GetString(), refreshToken = login.GetProperty("refreshToken").GetString() });
        var after = JsonElement.Parse(await refreshed.Content.ReadAsStringAsync());
        Assert.False(after.GetProperty("emailVerified").GetBoolean());
        Assert.Equal(["terms=v2"], Pending(after));
    }

    // What a pending or unverified user can still do

    [Theory]
    [InlineData("accept-terms")]
    [InlineData("verify-email")]
    [InlineData("resend-verification")]
    [InlineData("refresh-token")]
    [InlineData("logout")]
    [InlineData("export")]
    [InlineData("delete")]
    public async Task An_unverified_user_who_must_accept_terms_can_still_call(string route)
    {
        await StartAsync();
        var code = await SeedAsync("u1", verified: false);
        await RequireAsync(_start);
        var login = await LoginAsync("u1");
        var token = login.GetProperty("token").GetString()!;
        var refreshToken = login.GetProperty("refreshToken").GetString()!;
        var emailBlock = await GetAsync("/verified", token);
        Assert.Equal("emailNotVerified", await ErrorJson.CodeAsync(emailBlock));
        Assert.Equal("termsAcceptanceRequired", await ErrorJson.CodeAsync(await GetAsync("/terms", token)));

        var (expected, response) = route switch
        {
            "accept-terms" => (HttpStatusCode.NoContent, await AcceptTermsAsync(new { termsVersion = "v2" }, token)),
            "verify-email" => (HttpStatusCode.OK, await SendAsync(HttpMethod.Post, "/api/auth/verify-email", new { code }, token)),
            "resend-verification" => (HttpStatusCode.OK, await SendAsync(HttpMethod.Post, "/api/auth/resend-verification", null, token)),
            "refresh-token" => (HttpStatusCode.OK, await SendAsync(HttpMethod.Post, "/api/auth/refresh-token", new { token, refreshToken }, null)),
            "logout" => (HttpStatusCode.NoContent, await SendAsync(HttpMethod.Post, "/api/auth/logout", new { refreshToken }, null)),
            "export" => (HttpStatusCode.OK, await GetAsync("/api/users/u1/export", token)),
            _ => (HttpStatusCode.NoContent, await SendAsync(HttpMethod.Delete, "/api/users/u1/account", null, token)),
        };

        Assert.Equal(expected, response.StatusCode);
    }
}
