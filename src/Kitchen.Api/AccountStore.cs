using Npgsql;

namespace Kitchen.Api;

/// <summary>Keeps people and the groups they belong to.</summary>
public sealed class AccountStore(NpgsqlDataSource db)
{
    /// <summary>Returns null when the person is not in the group or is deactivated, or there is no such group.</summary>
    public async Task<GroupRole?> RoleOf(Guid group, Guid person)
    {
        await using var command = db.CreateCommand("""
            select m.role from members m join people p on p.id = m.person_id
            where m.group_id = $1 and m.person_id = $2 and p.deactivated_at is null
            """);
        command.Parameters.Add(new() { Value = group });
        command.Parameters.Add(new() { Value = person });
        return await command.ExecuteScalarAsync() is string role ? GroupRoles.Read(role) : null;
    }

    /// <summary>False only for someone deactivated. Someone not known here yet is active, and belongs to nothing.</summary>
    public async Task<bool> IsActive(Guid person)
    {
        await using var command = db.CreateCommand(
            "select not exists (select from people where id = $1 and deactivated_at is not null)");
        command.Parameters.Add(new() { Value = person });
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    public async Task<List<Membership>> GroupsOf(Guid person)
    {
        await using var command = db.CreateCommand("""
            select g.id, g.name, m.role from members m join groups g on g.id = m.group_id
            where m.person_id = $1 order by g.name, g.id
            """);
        command.Parameters.Add(new() { Value = person });
        await using var reader = await command.ExecuteReaderAsync();
        var groups = new List<Membership>();
        while (await reader.ReadAsync()) groups.Add(new(reader.GetGuid(0), reader.GetString(1), GroupRoles.Read(reader.GetString(2))));
        return groups;
    }

    /// <summary>
    /// Brings someone's name and email up to date. An admin is added if they are new, and owns the oldest group if
    /// nobody is in it, which is what was here before there were groups. Nobody else is added, and nothing changes for
    /// someone deactivated.
    /// </summary>
    public async Task SignedIn(Guid id, string name, string email, bool admin)
    {
        await using var command = db.CreateCommand(admin
            ? """
                with person as (
                    insert into people (id, name, email) values ($1, $2, $3)
                    on conflict (id) do update set name = excluded.name, email = excluded.email, last_seen_at = now()
                    where people.deactivated_at is null
                    returning id)
                insert into members (group_id, person_id, role)
                select oldest.id, person.id, 'owner'
                from person, (select id from groups order by created_at, id limit 1) oldest
                where not exists (select from members where group_id = oldest.id)
                on conflict do nothing
                """
            : "update people set name = $2, email = $3, last_seen_at = now() where id = $1 and deactivated_at is null");
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = name });
        command.Parameters.Add(new() { Value = email });
        await command.ExecuteNonQueryAsync();
    }
}
