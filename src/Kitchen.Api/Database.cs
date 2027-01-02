using Npgsql;

namespace Kitchen.Api;

/// <summary>Runs the queries of the stores that keep people and what they can do.</summary>
internal static class Database
{
    public const int PageSize = 50;

    public static GroupRole? ReadRole(NpgsqlDataReader row, int column) =>
        row.IsDBNull(column) ? null : GroupRoles.Read(row.GetString(column));

    /// <summary>The query's last two columns are what it is sorted by, and it asks for one row more than a page.</summary>
    public static async Task<Page<T>> ReadPage<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, params object?[] values)
    {
        var rows = await Read(command, row => (Item: read(row),
            Key: new Cursor(row.GetDateTime(row.FieldCount - 2), row.GetGuid(row.FieldCount - 1))), values);
        return new([.. rows.Take(PageSize).Select(row => row.Item)], rows.Count > PageSize ? rows[PageSize - 1].Key.ToString() : null);
    }

    public static async Task<List<T>> Read<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, params object?[] values)
    {
        await using var _ = command;
        AddValues(command, values);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync()) rows.Add(read(reader));
        return rows;
    }

    public static async Task<int> Execute(NpgsqlCommand command, params object?[] values)
    {
        await using var _ = command;
        AddValues(command, values);
        return await command.ExecuteNonQueryAsync();
    }

    private static void AddValues(NpgsqlCommand command, object?[] values)
    {
        foreach (var value in values) command.Parameters.Add(new() { Value = value ?? DBNull.Value });
    }
}
