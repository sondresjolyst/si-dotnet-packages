using System.Data.Common;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>An app's gallery entry that must keep its image.</summary>
public class GalleryItem
{
    public int Id { get; set; }
    public required string ContentImageId { get; set; }
    public ContentImage? ContentImage { get; set; }
}

/// <summary>An app's step whose image is optional.</summary>
public class RecipeStep
{
    public int Id { get; set; }
    public string? ContentImageId { get; set; }
    public ContentImage? ContentImage { get; set; }
}

public class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
{
    public DbSet<GalleryItem> GalleryItems => Set<GalleryItem>();
    public DbSet<RecipeStep> RecipeSteps => Set<RecipeStep>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddAppKitContentImages();
        modelBuilder.Entity<GalleryItem>().HasOne(g => g.ContentImage).WithMany().HasForeignKey(g => g.ContentImageId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<RecipeStep>().HasOne(s => s.ContentImage).WithMany().HasForeignKey(s => s.ContentImageId).OnDelete(DeleteBehavior.SetNull);
    }
}

/// <summary>Fails every save while <see cref="Fail"/> is set, to stand in for a database that is down.</summary>
public sealed class FailingSaves : SaveChangesInterceptor
{
    public bool Fail { get; set; }

    private int _count;

    /// <summary>The number of saves tried.</summary>
    public int Count => Volatile.Read(ref _count);

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return Fail ? throw new DbUpdateException("The database is down.") : ValueTask.FromResult(result);
    }
}

/// <summary>A database error that PostgreSQL raises to break a deadlock.</summary>
public sealed class DeadlockException() : DbException("deadlock detected")
{
    public override string SqlState => "40P01";
}

/// <summary>
/// Fails the first save once <see cref="ImageId"/> is set, as a deadlock would. The next query then adds a step
/// that references the image, as another request could before the cleanup tries again.
/// </summary>
public sealed class DeadlockOnFirstSave : ISaveChangesInterceptor, IDbCommandInterceptor
{
    private bool _addReference;

    public string? ImageId { get; set; }

    public bool Failed { get; private set; }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (ImageId is null || Failed)
            return ValueTask.FromResult(result);
        Failed = true;
        _addReference = true;
        throw new DeadlockException();
    }

    public async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (_addReference)
        {
            _addReference = false;
            await using var insert = command.Connection!.CreateCommand();
            insert.Transaction = command.Transaction;
            insert.CommandText = $"INSERT INTO \"RecipeSteps\" (\"ContentImageId\") VALUES ('{ImageId}')";
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        return result;
    }
}

/// <summary>Wraps the image store, so a test can fail writes, as a full disk would, or hold them.</summary>
public sealed class FlakyStore(IAppKitFileStore inner) : IAppKitFileStore
{
    public bool FailWrites { get; set; }

    /// <summary>A file name the store refuses, as it refuses a rendition over the size limit.</summary>
    public string? Refuse { get; set; }

    /// <summary>While set, every write waits for it.</summary>
    public TaskCompletionSource? Hold { get; set; }

    /// <summary>Completes when a write starts after <see cref="HoldWrites"/>.</summary>
    public TaskCompletionSource WriteStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Makes the next writes wait for <see cref="Hold"/>.</summary>
    public TaskCompletionSource HoldWrites()
    {
        WriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<StoredFile> SaveAsync(Stream content, string fileName, CancellationToken cancellationToken = default)
    {
        WriteStarted.TrySetResult();
        if (Hold is { } hold)
            await hold.Task;
        if (fileName == Refuse)
            throw new AppKitFileRefusedException();
        return FailWrites ? throw new IOException("The disk is full.") : await inner.SaveAsync(content, fileName, cancellationToken);
    }

    public Task<Stream> OpenReadAsync(string storedPath, CancellationToken cancellationToken = default) => inner.OpenReadAsync(storedPath, cancellationToken);

    public Task<bool> ExistsAsync(string storedPath, CancellationToken cancellationToken = default) => inner.ExistsAsync(storedPath, cancellationToken);

    public Task DeleteAsync(string storedPath, CancellationToken cancellationToken = default) => inner.DeleteAsync(storedPath, cancellationToken);
}

/// <summary>Signs a request in with the roles in <c>X-Test-Roles</c>.</summary>
internal sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-Roles", out var roles))
            return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "u1") };
        claims.AddRange(roles.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim(ClaimTypes.Role, r)));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), "Test")));
    }
}

/// <summary>
/// A test server with the content image endpoints and a temporary image directory, on SQLite in memory or on
/// the PostgreSQL database given to <see cref="StartAsync"/>.
/// </summary>
public sealed class TestApp : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private string? _file;
    private string? _postgres;
    private IHost _host = default!;

    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"appkit-images-{Guid.NewGuid():N}");
    public FailingSaves Saves { get; } = new();
    public FakeTimeProvider Time { get; } = new();
    public HttpClient Client { get; private set; } = default!;
    public FlakyStore Flaky => (FlakyStore)Store;
    public IServiceProvider Services => _host.Services;

    /// <summary>
    /// Starts the app. Pass <paramref name="file"/> for concurrent requests, so each request gets its own
    /// connection to a database file instead of sharing the one in-memory connection. Pass
    /// <paramref name="postgres"/> to run on that PostgreSQL database instead, retrying transient failures
    /// when <paramref name="retryOnFailure"/> is set. <paramref name="interceptor"/> goes on every context.
    /// </summary>
    public static async Task<TestApp> StartAsync(Action<AppKitContentImagesEndpointOptions>? endpoints = null, Dictionary<string, string?>? storage = null, bool file = false,
        string? postgres = null, IInterceptor? interceptor = null, bool retryOnFailure = false, bool flaky = false)
    {
        var app = new TestApp { _postgres = postgres };
        if (file)
            app._file = Path.Combine(Path.GetTempPath(), $"appkit-images-{Guid.NewGuid():N}.db");
        else if (postgres is null)
            await app._connection.OpenAsync();
        var settings = new Dictionary<string, string?>
        {
            ["Storage:ImagesPath"] = app.Root,
            ["Storage:MaxImageBytes"] = "5242880",
        };
        foreach (var (key, value) in storage ?? [])
            settings[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        app._host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddDbContext<TestDbContext>(o =>
                    {
                        if (postgres is not null)
                            o.UseNpgsql(postgres, n =>
                            {
                                if (retryOnFailure)
                                    n.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), null);
                            });
                        else if (app._file is null)
                            o.UseSqlite((DbConnection)app._connection);
                        else
                            o.UseSqlite($"Data Source={app._file};Pooling=False");
                        o.AddInterceptors(app.Saves);
                        if (interceptor is not null)
                            o.AddInterceptors(interceptor);
                    });
                    s.AddSingleton<TimeProvider>(app.Time);
                    s.AddAppKitContentImages<TestDbContext>(configuration.GetSection("Storage"));
                    if (flaky)
                    {
                        var store = s.Single(d => d.IsKeyedService && Equals(d.ServiceKey, AppKitContentImages.StoreName) && d.ServiceType == typeof(IAppKitFileStore));
                        var factory = store.KeyedImplementationFactory!;
                        s.Remove(store);
                        s.AddKeyedSingleton<IAppKitFileStore>(AppKitContentImages.StoreName, (sp, key) => new FlakyStore((IAppKitFileStore)factory(sp, key)));
                    }
                    s.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
                    s.AddAuthorization(o =>
                    {
                        o.AddPolicy("Admin", p => p.RequireRole("Admin"));
                        o.AddPolicy("Owner", p => p.RequireRole("Owner"));
                    });
                    s.AddRouting();
                })
                .Configure(web =>
                {
                    web.UseRouting();
                    web.UseAuthentication();
                    web.UseAuthorization();
                    web.UseEndpoints(e => e.MapAppKitContentImages<TestDbContext>(configure: endpoints));
                }))
            .Build();
        using (var scope = app._host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync();
        await app._host.StartAsync();
        app.Client = app._host.GetTestClient();
        return app;
    }

    public IAppKitFileStore Store => Services.GetRequiredKeyedService<IAppKitFileStore>(AppKitContentImages.StoreName);

    /// <summary>Signals the app to stop, as a pod shutdown does. The test server keeps serving until disposed.</summary>
    public void StopApplication() => Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

    internal ImageProcessor Processor => Services.GetRequiredService<ImageProcessor>();

    internal VariantBackfill Backfill => Services.GetRequiredService<VariantBackfill>();

    /// <summary>
    /// Opens a context of its own on the app's database file or PostgreSQL database, as another instance of
    /// the app would. Not for the in-memory database.
    /// </summary>
    public TestDbContext Open(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<TestDbContext>();
        if (_postgres is not null)
            options.UseNpgsql(_postgres);
        else if (_file is not null)
            options.UseSqlite($"Data Source={_file};Pooling=False");
        else
            throw new InvalidOperationException("Start the app with a database file or PostgreSQL.");
        return new TestDbContext(options.AddInterceptors(interceptors).Options);
    }

    public string[] Files() => Directory.Exists(Root) ? Directory.GetFiles(Root).Select(f => Path.GetFileName(f)).ToArray() : [];

    public async Task<T> WithDbAsync<T>(Func<TestDbContext, Task<T>> action)
    {
        using var scope = _host.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<TestDbContext>());
    }

    public async Task<T> WithServiceAsync<T>(Func<IContentImageService, TestDbContext, Task<T>> action)
    {
        using var scope = _host.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<IContentImageService>(), scope.ServiceProvider.GetRequiredService<TestDbContext>());
    }

    /// <summary>Adds an image row for a file written straight to the directory, as for an image uploaded before renditions existed.</summary>
    public async Task<string> SeedAsync(byte[] file, string extension, string contentType, int width = 0, int height = 0)
    {
        var storedPath = $"{Guid.NewGuid():N}{extension}";
        Directory.CreateDirectory(Root);
        await File.WriteAllBytesAsync(Path.Combine(Root, storedPath), file);
        var image = new ContentImage { FileName = $"old{extension}", ContentType = contentType, StoredPath = storedPath, SizeBytes = file.Length, Width = width, Height = height };
        await WithDbAsync(async db =>
        {
            db.Add(image);
            return await db.SaveChangesAsync();
        });
        return image.Id;
    }

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null, string? roles = "Admin", string? accept = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        if (roles is not null)
            request.Headers.Add("X-Test-Roles", roles);
        if (accept is not null)
            request.Headers.TryAddWithoutValidation("Accept", accept);
        return Client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _connection.DisposeAsync();
        if (_file is not null)
        {
            SqliteConnection.ClearAllPools();
            File.Delete(_file);
        }
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }
}
