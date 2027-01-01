using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.Hosting.Tests;

public sealed class ReplicaDbContext(DbContextOptions<ReplicaDbContext> options) : DbContext(options);

[DbContext(typeof(ReplicaDbContext))]
[Migration("20260101000000_CreatePeople")]
public sealed class CreatePeople : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""CREATE TABLE "People" ("Id" integer PRIMARY KEY)""");
}

// The sleep stands in for a slow data migration or index build, which keeps the other replicas waiting.
[DbContext(typeof(ReplicaDbContext))]
[Migration("20260102000000_AddEmail")]
public sealed class AddEmail : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("SELECT pg_sleep(0.5)");
        migrationBuilder.Sql("""ALTER TABLE "People" ADD COLUMN "Email" text""");
    }
}

[DbContext(typeof(ReplicaDbContext))]
[Migration("20260103000000_AddPhone")]
public sealed class AddPhone : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""ALTER TABLE "People" ADD COLUMN "Phone" text""");
}

public sealed class MigrationReplicaTests
{
    private const int Rounds = 2;
    private const int Replicas = 3;

    private static ServiceProvider Replica(string connectionString) =>
        new ServiceCollection()
            .AddLogging()
            .AddDbContext<ReplicaDbContext>(o => o
                .UseNpgsql(connectionString)
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)))
            .BuildServiceProvider();

    [Fact]
    public async Task Replicas_that_start_together_on_an_empty_database_apply_each_migration_once()
    {
        var configuration = new ConfigurationBuilder().Build();
        for (var round = 0; round < Rounds; round++)
        {
            await using var database = await PostgresDb.CreateAsync();
            var replicas = Enumerable.Range(0, Replicas).Select(_ => Replica(database.ConnectionString)).ToList();
            try
            {
                var start = new TaskCompletionSource();
                var runs = replicas.Select(replica => Task.Run(async () =>
                {
                    await start.Task;
                    await replica.MigrateAppKitDatabaseAsync<ReplicaDbContext>(configuration);
                })).ToArray();
                start.SetResult();
                await Task.WhenAll(runs);

                await using var connection = new NpgsqlConnection(database.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""SELECT count(*) FROM "__EFMigrationsHistory" """, connection);
                Assert.Equal(3L, await command.ExecuteScalarAsync());
            }
            finally
            {
                foreach (var replica in replicas)
                    await replica.DisposeAsync();
            }
        }
    }
}
