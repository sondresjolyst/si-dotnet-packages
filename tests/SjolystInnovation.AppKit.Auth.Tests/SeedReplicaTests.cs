using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using SjolystInnovation.AppKit.Tests;
using Xunit;

namespace SjolystInnovation.AppKit.Auth.Tests;

/// <summary>Runs a seed helper in two replicas at the same moment against one empty PostgreSQL database.</summary>
public sealed class SeedReplicaTests
{
    private const int Rounds = 8;
    private const string Email = "first@example.invalid";

    private static ServiceProvider Replica(string connectionString, FakeLogCollector logs, bool retry = false)
    {
        var services = new ServiceCollection().AddLogging(b => b.AddProvider(new FakeLoggerProvider(logs)));
        services.AddDbContext<IdentityTestDbContext>(o => o.UseNpgsql(connectionString, n => { if (retry) n.EnableRetryOnFailure(); }));
        services.AddAppKitIdentity<IdentityTestUser, IdentityTestDbContext>();
        services.AddAppKitAccounts<IdentityTestUser, IdentityTestDbContext>();
        return services.BuildServiceProvider();
    }

    private static IdentityTestUser NewUser(AppKitNewUser user) => new() { FirstName = user.FirstName, LastName = user.LastName };

    private static async Task RunTogetherAsync(PostgresDb database, Func<IServiceProvider, Task> seed, bool adminRoleExists = false)
    {
        var logs = new FakeLogCollector();
        await using var first = Replica(database.ConnectionString, logs);
        await using var second = Replica(database.ConnectionString, logs);
        using (var scope = first.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IdentityTestDbContext>().Database.EnsureCreatedAsync();
        if (adminRoleExists)
        {
            using var scope = first.CreateScope();
            await scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>().CreateAsync(new IdentityRole("Admin"));
        }

        var start = new TaskCompletionSource();
        var runs = new[] { first, second }.Select(replica => Task.Run(async () =>
        {
            await start.Task;
            await seed(replica);
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(runs);
        Assert.DoesNotContain(logs.GetSnapshot(), r => r.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task Two_replicas_seeding_the_roles_together_leave_each_role_once()
    {
        for (var round = 0; round < Rounds; round++)
        {
            await using var database = await PostgresDb.CreateAsync();

            await RunTogetherAsync(database, replica => replica.SeedAppKitRolesAsync(["Admin", "Editor", "Viewer", "Support", "Billing"]));

            await using var read = Replica(database.ConnectionString, new FakeLogCollector());
            using var scope = read.CreateScope();
            var names = await scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>().Roles.Select(r => r.Name!).OrderBy(n => n).ToListAsync();
            Assert.Equal(["Admin", "Billing", "Editor", "Support", "Viewer"], names);
        }
    }

    [Fact]
    public async Task Seeding_works_with_a_retrying_execution_strategy()
    {
        await using var database = await PostgresDb.CreateAsync();
        await using var replica = Replica(database.ConnectionString, new FakeLogCollector(), retry: true);
        using (var scope = replica.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IdentityTestDbContext>().Database.EnsureCreatedAsync();

        await replica.SeedAppKitRolesAsync(["Admin"]);

        using var read = replica.CreateScope();
        Assert.True(await read.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>().RoleExistsAsync("Admin"));
    }

    [Fact]
    public async Task Two_replicas_seeding_the_first_admin_together_leave_one_admin()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Seed:AdminEmail"] = Email,
            ["Seed:AdminPassword"] = "Password1",
        }).Build();
        for (var round = 0; round < Rounds; round++)
        {
            await using var database = await PostgresDb.CreateAsync();

            await RunTogetherAsync(database, replica => replica.SeedAppKitFirstAdminAsync(configuration, NewUser), adminRoleExists: true);

            await using var read = Replica(database.ConnectionString, new FakeLogCollector());
            using var scope = read.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityTestUser>>();
            Assert.Equal(Email, Assert.Single(users.Users.ToList()).Email);
            Assert.Equal(Email, Assert.Single(await users.GetUsersInRoleAsync("Admin")).Email);
        }
    }
}
