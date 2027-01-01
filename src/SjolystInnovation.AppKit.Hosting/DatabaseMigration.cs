using System.Data;
using System.Data.Common;
using System.Net.Sockets;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SjolystInnovation.AppKit.Hosting;

/// <summary>The options for <see cref="DatabaseMigrationExtensions.MigrateAppKitDatabaseAsync{TContext}"/>.</summary>
public sealed class AppKitMigrationOptions
{
    /// <summary>
    /// The command timeout while migrations run, for example to let an index build on a large table
    /// finish. The previous timeout comes back afterward. Defaults to <c>null</c>, which keeps the
    /// provider's timeout.
    /// </summary>
    public TimeSpan? CommandTimeout { get; set; }

    /// <summary>
    /// The number of retries when the database cannot be reached, for example while it starts next to
    /// the app. A failing migration is never retried. Defaults to 5.
    /// </summary>
    public int Retries { get; set; } = 5;

    /// <summary>The wait before the first retry. Each later wait is twice as long. Defaults to 2 seconds.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);
}

/// <summary>Applies pending Entity Framework Core migrations when the app starts.</summary>
public static partial class DatabaseMigrationExtensions
{
    internal const string AutoMigrateKey = "Database:AutoMigrate";
    internal const string LogCategory = "SjolystInnovation.AppKit.Hosting.Migrations";

    /// <summary>
    /// Applies the pending migrations of <typeparamref name="TContext"/> in a new scope, unless
    /// <c>Database:AutoMigrate</c> is <c>false</c>. If the database cannot be reached, the check for
    /// pending migrations is retried with a growing wait. A failing migration is not retried. On PostgreSQL,
    /// instances that start together migrate one at a time.
    /// </summary>
    /// <param name="services">The app's root service provider, such as <c>app.Services</c>.</param>
    /// <param name="configuration">The configuration that holds <c>Database:AutoMigrate</c>. It defaults to <c>true</c>.</param>
    /// <param name="configure">A callback that sets the command timeout and the retries.</param>
    /// <param name="cancellationToken">The token that cancels the migration and the waits between retries.</param>
    public static async Task MigrateAppKitDatabaseAsync<TContext>(
        this IServiceProvider services,
        IConfiguration configuration,
        Action<AppKitMigrationOptions>? configure = null,
        CancellationToken cancellationToken = default)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new AppKitMigrationOptions();
        configure?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Retries);

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory);
        if (!configuration.GetValue(AutoMigrateKey, true))
        {
            Log.Skipped(logger);
            return;
        }

        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TContext>().Database;

        var pending = (await GetPendingWithRetriesAsync(database, options, logger, cancellationToken)).ToList();
        if (pending.Count == 0)
        {
            Log.NonePending(logger);
            return;
        }

        await using var migrationLock = await MigrationLock.AcquireAsync(database, logger, cancellationToken);
        if (migrationLock is not null)
        {
            pending = (await database.GetPendingMigrationsAsync(cancellationToken)).ToList();
            if (pending.Count == 0)
            {
                Log.NonePending(logger);
                return;
            }
        }

        var names = string.Join(", ", pending);
        Log.Applying(logger, pending.Count, names);
        var previousTimeout = database.GetCommandTimeout();
        try
        {
            if (options.CommandTimeout is { } timeout)
                database.SetCommandTimeout(timeout);
            await database.MigrateAsync(cancellationToken);
        }
        finally
        {
            database.SetCommandTimeout(previousTimeout);
        }
    }

    /// <summary>
    /// A PostgreSQL session advisory lock on a connection of its own, held while the migrations run, so
    /// instances that start together migrate one at a time. The history table lock that Npgsql takes for
    /// EF Core ends with each migration's transaction, see https://github.com/npgsql/efcore.pg/issues/4162.
    /// </summary>
    // This lock can go once Npgsql holds a session lock for migrations (npgsql/efcore.pg#4163) or EF Core reads the history again under its lock (dotnet/efcore#39868).
    internal sealed class MigrationLock : IAsyncDisposable
    {
        private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

        // Next to the AppKit seed lock keys 0x4150_504B_4954_01xx (Auth) and 0x4150_504B_4954_02xx (SiteSettings).
        internal const long Key = 0x4150_504B_4954_0301;

        private const int UnlockTimeoutSeconds = 5;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

        private readonly DbConnection _connection;
        private readonly ILogger _logger;

        private MigrationLock(DbConnection connection, ILogger logger)
        {
            _connection = connection;
            _logger = logger;
        }

        /// <summary>
        /// Waits for the lock with no deadline. Returns null on any other provider. Throws if the Npgsql
        /// connection cannot be cloned, so the migrations never run without the lock.
        /// </summary>
        internal static async Task<MigrationLock?> AcquireAsync(DatabaseFacade database, ILogger logger, CancellationToken cancellationToken)
        {
            if (database.ProviderName != NpgsqlProvider)
                return null;

            // A clone keeps the password and callbacks of a data source, which the connection string can lack.
            var connection = (DbConnection)((ICloneable)database.GetDbConnection()).Clone();
            try
            {
                // Opened outside any ambient transaction, so the polls below never run inside one.
                using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
                    await connection.OpenAsync(cancellationToken);
                Log.WaitingForLock(logger);
                // Polling holds no snapshot between tries. A CREATE INDEX CONCURRENTLY of the instance that holds
                // the lock waits for every older snapshot, so it would wait for a blocking pg_advisory_lock forever.
                while (await ExecuteAsync(connection, $"SELECT pg_try_advisory_lock({Key})", cancellationToken) is not true)
                    await Task.Delay(PollInterval, cancellationToken);
                Log.LockTaken(logger);
                return new MigrationLock(connection, logger);
            }
            catch
            {
                if (connection.State == ConnectionState.Open)
                    await TryUnlockAfterCancelAsync(connection, logger);
                await connection.DisposeAsync();
                throw;
            }
        }

        // A cancel can arrive after the server granted the lock, and a pooled session would keep it. The
        // session holds no other advisory lock.
        private static async Task TryUnlockAfterCancelAsync(DbConnection connection, ILogger logger)
        {
            try
            {
                await ExecuteAsync(connection, "SELECT pg_advisory_unlock_all()", CancellationToken.None, UnlockTimeoutSeconds);
            }
            catch (Exception ex)
            {
                Log.UnlockFailed(logger, ex);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (await ExecuteAsync(_connection, $"SELECT pg_advisory_unlock({Key})", CancellationToken.None) is not true)
                    Log.LockNotHeld(_logger);
            }
            catch (Exception ex)
            {
                // A failed release must not replace the exception of a failed migration.
                Log.UnlockFailed(_logger, ex);
            }
            finally
            {
                await _connection.DisposeAsync();
            }
        }

        private static async Task<object?> ExecuteAsync(DbConnection connection, string sql, CancellationToken cancellationToken, int timeoutSeconds = 0)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = timeoutSeconds;
            return await command.ExecuteScalarAsync(cancellationToken);
        }
    }

    private static async Task<IEnumerable<string>> GetPendingWithRetriesAsync(
        DatabaseFacade database,
        AppKitMigrationOptions options,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await database.GetPendingMigrationsAsync(cancellationToken);
            }
            catch (Exception ex) when (attempt < options.Retries && IsTransient(ex))
            {
                var delay = options.RetryDelay * Math.Pow(2, attempt);
                Log.Retrying(logger, ex, attempt + 1, options.Retries, delay);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Checks whether an exception or one of its inner exceptions is a connection failure that can pass,
    /// such as a provider error marked transient, a socket error, or a timeout.
    /// </summary>
    internal static bool IsTransient(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is DbException { IsTransient: true } or SocketException or TimeoutException)
                return true;
        }
        return false;
    }

    internal static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Skipping migrations because Database:AutoMigrate is false.")]
        public static partial void Skipped(ILogger logger);

        [LoggerMessage(Level = LogLevel.Debug, Message = "No pending migrations.")]
        public static partial void NonePending(ILogger logger);

        [LoggerMessage(Level = LogLevel.Information, Message = "Applying {Count} pending migration(s): {Migrations}")]
        public static partial void Applying(ILogger logger, int count, string migrations);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Database unreachable. Retry {Attempt} of {Retries} in {Delay}.")]
        public static partial void Retrying(ILogger logger, Exception exception, int attempt, int retries, TimeSpan delay);

        [LoggerMessage(Level = LogLevel.Information, Message = "Waiting for the migration lock.")]
        public static partial void WaitingForLock(ILogger logger);

        [LoggerMessage(Level = LogLevel.Information, Message = "Took the migration lock.")]
        public static partial void LockTaken(ILogger logger);

        [LoggerMessage(Level = LogLevel.Warning, Message = "The migration lock was not held when it was released.")]
        public static partial void LockNotHeld(ILogger logger);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not release the migration lock. Other instances wait until its session ends.")]
        public static partial void UnlockFailed(ILogger logger, Exception exception);
    }
}
