using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace SjolystInnovation.AppKit.Consent.Tests;

public sealed class ConsentModelTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDbContext _db;

    public ConsentModelTests()
    {
        _connection.Open();
        _db = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(_connection).Options);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private IEntityType Entity => _db.Model.FindEntityType(typeof(ConsentRecord))!;

    [Fact]
    public void The_table_has_exactly_the_documented_columns()
    {
        Assert.Equal("ConsentRecords", Entity.GetTableName());
        Assert.Equal(
            ["ConsentId", "DecidedAt", "Id", "Marketing", "NoticeVersion", "SchemaVersion", "Source", "UserId"],
            Entity.GetProperties().Select(p => p.GetColumnName()).Order());
    }

    [Fact]
    public void The_columns_have_their_lengths_and_the_history_and_cleanup_their_indexes()
    {
        Assert.Equal(64, Entity.FindProperty(nameof(ConsentRecord.NoticeVersion))!.GetMaxLength());
        Assert.Equal(32, Entity.FindProperty(nameof(ConsentRecord.Source))!.GetMaxLength());
        Assert.Equal(450, Entity.FindProperty(nameof(ConsentRecord.UserId))!.GetMaxLength());
        Assert.Equal(["ConsentId,DecidedAt", "DecidedAt"],
            Entity.GetIndexes().Select(i => string.Join(",", i.Properties.Select(p => p.Name))).Order());
    }
}
