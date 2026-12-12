using Npgsql;
using Xunit;

namespace SjolystInnovation.AppKit.SiteSettings.Tests;

/// <summary>
/// An empty database on the PostgreSQL server in <c>APPKIT_TEST_POSTGRES</c>, dropped on dispose. CI runs a server
/// for it. A run without the variable skips the tests that need it.
/// </summary>
public sealed class PostgresDb : IAsyncDisposable
{
    private const string Variable = "APPKIT_TEST_POSTGRES";
    private readonly NpgsqlConnectionStringBuilder _server;
    private readonly string _name = $"appkit_{Guid.NewGuid():N}";

    private PostgresDb(NpgsqlConnectionStringBuilder server) => _server = server;

    public string ConnectionString => new NpgsqlConnectionStringBuilder(_server.ConnectionString) { Database = _name, Pooling = false }.ConnectionString;

    public static async Task<PostgresDb> CreateAsync()
    {
        var value = Environment.GetEnvironmentVariable(Variable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(value), $"Set {Variable} to a PostgreSQL connection string to run this test.");
        var db = new PostgresDb(new NpgsqlConnectionStringBuilder(value) { Pooling = false });
        await using var connection = new NpgsqlConnection(db._server.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE {db._name}", connection);
        await command.ExecuteNonQueryAsync();
        return db;
    }

    public async ValueTask DisposeAsync()
    {
        await using var connection = new NpgsqlConnection(_server.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync();
    }
}
