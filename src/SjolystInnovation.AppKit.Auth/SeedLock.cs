using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace SjolystInnovation.AppKit.Auth;

/// <summary>
/// Makes replicas that start together run a seed helper one at a time. On PostgreSQL the helper opens a
/// transaction on the context that Identity's store uses and takes an advisory lock inside it. The lock is
/// released when the transaction ends, also when the helper throws. On any other provider there is no lock.
/// </summary>
internal sealed class SeedLock : IAsyncDisposable
{
    private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    // Each helper has its own key, so the helpers do not wait for each other.
    internal const long RolesKey = 0x4150_504B_4954_0101;
    internal const long FirstAdminKey = 0x4150_504B_4954_0102;

    private readonly IDbContextTransaction? _transaction;

    private SeedLock(IDbContextTransaction? transaction) => _transaction = transaction;

    /// <summary>
    /// Takes the lock for <paramref name="key"/>. <paramref name="store"/> is an Identity store. It keeps its
    /// <see cref="DbContext"/> in a public <c>Context</c> property, and every save the store makes then runs in
    /// the transaction that holds the lock. A store without that property gets no lock.
    /// </summary>
    internal static async Task<SeedLock> TakeAsync(object store, long key, CancellationToken cancellationToken = default)
    {
        if (store.GetType().GetProperty("Context")?.GetValue(store) is not DbContext { Database.ProviderName: NpgsqlProvider } db)
            return new SeedLock(null);

        // Raw SQL because EF Core has no advisory lock API.
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", cancellationToken);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
        return new SeedLock(transaction);
    }

    /// <summary>Stores what the helper wrote and releases the lock.</summary>
    internal Task CommitAsync(CancellationToken cancellationToken = default) => _transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>Releases the lock. What was not committed is rolled back.</summary>
    public ValueTask DisposeAsync() => _transaction?.DisposeAsync() ?? ValueTask.CompletedTask;
}
