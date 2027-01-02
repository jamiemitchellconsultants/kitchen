using System.Data;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Kitchen.Api;

/// <summary>
/// Keeps rooms and options as JSON documents, in the same shape the API uses. Every query names the group, so
/// something in another group is never found.
/// </summary>
public sealed class Store(NpgsqlDataSource db, JsonSerializerOptions json)
{
    /// <summary>The most that a group can have, and of designs, a room.</summary>
    public const int MaxRooms = 50, MaxOptions = 200, MaxProducts = 1000, MaxNotes = 1000;

    public async Task Ping()
    {
        await using var command = db.CreateCommand("select 1");
        await command.ExecuteScalarAsync();
    }

    public Task<List<StoredRoom>> Rooms(Guid group) =>
        Query("select id, updated_at, document from rooms where group_id = $1 order by updated_at desc, id",
            ReadRoom, Id(group));

    public Task<StoredRoom?> Room(Guid group, Guid id) =>
        One("select id, updated_at, document from rooms where group_id = $1 and id = $2", ReadRoom, Id(group), Id(id));

    /// <summary>Saves nothing when there is no such group.</summary>
    public Task<Added<StoredRoom>> AddRoom(Guid group, Room room) =>
        Add(MaxRooms, "select id from groups where id = $1 for no key update", "select count(*) from rooms where group_id = $1", [Id(group)],
            "insert into rooms (group_id, id, document) values ($1, $2, $3) returning id, updated_at, document",
            ReadRoom, Id(group), Id(Guid.CreateVersion7()), Document(room));

    public Task<StoredRoom?> ReplaceRoom(Guid group, Guid id, Room room) =>
        One("""
            update rooms set document = $3, updated_at = now() where group_id = $1 and id = $2
            returning id, updated_at, document
            """, ReadRoom, Id(group), Id(id), Document(room));

    public Task<bool> DeleteRoom(Guid group, Guid id) =>
        Delete("delete from rooms where group_id = $1 and id = $2", group, id);

    /// <summary>Each design is read just before it is sent, because all of a room's can be too much to hold at once.</summary>
    public async IAsyncEnumerable<StoredOption> Options(Guid group, Guid roomId)
    {
        foreach (var id in await Query($"select id from options where room_id = $2 and {InGroup} order by id", r => r.GetGuid(0), Id(group), Id(roomId)))
            if (await Option(group, id) is { } option) yield return option;
    }

    public Task<StoredOption?> Option(Guid group, Guid id) =>
        One($"select id, room_id, updated_at, document from options where id = $2 and {InGroup}",
            ReadOption, Id(group), Id(id));

    /// <summary>Saves nothing when the group has no such room.</summary>
    public Task<Added<StoredOption>> AddOption(Guid group, Guid roomId, DesignOption option) =>
        Add(MaxOptions, "select id from rooms where group_id = $1 and id = $2 for no key update",
            $"select count(*) from options where room_id = $2 and {InGroup}", [Id(group), Id(roomId)],
            "insert into options (room_id, id, document) values ($1, $2, $3) returning id, room_id, updated_at, document",
            ReadOption, Id(roomId), Id(Guid.CreateVersion7()), Document(option));

    /// <summary>
    /// Returns null when the option does not exist, or is locked and this would do more than unlock it. A page
    /// opened before it was locked doesn't know about the lock, so leaving it out isn't enough to change anything.
    /// Without <paramref name="mayLock"/>, it also returns null when this would lock or unlock the option.
    /// </summary>
    public Task<StoredOption?> ReplaceOption(Guid group, Guid id, DesignOption option, bool mayLock) =>
        One($"""
            update options set document = $3, updated_at = now()
            where id = $2 and {InGroup} and {CanBecome} and ($4 or not {TurnsLock})
            returning id, room_id, updated_at, document
            """, ReadOption, Id(group), Id(id), Document(option), new() { Value = mayLock });

    /// <summary>Whether someone who may lock and unlock could replace the option with this, and nobody else.</summary>
    public async Task<bool> NeedsLocking(Guid group, Guid id, DesignOption option) =>
        (await Query($"select from options where id = $2 and {InGroup} and {CanBecome} and {TurnsLock}",
            _ => true, Id(group), Id(id), Document(option))).Count > 0;

    /// <summary>Returns false when the option does not exist or is locked.</summary>
    public Task<bool> DeleteOption(Guid group, Guid id) =>
        Delete($"delete from options where id = $2 and {InGroup} and document->'locked' is distinct from 'true'", group, id);

    public Task<List<StoredProduct>> Products(Guid group) =>
        Query("select id, updated_at, document from products where group_id = $1 order by id desc", ReadProduct, Id(group));

    /// <summary>Saves nothing when there is no such group.</summary>
    public Task<Added<StoredProduct>> AddProduct(Guid group, Product product) =>
        Add(MaxProducts, "select id from groups where id = $1 for no key update", "select count(*) from products where group_id = $1", [Id(group)],
            "insert into products (group_id, id, document) values ($1, $2, $3) returning id, updated_at, document",
            ReadProduct, Id(group), Id(Guid.CreateVersion7()), Document(product));

    public Task<StoredProduct?> ReplaceProduct(Guid group, Guid id, Product product) =>
        One("""
            update products set document = $3, updated_at = now() where group_id = $1 and id = $2
            returning id, updated_at, document
            """, ReadProduct, Id(group), Id(id), Document(product));

    public Task<bool> DeleteProduct(Guid group, Guid id) =>
        Delete("delete from products where group_id = $1 and id = $2", group, id);

    // An option belongs to its room's group. $1 is the group.
    private const string InGroup = "room_id in (select id from rooms where group_id = $1)";

    // $3 is what an option would become. "Not locked" can be said or left out.
    private const string CanBecome = "(document->'locked' is distinct from 'true' or document - 'locked' = $3 - 'locked')";
    private const string TurnsLock = "((document->'locked' is not distinct from 'true') <> ($3->'locked' is not distinct from 'true'))";

    private const string NoteColumns = "name, updated_at, title, section, out_of_date, length(content)";

    public Task<List<StoredNote>> Notes(Guid group) =>
        Query($"select {NoteColumns} from notes where group_id = $1 order by name", ReadNote, Id(group));

    /// <summary>In bytes.</summary>
    public async Task<int?> NoteSize(Guid group, string name) =>
        (await Query("select length(content) from notes where group_id = $1 and name = $2", r => (int?)r.GetInt32(0), Id(group), Text(name)))
        .SingleOrDefault();

    /// <summary>Returns null when there is none, or it is over the size, in bytes.</summary>
    public async Task<NoteFile?> Note(Guid group, string name, int most)
    {
        await using var command = db.CreateCommand(
            "select updated_at, content from notes where group_id = $1 and name = $2 and length(content) <= $3");
        command.Parameters.AddRange(new[] { Id(group), Text(name), new() { Value = most } });
        // In order, so that the file comes a little at a time.
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        return await reader.ReadAsync()
            ? new(UpdatedAt: reader.GetDateTime(0), Content: await Pieces.Receive(reader.GetStream(1), most, CancellationToken.None)) : null;
    }

    /// <summary>
    /// Saves nothing when there is no such group, or when its notes would be too many or come to more than the limit, in bytes.
    /// Nor does it when there is one with that name already, unless it may be replaced.
    /// </summary>
    public async Task<Added<StoredNote>> SaveNote(
        Guid group, string name, string title, NoteSection section, bool outOfDate, Pieces content, long limit, bool mayReplace)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Notes sent together take turns, so that they can't each find room for only one. Designs can still be saved.
        await using var turn = Command(connection, "select id from groups where id = $1 for no key update", Id(group));
        if (await turn.ExecuteScalarAsync() is null) return new(Addition.NoPlace);

        await using (var others = Command(connection, """
            select count(*) filter (where name <> $2), coalesce(sum(length(content)) filter (where name <> $2), 0)::bigint,
                count(*) filter (where name = $2)
            from notes where group_id = $1
            """, Id(group), Text(name)))
        await using (var reader = await others.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            // Only so that a full group isn't given as the reason. Whether it is replaced is decided below, as it is saved.
            if (!mayReplace && reader.GetInt64(2) > 0) return new(Addition.Taken);
            if (reader.GetInt64(0) >= MaxNotes) return new(Addition.TooMany);
            if (reader.GetInt64(1) + content.Length > limit) return new(Addition.TooBig);
        }

        await using var save = Command(connection, $"""
            insert into notes (group_id, name, title, section, out_of_date, content) values ($1, $2, $3, $4, $5, $6)
            on conflict (group_id, name) do update
                set title = $3, section = $4, out_of_date = $5, content = $6, updated_at = now()
                where $7
            returning {NoteColumns}
            """, Id(group), Text(name), Text(title), Text(section.ToString()), new() { Value = outOfDate }, new() { Value = content, NpgsqlDbType = NpgsqlDbType.Bytea }, new() { Value = mayReplace });
        StoredNote saved;
        await using (var reader = await save.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync()) return new(Addition.Taken);
            saved = ReadNote(reader);
        }
        await transaction.CommitAsync();
        return new(Addition.Done, saved);
    }

    public async Task<bool> DeleteNote(Guid group, string name) =>
        await One("delete from notes where group_id = $1 and name = $2 returning name",
            r => r.GetString(0), Id(group), Text(name)) is not null;

    /// <summary>
    /// Adds something unless there are already as many as there can be. Whatever it belongs to is locked first. So two that
    /// are added at once take turns, and it can't be deleted in between. Only a new query after that sees what was saved
    /// while this one waited.
    /// </summary>
    private async Task<Added<T>> Add<T>(int most, string lockPlace, string count, NpgsqlParameter[] place,
        string insert, Func<NpgsqlDataReader, T> read, params NpgsqlParameter[] values) where T : class
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var turn = Command(connection, lockPlace, place))
            if (await turn.ExecuteScalarAsync() is null) return new(Addition.NoPlace);
        await using (var there = Command(connection, count, [.. place.Select(p => p.Clone())]))
            if ((long)(await there.ExecuteScalarAsync())! >= most) return new(Addition.TooMany);
        T saved;
        await using (var add = Command(connection, insert, values))
        await using (var reader = await add.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            saved = read(reader);
        }
        await transaction.CommitAsync();
        return new(Addition.Done, saved);
    }

    private async Task<List<T>> Query<T>(string sql, Func<NpgsqlDataReader, T> read, params NpgsqlParameter[] parameters)
    {
        await using var command = db.CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync()) rows.Add(read(reader));
        return rows;
    }

    private async Task<T?> One<T>(string sql, Func<NpgsqlDataReader, T> read, params NpgsqlParameter[] parameters)
        where T : class => (await Query(sql, read, parameters)).SingleOrDefault();

    private async Task<bool> Delete(string sql, Guid group, Guid id)
    {
        await using var command = db.CreateCommand(sql);
        command.Parameters.Add(Id(group));
        command.Parameters.Add(Id(id));
        return await command.ExecuteNonQueryAsync() > 0;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        return command;
    }

    private static NpgsqlParameter Id(Guid id) => new() { Value = id };
    private static NpgsqlParameter Text(string value) => new() { Value = value };

    private NpgsqlParameter Document<T>(T value) =>
        new() { Value = JsonSerializer.Serialize(value, json), NpgsqlDbType = NpgsqlDbType.Jsonb };

    private StoredRoom ReadRoom(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetDateTime(1), JsonSerializer.Deserialize<Room>(r.GetString(2), json)!);

    private StoredProduct ReadProduct(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetDateTime(1), JsonSerializer.Deserialize<Product>(r.GetString(2), json)!);

    private static StoredNote ReadNote(NpgsqlDataReader r) =>
        new(r.GetString(0), r.GetDateTime(1), r.GetString(2), Enum.Parse<NoteSection>(r.GetString(3)), r.GetBoolean(4), r.GetInt32(5));

    private StoredOption ReadOption(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetDateTime(2), JsonSerializer.Deserialize<DesignOption>(r.GetString(3), json)!);
}

public record NoteFile(Pieces Content, DateTime UpdatedAt);

/// <summary>
/// What came of adding something. There is no place for it when what it belongs to isn't there. Its name is taken when
/// something has it that may not be replaced.
/// </summary>
public enum Addition { Done, NoPlace, TooMany, TooBig, Taken }

public record Added<T>(Addition Result, T? Saved = null) where T : class;
