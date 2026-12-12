using System.Data;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SjolystInnovation.AppKit.Auth;

/// <summary>
/// Runs a seed helper's work under a PostgreSQL advisory lock, so replicas that start together take turns.
/// The work and the lock share one transaction on the context of the Identity store. The lock is released
/// when the transaction ends. On any other provider the work runs without a lock.
/// </summary>
internal static partial class SeedLock
{
    private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    // Each helper has its own key, so the helpers do not wait for each other.
    internal const long RolesKey = 0x4150_504B_4954_0101;
    internal const long FirstAdminKey = 0x4150_504B_4954_0102;

    /// <summary>
    /// Runs <paramref name="work"/> in the execution strategy and in a transaction that holds the lock for
    /// <paramref name="key"/>. The strategy may run it more than once. The transaction commits when it returns.
    /// </summary>
    internal static async Task RunAsync(IServiceProvider services, object store, long key, ILogger logger,
        Func<CancellationToken, Task> work, CancellationToken cancellationToken = default)
    {
        var db = ContextOf(store);
        if (db is null)
        {
            if (ProviderOf(services, store) == NpgsqlProvider)
                Log.NoLock(logger);
            await work(cancellationToken);
            return;
        }
        if (db.Database.ProviderName != NpgsqlProvider)
        {
            await work(cancellationToken);
            return;
        }

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", ct);
            await work(ct);
            await transaction.CommitAsync(ct);
        }, cancellationToken);
    }

    private static DbContext? ContextOf(object store) =>
        store.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(p => p.Name == "Context")?.GetValue(store) as DbContext;

    private static string? ProviderOf(IServiceProvider services, object store)
    {
        for (var type = store.GetType(); type is not null; type = type.BaseType)
        {
            foreach (var argument in type.GetGenericArguments())
            {
                if (typeof(DbContext).IsAssignableFrom(argument) && services.GetService(argument) is DbContext db)
                    return db.Database.ProviderName;
            }
        }
        return null;
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "The seed ran without a lock, because the Identity store has no Context property.")]
        public static partial void NoLock(ILogger logger);
    }
}
