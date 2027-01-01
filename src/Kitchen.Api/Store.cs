using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Kitchen.Api;

/// <summary>Keeps rooms and options as JSON documents, in the same shape the API uses.</summary>
public sealed class Store(NpgsqlDataSource db, JsonSerializerOptions json)
{
    public async Task CreateTables()
    {
        // Copies that start together take turns, because "if not exists" can still collide on an empty database.
        await using var command = db.CreateCommand("""
            select pg_advisory_xact_lock(5459487);
            create table if not exists rooms (
                id uuid primary key,
                updated_at timestamptz not null default now(),
                document jsonb not null);
            create table if not exists options (
                id uuid primary key,
                room_id uuid not null references rooms(id) on delete cascade,
                updated_at timestamptz not null default now(),
                document jsonb not null);
            create table if not exists products (
                id uuid primary key,
                updated_at timestamptz not null default now(),
                document jsonb not null);
            create table if not exists notes (
                name text primary key,
                updated_at timestamptz not null default now(),
                title text not null,
                section text not null,
                out_of_date boolean not null,
                content bytea not null);
            create index if not exists options_room_id on options(room_id);
            """);
        await command.ExecuteNonQueryAsync();
    }

    public async Task Ping()
    {
        await using var command = db.CreateCommand("select 1");
        await command.ExecuteScalarAsync();
    }

    public Task<List<StoredRoom>> Rooms() =>
        Query("select id, updated_at, document from rooms order by updated_at desc, id", ReadRoom);

    public Task<StoredRoom?> Room(Guid id) =>
        One("select id, updated_at, document from rooms where id = $1", ReadRoom, Id(id));

    public async Task<StoredRoom> AddRoom(Room room) =>
        (await One("insert into rooms (id, document) values ($1, $2) returning id, updated_at, document",
            ReadRoom, Id(Guid.CreateVersion7()), Document(room)))!;

    public Task<StoredRoom?> ReplaceRoom(Guid id, Room room) =>
        One("update rooms set document = $2, updated_at = now() where id = $1 returning id, updated_at, document",
            ReadRoom, Id(id), Document(room));

    public Task<bool> DeleteRoom(Guid id) => Delete("delete from rooms where id = $1", id);

    public Task<List<StoredOption>> Options(Guid roomId) =>
        Query("select id, room_id, updated_at, document from options where room_id = $1 order by id",
            ReadOption, Id(roomId));

    public Task<StoredOption?> Option(Guid id) =>
        One("select id, room_id, updated_at, document from options where id = $1", ReadOption, Id(id));

    /// <summary>Returns null when the room does not exist.</summary>
    public Task<StoredOption?> AddOption(Guid roomId, DesignOption option) =>
        One("""
            insert into options (id, room_id, document) select $1, id, $3 from rooms where id = $2
            returning id, room_id, updated_at, document
            """, ReadOption, Id(Guid.CreateVersion7()), Id(roomId), Document(option));

    /// <summary>
    /// Returns null when the option does not exist, or is locked and this would do more than unlock it. A page
    /// opened before it was locked doesn't know about the lock, so leaving it out isn't enough to change anything.
    /// </summary>
    public Task<StoredOption?> ReplaceOption(Guid id, DesignOption option) =>
        One("""
            update options set document = $2, updated_at = now()
            where id = $1 and (document->'locked' is distinct from 'true' or document - 'locked' = $2 - 'locked')
            returning id, room_id, updated_at, document
            """, ReadOption, Id(id), Document(option));

    /// <summary>Returns false when the option does not exist or is locked.</summary>
    public Task<bool> DeleteOption(Guid id) =>
        Delete("delete from options where id = $1 and document->'locked' is distinct from 'true'", id);

    public Task<List<StoredProduct>> Products() =>
        Query("select id, updated_at, document from products order by id desc", ReadProduct);

    public async Task<StoredProduct> AddProduct(Product product) =>
        (await One("insert into products (id, document) values ($1, $2) returning id, updated_at, document",
            ReadProduct, Id(Guid.CreateVersion7()), Document(product)))!;

    public Task<StoredProduct?> ReplaceProduct(Guid id, Product product) =>
        One("update products set document = $2, updated_at = now() where id = $1 returning id, updated_at, document",
            ReadProduct, Id(id), Document(product));

    public Task<bool> DeleteProduct(Guid id) => Delete("delete from products where id = $1", id);

    private const string NoteColumns = "name, updated_at, title, section, out_of_date, length(content)";

    public Task<List<StoredNote>> Notes() => Query($"select {NoteColumns} from notes order by name", ReadNote);

    public Task<NoteFile?> Note(string name) =>
        One("select content, updated_at from notes where name = $1",
            r => new NoteFile(r.GetFieldValue<byte[]>(0), r.GetDateTime(1)), Text(name));

    public async Task<StoredNote> SaveNote(string name, string title, NoteSection section, bool outOfDate, byte[] content) =>
        (await One($"""
            insert into notes (name, title, section, out_of_date, content) values ($1, $2, $3, $4, $5)
            on conflict (name) do update set title = $2, section = $3, out_of_date = $4, content = $5, updated_at = now()
            returning {NoteColumns}
            """, ReadNote, Text(name), Text(title), Text(section.ToString()), new() { Value = outOfDate }, new() { Value = content }))!;

    public async Task<bool> DeleteNote(string name) =>
        await One("delete from notes where name = $1 returning name", r => r.GetString(0), Text(name)) is not null;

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

    private async Task<bool> Delete(string sql, Guid id)
    {
        await using var command = db.CreateCommand(sql);
        command.Parameters.Add(Id(id));
        return await command.ExecuteNonQueryAsync() > 0;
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

public record NoteFile(byte[] Content, DateTime UpdatedAt);
