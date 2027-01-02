using Npgsql;

namespace Kitchen.Api.Tests;

/// <summary>An empty database of its own, beside the one in ConnectionStrings__Kitchen. It goes when the test ends.</summary>
public sealed class EmptyDatabase : IAsyncDisposable
{
    private readonly string name = $"empty_{Guid.NewGuid():n}";
    private readonly NpgsqlDataSource server;

    private EmptyDatabase()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Kitchen")!;
        server = NpgsqlDataSource.Create(connection);
        Connection = new NpgsqlConnectionStringBuilder(connection) { Database = name }.ConnectionString;
    }

    public string Connection { get; }

    public static async Task<EmptyDatabase> Create()
    {
        var made = new EmptyDatabase();
        await made.server.CreateCommand($"create database {made.name}").ExecuteNonQueryAsync();
        return made;
    }

    public async ValueTask DisposeAsync()
    {
        await server.CreateCommand($"drop database {name} with (force)").ExecuteNonQueryAsync();
        await server.DisposeAsync();
    }
}
