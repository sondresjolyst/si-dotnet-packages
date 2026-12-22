using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using SjolystInnovation.AppKit.Auth;
using SjolystInnovation.AppKit.Tests;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public class McpTestUser : IdentityUser, IAppKitAccount
{
    public string FirstName { get; set; } = "Test";

    public string LastName { get; set; } = "User";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public bool IsDeleted { get; set; }

    public DateTime? DeletedAt { get; set; }

    /// <summary>The test's stand-in for an app's own "active" flag, read by the isActive function.</summary>
    public bool Disabled { get; set; }
}

public class McpTestDbContext(DbContextOptions<McpTestDbContext> options) : IdentityDbContext<McpTestUser>(options), IAuthDbContext
{
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.AddAppKitRefreshTokens<McpTestUser>();
        builder.UseAppKitMcp();
    }
}

/// <summary>Answers client_id lookups from a table the test fills, in place of fetching metadata documents.</summary>
internal sealed class StubClientResolver : IMcpClientResolver
{
    private readonly Dictionary<string, McpClientResult> _clients = new(StringComparer.Ordinal);

    private int _calls;

    public int Calls => _calls;

    public void Allow(string clientId, string name, params string[] redirectUris) =>
        _clients[clientId] = McpClientResult.Ok(new McpClientDocument(clientId, name, redirectUris));

    public void Refuse(string clientId) => _clients[clientId] = McpClientResult.Fail("Refused by the test.");

    public void MakeUnavailable(string clientId) =>
        _clients[clientId] = McpClientResult.TemporarilyUnavailable("Unavailable in the test.");

    public Task<McpClientResult> ResolveAsync(string clientId, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(_clients.TryGetValue(clientId, out var result)
            ? result
            : McpClientResult.Fail("Unknown to the test."));
    }
}

/// <summary>
/// A WebApplication on a TestServer with Identity, the MCP authorization server on a fresh PostgreSQL database,
/// a stub client resolver and a fake clock. The client talks https to <see cref="Issuer"/> and does not follow
/// redirects. Without <c>APPKIT_TEST_POSTGRES</c> the test is skipped.
/// </summary>
internal sealed class TestHost : IAsyncDisposable
{
    public const string Issuer = "https://localhost/";
    public const string ResourceUrl = "https://localhost/mcp";
    public const string ClientId = "https://claude.ai/oauth/mcp-oauth-client-metadata";
    public const string Callback = "https://claude.ai/api/mcp/auth_callback";

    private readonly PostgresDb _db;
    private readonly WebApplication _app;

    private TestHost(PostgresDb db, WebApplication app, StubClientResolver clients, FakeTimeProvider time)
    {
        _db = db;
        _app = app;
        Clients = clients;
        Time = time;
        Client = app.GetTestClient();
        Client.BaseAddress = new Uri(Issuer);
    }

    public HttpClient Client { get; }

    public StubClientResolver Clients { get; }

    public FakeTimeProvider Time { get; }

    public IServiceProvider Services => _app.Services;

    /// <summary>
    /// Starts the host. <paramref name="endpoints"/> replaces the default <c>MapAppKitMcpOAuth()</c> call,
    /// so a test can map its own authorize endpoint. Tests pass extra services through <paramref name="services"/>.
    /// <paramref name="pathBase"/>, when given, runs <c>UsePathBase</c> before routing.
    /// </summary>
    public static async Task<TestHost> StartAsync(
        Action<AppKitMcpOptions>? configure = null,
        Action<IServiceCollection>? services = null,
        Action<IEndpointRouteBuilder>? endpoints = null,
        string environment = "Development",
        Func<McpTestUser, bool>? isActive = null,
        string? pathBase = null)
    {
        var db = await PostgresDb.CreateAsync();
        try
        {
            var clients = new StubClientResolver();
            clients.Allow(ClientId, "Claude", Callback);
            var time = new FakeTimeProvider(DateTimeOffset.UtcNow);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mcp:Issuer"] = Issuer,
                ["Mcp:ResourceUrl"] = ResourceUrl,
                ["Mcp:RequiredRole"] = "Admin",
                ["Mcp:AllowedClientHosts:0"] = "claude.ai",
                ["Mcp:AllowedRedirectUris:0"] = Callback,
            });
            builder.Services.AddDbContext<McpTestDbContext>(o => o.UseNpgsql(db.ConnectionString));
            builder.Services.AddSingleton<TimeProvider>(time);
            builder.Services.AddAuthorization();
            builder.Services.AddAppKitIdentity<McpTestUser, McpTestDbContext>();
            builder.Services.AddAppKitMcp<McpTestUser, McpTestDbContext>(builder.Configuration.GetSection("Mcp"), configure, isActive);
            builder.Services.RemoveAll<IMcpClientResolver>();
            builder.Services.AddSingleton<IMcpClientResolver>(clients);
            services?.Invoke(builder.Services);

            var app = builder.Build();
            if (pathBase is not null)
            {
                app.UsePathBase(pathBase);
            }

            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            if (endpoints is null)
            {
                app.MapAppKitMcpOAuth();
            }
            else
            {
                endpoints(app);
            }

            using (var scope = app.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<McpTestDbContext>().Database.EnsureCreatedAsync();
            }

            await app.StartAsync();
            return new TestHost(db, app, clients, time);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// A client that keeps cookies like a browser, talks https to <see cref="Issuer"/> and does not follow redirects.
    /// It sends <paramref name="language"/> as Accept-Language when given.
    /// </summary>
    public HttpClient CreateBrowser(string? language = null)
    {
        var client = new HttpClient(new CookieHandler(_app.GetTestServer().CreateHandler())) { BaseAddress = new Uri(Issuer) };
        if (language is not null)
        {
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        }

        return client;
    }

    /// <summary>Stores Set-Cookie answers and sends the matching cookies, with their path and Secure rules.</summary>
    private sealed class CookieHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly System.Net.CookieContainer _cookies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var header = _cookies.GetCookieHeader(uri);
            if (header.Length > 0)
            {
                request.Headers.Add("Cookie", header);
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    _cookies.SetCookies(uri, value);
                }
            }

            return response;
        }
    }

    public const string AdminEmail = "admin@example.com";
    public const string Password = "Password1";

    /// <summary>Creates a user with <see cref="Password"/> and the given roles, creating the roles as needed. Returns the user id.</summary>
    public async Task<string> CreateUserAsync(string email = AdminEmail, params string[] roles)
    {
        using var scope = Services.CreateScope();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in roles)
        {
            if (!await roleManager.RoleExistsAsync(role))
            {
                Check(await roleManager.CreateAsync(new IdentityRole(role)));
            }
        }

        var users = scope.ServiceProvider.GetRequiredService<UserManager<McpTestUser>>();
        var user = new McpTestUser { UserName = email, Email = email, EmailConfirmed = true };
        Check(await users.CreateAsync(user, Password));
        if (roles.Length > 0)
        {
            Check(await users.AddToRolesAsync(user, roles));
        }

        return user.Id;
    }

    /// <summary>Runs <paramref name="change"/> on the stored user, as an admin action between requests would.</summary>
    public async Task ChangeUserAsync(string userId, Func<UserManager<McpTestUser>, McpTestUser, Task<IdentityResult>> change)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<McpTestUser>>();
        var user = await users.FindByIdAsync(userId) ?? throw new InvalidOperationException("No such user.");
        Check(await change(users, user));
    }

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(string.Join(" ", result.Errors.Select(e => e.Description)));
        }
    }

    /// <summary>A fresh PKCE verifier and its S256 challenge.</summary>
    public static (string Verifier, string Challenge) Pkce()
    {
        var verifier = Base64UrlTextEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64UrlTextEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    /// <summary>
    /// The query of a valid authorize request. Pass a value to replace a parameter, or null to leave it out.
    /// </summary>
    public static Dictionary<string, string?> AuthorizeParameters(string challenge) => new()
    {
        ["response_type"] = "code",
        ["client_id"] = ClientId,
        ["redirect_uri"] = Callback,
        ["scope"] = "content:read content:write",
        ["state"] = "state-123",
        ["code_challenge"] = challenge,
        ["code_challenge_method"] = "S256",
        ["resource"] = ResourceUrl,
    };

    public static string AuthorizeUrl(IDictionary<string, string?> parameters) =>
        QueryHelpers.AddQueryString("/oauth/authorize", parameters.Where(p => p.Value is not null));

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _db.DisposeAsync();
    }
}
