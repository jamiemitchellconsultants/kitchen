using Npgsql;

namespace Kitchen.Api;

/// <summary>Creates the tables, and moves what was kept before there were groups into a first group.</summary>
public static class Schema
{
    public static async Task Apply(NpgsqlDataSource db)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(Sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    // Copies that start together take turns, because "if not exists" can still collide on an empty database.
    private const string Sql = """
        select pg_advisory_xact_lock(5459487);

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
            keycloak_pending boolean not null default false,
            -- Their login, name and address are gone for good. The row stays, for the links that they made and used.
            deleted_at timestamptz);
        -- For a database from before anyone could be deleted. Only then, because even when it changes nothing this waits for
        -- everyone who is using the table in another copy, and everyone who comes after waits for it.
        do $$
        begin
            if not exists (select from information_schema.columns
                           where table_schema = current_schema() and table_name = 'people' and column_name = 'deleted_at') then
                alter table people add column if not exists deleted_at timestamptz;
            end if;
        end $$;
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

        -- An old database has these tables without group_id. updated_at is left as it was.
        do $$
        declare
            home uuid := gen_random_uuid();
        begin
            if exists (select from information_schema.columns
                       where table_schema = current_schema() and table_name = 'rooms' and column_name = 'group_id') then
                return;
            end if;

            alter table rooms add group_id uuid references groups(id) on delete cascade;
            -- The oldest databases have no products or notes, so those were just made with the column.
            alter table products add column if not exists group_id uuid references groups(id) on delete cascade;
            alter table notes add column if not exists group_id uuid references groups(id) on delete cascade;

            if exists (select from rooms) or exists (select from products) or exists (select from notes) then
                insert into groups (id, name) values (home, 'My kitchen');
                update rooms set group_id = home;
                update products set group_id = home;
                update notes set group_id = home;
            end if;

            alter table rooms alter group_id set not null;
            alter table products alter group_id set not null;
            alter table notes alter group_id set not null, drop constraint notes_pkey, add primary key (group_id, name);
        end $$;

        create index if not exists rooms_group_id on rooms(group_id);
        create index if not exists options_room_id on options(room_id);
        create index if not exists products_group_id on products(group_id);
        """;
}
