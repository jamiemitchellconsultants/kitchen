using Npgsql;
using static Kitchen.Api.Database;

namespace Kitchen.Api;

/// <summary>Keeps access keys, by their hashes.</summary>
public sealed class KeyStore(NpgsqlDataSource db, TimeProvider clock)
{
    /// <summary>Makes a key that lasts a year. Returns null when the person can't make one now.</summary>
    public async Task<NewKey?> Make(Guid group, Guid by, string name, GroupRole role)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (!await AccountStore.KeepRight(connection, by, group)) return null;
        var (token, hash) = Secrets.NewToken();
        var now = Now;
        var made = await Read(new("""
            insert into access_keys (id, group_id, person_id, name, role, key_hash, created_at, expires_at)
            values ($1, $2, $3, $4, $5, $6, $7, $8) returning id, expires_at
            """, connection), row => new NewKey(row.GetGuid(0), name, role, row.GetDateTime(1), Keys.Prefix + token),
            Guid.CreateVersion7(), group, by, name, role.Text(), hash, now, now.AddDays(365));
        await transaction.CommitAsync();
        return made.Single();
    }

    /// <summary>One person's keys for the group, or everyone's when there is no person. Newest first, ended ones too.</summary>
    public Task<Page<AccessKey>> List(Guid group, Guid? person, Cursor? after) => ReadPage(db.CreateCommand($"""
        select k.id, k.name, k.role, p.name, k.expires_at, k.created_at, k.id from access_keys k join people p on p.id = k.person_id
        where k.group_id = $1 and ($2::uuid is null or k.person_id = $2)
            and ($3::timestamptz is null or (k.created_at, k.id) < ($3, $4::uuid))
        order by k.created_at desc, k.id desc limit {PageSize + 1}
        """), row => new AccessKey(row.GetGuid(0), row.GetString(1), GroupRoles.Read(row.GetString(2)), row.GetString(3), row.GetDateTime(4)),
        group, person, after?.At, after?.Id);

    /// <summary>Returns false when there is none that the person can delete. The owner can delete anyone's.</summary>
    public async Task<bool> Delete(Guid group, Guid id, Guid by) => await Execute(db.CreateCommand("""
        delete from access_keys k using members m
        where k.group_id = $1 and k.id = $2 and m.group_id = $1 and m.person_id = $3
            and (m.role = 'owner' or k.person_id = $3)
        """), group, id, by) > 0;

    /// <summary>Deletes someone's keys for the group, or for every group when there is none.</summary>
    public async Task DeleteAll(NpgsqlConnection connection, Guid person, Guid? group)
    {
        const string theirs = "person_id = $1 and ($2::uuid is null or group_id = $2)";
        // In the order that deleting a group locks them, so that the two can't wait for each other.
        await Execute(new($"select from access_keys where {theirs} order by id for update", connection), person, group);
        await Execute(new($"delete from access_keys where {theirs}", connection), person, group);
    }

    /// <summary>Returns null when there is no such key, or it has ended.</summary>
    public async Task<KeyUse?> Find(byte[] hash) => (await Read(
        db.CreateCommand("select person_id, group_id, role from access_keys where key_hash = $1 and expires_at > $2"),
        row => new KeyUse(row.GetGuid(0), row.GetGuid(1), GroupRoles.Read(row.GetString(2))), hash, Now)).SingleOrDefault();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}
