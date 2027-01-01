using System.Text.Json;
using Npgsql;

namespace Kitchen.Api.Tests;

/// <summary>Uses an empty database of its own, beside the one in ConnectionStrings__Kitchen.</summary>
public class StoreTests
{
    [Fact]
    public async Task Several_copies_can_start_at_once_on_an_empty_database()
    {
        var stop = TestContext.Current.CancellationToken;
        var server = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Kitchen"));
        var name = $"starting_{Guid.NewGuid():n}";
        await using var admin = NpgsqlDataSource.Create(server.ConnectionString);
        await admin.CreateCommand($"create database {name}").ExecuteNonQueryAsync(stop);
        try
        {
            await using var empty = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(server.ConnectionString) { Database = name });
            var store = new Store(empty, JsonSerializerOptions.Web);
            await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => store.CreateTables()));
            Assert.Empty(await store.Notes());
        }
        finally
        {
            await admin.CreateCommand($"drop database {name} with (force)").ExecuteNonQueryAsync(stop);
        }
    }
}
