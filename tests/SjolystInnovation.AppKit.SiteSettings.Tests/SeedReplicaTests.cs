using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.SiteSettings.Tests;

/// <summary>Runs the legal page seed in two replicas at the same moment against one empty PostgreSQL database.</summary>
public sealed class SeedReplicaTests
{
    private const int Rounds = 8;

    private static ServiceProvider Replica(string connectionString, bool retry = false)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddDbContext<TestDbContext>(o => o.UseNpgsql(connectionString, n => { if (retry) n.EnableRetryOnFailure(); }));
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

    [Fact]
    public async Task Seeding_works_with_a_retrying_execution_strategy()
    {
        await using var database = await PostgresDb.CreateAsync();
        await using var replica = Replica(database.ConnectionString, retry: true);
        using (var scope = replica.CreateScope())
            await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync();

        await replica.SeedAppKitLegalPagesAsync<TestDbContext>([new("terms", "en", "Terms", "## Terms")]);

        using var read = replica.CreateScope();
        Assert.Single(await read.ServiceProvider.GetRequiredService<TestDbContext>().LegalPages.ToListAsync());
    }
}
