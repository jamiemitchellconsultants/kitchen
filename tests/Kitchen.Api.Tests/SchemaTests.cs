using System.Text.Json;
using Npgsql;

namespace Kitchen.Api.Tests;

/// <summary>Uses empty databases of its own, beside the one in ConnectionStrings__Kitchen.</summary>
public class SchemaTests : IAsyncLifetime
{
    // The tables as they were before groups, at commit 18dab04.
    private const string OldSchema = """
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
        """;

    private const string OldData = """
        insert into rooms values ('00000000-0000-0000-0000-000000000001', '2026-03-01 10:00Z', '{"name": "Made up"}');
        insert into options values
            ('00000000-0000-0000-0000-000000000002', '00000000-0000-0000-0000-000000000001', '2026-03-02 10:00Z', '{"name": "One"}'),
            ('00000000-0000-0000-0000-000000000003', '00000000-0000-0000-0000-000000000001', '2026-03-03 10:00Z', '{"name": "Two"}');
        insert into products values
            ('00000000-0000-0000-0000-000000000004', '2026-03-04 10:00Z', '{"name": "Hob"}'),
            ('00000000-0000-0000-0000-000000000005', '2026-03-05 10:00Z', '{"name": "Sink"}');
        insert into notes values
            ('plan.md', '2026-03-06 10:00Z', 'Plan', 'Notes', false, '\x23706c616e'),
            ('wall.png', '2026-03-07 10:00Z', 'Wall', 'Notes', true, '\x00ff10');
        """;

    // The tables as they were when several households could sign in, at commit 8c5be1d.
    private const string Part1Schema = """
        create table if not exists people (
            id uuid primary key,
            name text not null,
            email text not null,
            created_at timestamptz not null default now(),
            last_seen_at timestamptz not null default now(),
            deactivated_at timestamptz,
            -- Anyone who signed in at or before this has to sign in again.
            sessions_from timestamptz,
            -- Deactivated here, but Keycloak hasn't shut the account yet.
            keycloak_pending boolean not null default false);
        create table if not exists groups (
            id uuid primary key,
            name text not null,
            created_at timestamptz not null default now());
        create table if not exists members (
            group_id uuid not null references groups(id) on delete cascade,
            person_id uuid not null references people(id),
            role text not null check (role in ('view', 'edit', 'owner')),
            joined_at timestamptz not null default now(),
            primary key (group_id, person_id));
        create unique index if not exists members_owner on members(group_id) where role = 'owner';
        create table if not exists invitations (
            id uuid primary key,
            token_hash bytea not null unique,
            label text not null,
            group_id uuid references groups(id) on delete cascade,
            role text check (role in ('view', 'edit')),
            created_by uuid not null references people(id),
            created_at timestamptz not null default now(),
            expires_at timestamptz not null,
            accepted_at timestamptz,
            accepted_by uuid references people(id),
            cancelled_at timestamptz);
        create table if not exists session_keys (
            name text primary key,
            xml text not null);

        create table if not exists rooms (
            id uuid primary key,
            group_id uuid not null references groups(id) on delete cascade,
            updated_at timestamptz not null default now(),
            document jsonb not null);
        create table if not exists options (
            id uuid primary key,
            room_id uuid not null references rooms(id) on delete cascade,
            updated_at timestamptz not null default now(),
            document jsonb not null);
        create table if not exists products (
            id uuid primary key,
            group_id uuid not null references groups(id) on delete cascade,
            updated_at timestamptz not null default now(),
            document jsonb not null);
        create table if not exists notes (
            group_id uuid not null references groups(id) on delete cascade,
            name text not null,
            updated_at timestamptz not null default now(),
            title text not null,
            section text not null,
            out_of_date boolean not null,
            content bytea not null,
            primary key (group_id, name));
        create index if not exists rooms_group_id on rooms(group_id);
        create index if not exists options_room_id on options(room_id);
        create index if not exists products_group_id on products(group_id);
        """;

    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;
    private EmptyDatabase empty = null!;
    private NpgsqlDataSource db = null!;

    public async ValueTask InitializeAsync()
    {
        empty = await EmptyDatabase.Create();
        db = NpgsqlDataSource.Create(empty.Connection);
    }

    public async ValueTask DisposeAsync()
    {
        await db.DisposeAsync();
        await empty.DisposeAsync();
    }

    private async Task Run(string sql) => await db.CreateCommand(sql).ExecuteNonQueryAsync(Stop);

    private async Task<object?> One(string sql) => await db.CreateCommand(sql).ExecuteScalarAsync(Stop);

    private async Task<List<string>> Everything()
    {
        var rows = new List<string>();
        await using var command = db.CreateCommand("""
            select concat_ws('|', 'room', id, updated_at, document) from rooms
            union all select concat_ws('|', 'option', id, room_id, updated_at, document) from options
            union all select concat_ws('|', 'product', id, updated_at, document) from products
            union all select concat_ws('|', 'note', name, updated_at, title, section, out_of_date, encode(content, 'hex')) from notes
            order by 1
            """);
        await using var reader = await command.ExecuteReaderAsync(Stop);
        while (await reader.ReadAsync(Stop)) rows.Add(reader.GetString(0));
        return rows;
    }

    [Fact]
    public async Task Several_copies_can_start_at_once_on_an_empty_database()
    {
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Schema.Apply(db)));
        Assert.Empty(await new Store(db, JsonSerializerOptions.Web).Notes(Guid.NewGuid()));
    }

    [Fact]
    public async Task An_old_database_moves_into_one_group_unchanged()
    {
        await Run(OldSchema);
        await Run(OldData);
        var before = await Everything();

        await Schema.Apply(db);

        Assert.Equal("My kitchen", (string?)await One("select name from groups"));
        Assert.Equal(7, before.Count);
        Assert.Equal(before, await Everything());
        Assert.Equal(0L, await One("select count(*) from members"));
        Assert.Equal(1L, await One("""
            select count(distinct group_id) from (
                select group_id from rooms union all select group_id from products union all select group_id from notes) owned
            """));
    }

    [Fact]
    public async Task The_oldest_databases_have_only_rooms_and_designs()
    {
        await Run("""
            create table rooms (
                id uuid primary key,
                updated_at timestamptz not null default now(),
                document jsonb not null);
            create table options (
                id uuid primary key,
                room_id uuid not null references rooms(id) on delete cascade,
                updated_at timestamptz not null default now(),
                document jsonb not null);
            create index options_room_id on options(room_id);
            insert into rooms values ('00000000-0000-0000-0000-000000000001', '2026-02-01 10:00Z', '{"name": "Made up"}');
            insert into options values
                ('00000000-0000-0000-0000-000000000002', '00000000-0000-0000-0000-000000000001', '2026-02-02 10:00Z', '{"name": "One"}');
            """);

        await Schema.Apply(db);
        await Schema.Apply(db);

        var everything = await Everything();
        Assert.Equal(2, everything.Count);
        Assert.Contains("2026-02-02", everything[0]);
        Assert.Contains("2026-02-01", everything[1]);
        Assert.Equal(1L, await One("select count(*) from rooms join groups on groups.id = group_id where groups.name = 'My kitchen'"));
        // What was missing is there now, and belongs to groups too.
        await Run("""
            insert into products (id, group_id, document) select gen_random_uuid(), id, '{}' from groups;
            insert into notes (group_id, name, title, section, out_of_date, content) select id, 'plan.md', 'Plan', 'Notes', false, '' from groups;
            """);
    }

    [Fact]
    public async Task A_database_from_part_1_gains_the_column()
    {
        await Run(Part1Schema);
        await Run("""
            insert into people values
                ('00000000-0000-0000-0000-000000000001', 'Ann', 'ann@example.test', '2027-01-01 10:00Z', '2027-01-02 10:00Z', null, null, false),
                ('00000000-0000-0000-0000-000000000002', 'Ben', 'ben@example.test', '2027-01-01 11:00Z', '2027-01-01 12:00Z',
                    '2027-01-02 09:00Z', '2027-01-02 09:00Z', true);
            insert into groups (id, name) values ('00000000-0000-0000-0000-00000000000a', 'Ash');
            insert into members (group_id, person_id, role) values
                ('00000000-0000-0000-0000-00000000000a', '00000000-0000-0000-0000-000000000001', 'owner');
            """);
        Task<object?> Rows(string without) =>
            One($"select string_agg((to_jsonb(people) {without})::text, ' ' order by id) || (select string_agg(members::text, ' ') from members) from people");
        var before = await Rows("");

        // The old copy may still be running, and two new ones start at once.
        await Task.WhenAll(Schema.Apply(db), Schema.Apply(db));
        await Schema.Apply(db);

        Assert.Equal(before, await Rows("- 'deleted_at'"));
        Assert.Equal(2L, await One("select count(*) from people where deleted_at is null"));
        Assert.Equal("timestamp with time zone", await One(
            "select data_type::text from information_schema.columns where table_name = 'people' and column_name = 'deleted_at' and is_nullable = 'YES'"));
        await Run("insert into people (id, name, email) values ('00000000-0000-0000-0000-000000000003', 'Cat', 'cat@example.test')");
    }

    [Fact]
    public async Task Starting_again_does_not_wait_for_a_copy_that_is_using_the_people()
    {
        await Schema.Apply(db);
        await using var connection = await db.OpenConnectionAsync(Stop);
        await using var transaction = await connection.BeginTransactionAsync(Stop);
        await using (var command = new NpgsqlCommand("select from people", connection)) await command.ExecuteNonQueryAsync(Stop);
        await Schema.Apply(db).WaitAsync(TimeSpan.FromSeconds(10), Stop);
    }

    [Fact]
    public async Task Starting_again_changes_nothing()
    {
        await Run(OldSchema);
        await Run(OldData);
        await Schema.Apply(db);
        var (rows, group) = (await Everything(), await One("select id from groups"));

        await Schema.Apply(db);

        Assert.Equal(1L, await One("select count(*) from groups"));
        Assert.Equal(group, await One("select id from groups"));
        Assert.Equal(rows, await Everything());
    }

    [Fact]
    public async Task An_empty_database_gets_no_group()
    {
        await Schema.Apply(db);
        Assert.Equal(0L, await One("select count(*) from groups"));

        // The same for an old database with nothing in it.
        await Run("drop table notes, products, options, rooms");
        await Run(OldSchema);
        await Schema.Apply(db);
        Assert.Equal(0L, await One("select count(*) from groups"));
    }

    [Fact]
    public async Task Two_groups_can_each_have_a_note_with_the_same_name()
    {
        await Schema.Apply(db);
        await Run("""
            insert into groups (id, name) values
                ('00000000-0000-0000-0000-00000000000a', 'Ash'), ('00000000-0000-0000-0000-00000000000b', 'Birch');
            insert into notes (group_id, name, title, section, out_of_date, content) values
                ('00000000-0000-0000-0000-00000000000a', 'plan.md', 'Plan', 'Notes', false, '\x01'),
                ('00000000-0000-0000-0000-00000000000b', 'plan.md', 'Plan', 'Notes', false, '\x02');
            """);
        Assert.Equal(2L, await One("select count(*) from notes"));
    }

    [Fact]
    public async Task A_group_has_at_most_one_owner()
    {
        await Schema.Apply(db);
        await Run("""
            insert into groups (id, name) values ('00000000-0000-0000-0000-00000000000a', 'Ash');
            insert into people (id, name, email) values
                ('00000000-0000-0000-0000-000000000001', 'Ann', 'ann@example.test'),
                ('00000000-0000-0000-0000-000000000002', 'Ben', 'ben@example.test');
            insert into members (group_id, person_id, role) values
                ('00000000-0000-0000-0000-00000000000a', '00000000-0000-0000-0000-000000000001', 'owner');
            """);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => Run("""
            insert into members (group_id, person_id, role) values
                ('00000000-0000-0000-0000-00000000000a', '00000000-0000-0000-0000-000000000002', 'owner')
            """));
        Assert.Equal("23505", refused.SqlState);
    }
}
