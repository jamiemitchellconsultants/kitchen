using Npgsql;
using static Kitchen.Api.Database;

namespace Kitchen.Api;

/// <summary>Keeps people, and the groups they belong to.</summary>
public sealed class AccountStore(NpgsqlDataSource db, InvitationStore invitations, KeyStore keys)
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

    public async Task<string?> NameOf(Guid group) =>
        (await Read(db.CreateCommand("select name from groups where id = $1"), row => row.GetString(0), group)).SingleOrDefault();

    public Task<MemberChange> Rename(Guid group, Guid by, string name) =>
        ChangeGroup(group, by, by, async (connection, mine, _) =>
        {
            if (mine != GroupRole.Owner) return MemberChange.NotTheOwner;
            await Execute(new("update groups set name = $2 where id = $1", connection), group, name);
            return MemberChange.Done;
        });

    /// <summary>Deletes the group and everything in it. Returns false when the person doesn't own it now.</summary>
    public async Task<bool> DeleteGroup(Guid group, Guid by)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Changes to the group lock it and then its invitations, and accepting locks an invitation and then the group.
        // So this takes its turn first, and shuts the group to everyone only once it has the invitations. Otherwise
        // two of them could wait for each other. Invitations and keys are locked in the order that CancelAll and
        // DeleteAll lock them, which for someone in many groups don't wait for a turn.
        await Execute(new("select from groups where id = $1 for no key update", connection), group);
        await Execute(new("select from invitations where group_id = $1 order by id for update", connection), group);
        await Execute(new("select from access_keys where group_id = $1 order by id for update", connection), group);
        await Execute(new("select from groups where id = $1 for update", connection), group);
        var deleted = await Execute(new("""
            delete from groups where id = $1
                and exists (select from members where group_id = $1 and person_id = $2 and role = 'owner')
            """, connection), group, by);
        await transaction.CommitAsync();
        return deleted > 0;
    }

    /// <summary>In the order they joined, so that whoever started the group is first.</summary>
    public Task<Page<Member>> Members(Guid group, Cursor? after) => ReadPage(db.CreateCommand($"""
        select p.id, p.name, p.email, m.role, m.joined_at, m.person_id from members m join people p on p.id = m.person_id
        where m.group_id = $1 and ($2::timestamptz is null or (m.joined_at, m.person_id) > ($2, $3::uuid))
        order by m.joined_at, m.person_id limit {PageSize + 1}
        """), row => new Member(row.GetGuid(0), row.GetString(1), row.GetString(2), GroupRoles.Read(row.GetString(3))),
        group, after?.At, after?.Id);

    /// <summary>
    /// Makes sure that someone is active, and that they can edit the group if there is one, and keeps it so until the
    /// transaction ends. Everything that takes these away waits for that, and then sees what the transaction saved.
    /// </summary>
    public static async Task<bool> KeepRight(NpgsqlConnection connection, Guid person, Guid? group)
    {
        async Task<bool> Keep(string row, params object?[] values) =>
            (await Read(new($"select from {row} for share", connection), _ => true, values)).Count > 0;

        if (!await Keep("people where id = $1 and deactivated_at is null", person)) return false;
        if (group is null) return true;
        // The group goes before its members, as it does when it is deleted.
        await Execute(new("select from groups where id = $1 for key share", connection), group);
        return await Keep("members where group_id = $1 and person_id = $2 and role in ('edit', 'owner')", group, person);
    }

    /// <summary>Changes what someone can do. Making someone the owner hands the group over, and the old owner can then edit.</summary>
    public Task<MemberChange> ChangeRole(Guid group, Guid by, Guid person, GroupRole role) =>
        ChangeGroup(group, by, person, async (connection, mine, theirs) =>
        {
            if (mine != GroupRole.Owner) return MemberChange.NotTheOwner;
            if (theirs == GroupRole.Owner) return role == GroupRole.Owner ? MemberChange.Done : MemberChange.NeedsAnOwner;
            if (role == GroupRole.Owner)
            {
                // The old owner goes first, because the database never lets a group have two.
                var handed = theirs == GroupRole.Edit ? await Execute(new("""
                    update members set role = 'edit' where group_id = $1 and role = 'owner'
                        and exists (select from people where id = $2 and deactivated_at is null)
                    """, connection), group, person) : 0;
                if (handed == 0) return MemberChange.CannotEdit;
            }
            // Links go before the member, here and when removing someone. Accepting locks a link and then waits for any
            // change to its own member, so the other way round each could wait for the other.
            if (role == GroupRole.View) await invitations.CancelAll(connection, person, group);
            await Execute(new("update members set role = $3 where group_id = $1 and person_id = $2", connection),
                group, person, role.Text());
            return MemberChange.Done;
        });

    /// <summary>Removes someone. Anyone but the owner can remove themselves.</summary>
    public Task<MemberChange> RemoveMember(Guid group, Guid by, Guid person) =>
        ChangeGroup(group, by, person, async (connection, mine, theirs) =>
        {
            if (by != person && mine != GroupRole.Owner) return MemberChange.NotTheOwner;
            if (theirs == GroupRole.Owner) return MemberChange.NeedsAnOwner;
            await invitations.CancelAll(connection, person, group);
            await keys.DeleteAll(connection, person, group);
            await Execute(new("delete from members where group_id = $1 and person_id = $2", connection), group, person);
            return MemberChange.Done;
        });

    /// <summary>
    /// Changes to a group and who is in it take turns, and each looks again at what both people can do, because the turn
    /// before may have changed it.
    /// </summary>
    private async Task<MemberChange> ChangeGroup(Guid group, Guid by, Guid person,
        Func<NpgsqlConnection, GroupRole, GroupRole, Task<MemberChange>> change)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Execute(new("select from groups where id = $1 for no key update", connection), group);
        // Locked, so that a link or key being made right now is saved first, and can then be taken away.
        var roles = (await Read(new("select person_id, role from members where group_id = $1 and person_id in ($2, $3) for update", connection),
            row => (Id: row.GetGuid(0), Role: GroupRoles.Read(row.GetString(1))), group, by, person)).ToDictionary(row => row.Id, row => row.Role);
        if (!roles.TryGetValue(by, out var mine) || !roles.TryGetValue(person, out var theirs)) return MemberChange.NotAMember;
        var result = await change(connection, mine, theirs);
        if (result == MemberChange.Done) await transaction.CommitAsync();
        return result;
    }
}
