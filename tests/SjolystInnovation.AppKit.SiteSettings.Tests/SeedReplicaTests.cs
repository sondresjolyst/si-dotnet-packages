using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace SjolystInnovation.AppKit.SiteSettings.Tests;

/// <summary>Runs the legal page seed in two replicas at the same moment against one empty PostgreSQL database.</summary>
public sealed class SeedReplicaTests
{
    // Each round is a new empty database, so the replicas meet the empty tables again and again.
    private const int Rounds = 8;

    private static ServiceProvider Replica(string connectionString)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddDbContext<TestDbContext>(o => o.UseNpgsql(connectionString));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Two_replicas_seeding_the_legal_pages_together_leave_each_page_and_revision_once()
    {
        LegalPageSeed[] pages = [new("terms", "no", "Vilkår", "## Vilkår"), new("terms", "en", "Terms", "## Terms"), new("privacy", "no", "Personvern", "## Personvern"), new("privacy", "en", "Privacy", "## Privacy")];
        for (var round = 0; round < Rounds; round++)
        {
            await using var database = await PostgresDb.CreateAsync();
            await using var first = Replica(database.ConnectionString);
            await using var second = Replica(database.ConnectionString);
            using (var scope = first.CreateScope())
                await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync();

            var start = new TaskCompletionSource();
            var runs = new[] { first, second }.Select(replica => Task.Run(async () =>
            {
                await start.Task;
                await replica.SeedAppKitLegalPagesAsync<TestDbContext>(pages);
            })).ToArray();
            start.SetResult();
            await Task.WhenAll(runs);

            using var read = first.CreateScope();
            var db = read.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Equal(["privacy/en", "privacy/no", "terms/en", "terms/no"], (await db.LegalPages.ToListAsync()).Select(p => $"{p.Key}/{p.Locale}").Order().ToList());
            Assert.Equal(4, await db.Set<LegalPageRevision>().CountAsync());
        }
    }
}
