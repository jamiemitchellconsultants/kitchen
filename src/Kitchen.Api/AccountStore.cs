using Npgsql;
using static Kitchen.Api.Database;

namespace Kitchen.Api;

/// <summary>Keeps people, and the groups they belong to.</summary>
public sealed class AccountStore(NpgsqlDataSource db, InvitationStore invitations, TimeProvider clock)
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

    /// <summary>
    /// False for someone deactivated, and for a session that started before their sessions were ended. Someone not known
    /// here yet is active, and belongs to nothing. Without <paramref name="signedInAt"/> there is no session to check.
    /// </summary>
    public async Task<bool> IsActive(Guid person, DateTime? signedInAt = null) => (await Read(db.CreateCommand("""
        select not exists (select from people where id = $1 and (deactivated_at is not null or sessions_from >= $2::timestamptz))
        """), row => row.GetBoolean(0), person, signedInAt)).Single();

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

    /// <summary>Notes that someone is here. Once an hour is enough.</summary>
    public Task Seen(Guid person) => Execute(db.CreateCommand(
        "update people set last_seen_at = now() where id = $1 and last_seen_at < now() - interval '1 hour'"), person);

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
        // two of them could wait for each other. Invitations are locked in the order that CancelAll locks them, which for
        // someone in many groups doesn't wait for a turn.
        await Execute(new("select from groups where id = $1 for no key update", connection), group);
        await Execute(new("select from invitations where group_id = $1 order by id for update", connection), group);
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
        // The group goes before its members, as it does when it is deleted. Those who add to it at once take turns.
        await Execute(new("select from groups where id = $1 for no key update", connection), group);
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
            await Execute(new("delete from members where group_id = $1 and person_id = $2", connection), group, person);
            return MemberChange.Done;
        });

    /// <summary>Everyone who has accepted an invitation, and the admins who have signed in. In the order they were added.</summary>
    public Task<Page<KnownPerson>> People(Cursor? after) => ReadPage(db.CreateCommand($"""
        {SelectPeople} and ($1::timestamptz is null or (p.created_at, p.id) > ($1, $2::uuid))
        order by p.created_at, p.id limit {PageSize + 1}
        """), ReadPerson, after?.At, after?.Id);

    public async Task<KnownPerson?> Person(Guid id) =>
        (await Read(db.CreateCommand($"{SelectPeople} and p.id = $1"), ReadPerson, id)).SingleOrDefault();

    /// <summary>Everyone who was ever here, those who were deleted too.</summary>
    public async Task<HashSet<Guid>> Known() => [.. await Read(db.CreateCommand("select id from people"), row => row.GetGuid(0))];

    /// <inheritdoc cref="Known"/>
    public async Task<bool> IsKnown(Guid person) =>
        (await Read(db.CreateCommand("select from people where id = $1"), _ => true, person)).Count > 0;

    /// <summary>
    /// Ends someone's sessions and links for good: reactivating brings none of them back. Keycloak has still to be told.
    /// Returns false when there is no such person, or whoever asks is deactivated.
    /// </summary>
    public async Task<bool> Deactivate(Guid person, Guid by)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Both are locked, in the order of their ids, so that two admins who deactivate each other take turns.
        var both = await Read(new("""
            select id, deactivated_at is null from people where id in ($1, $2) and deleted_at is null order by id for no key update
            """, connection), row => (Id: row.GetGuid(0), Active: row.GetBoolean(1)), person, by);
        if (!both.Contains((by, true)) || both.All(row => row.Id != person)) return false;
        await Execute(new("""
            update people set deactivated_at = coalesce(deactivated_at, $2), sessions_from = $2, keycloak_pending = true where id = $1
            """, connection), person, Now);
        await invitations.CancelAll(connection, person, null);
        await transaction.CommitAsync();
        return true;
    }

    /// <summary>Has Keycloak shut the account of someone deactivated, unless they have been reactivated since.</summary>
    public Task ShutAccount(Guid person, Func<Task> shut) => TakeTurn(person, async connection =>
    {
        if ((await Read(new("select from people where id = $1 and deactivated_at is not null and deleted_at is null", connection),
            _ => true, person)).Count == 0) return;
        await shut();
        await Execute(new("update people set keycloak_pending = false where id = $1", connection), person);
    });

    /// <summary>
    /// Has Keycloak open the account of someone deactivated, and only then lets them in. Someone active stays as they are,
    /// and so does someone who is deactivated again before this is done.
    /// </summary>
    public async Task Reactivate(Guid person, Func<Task> open)
    {
        // Every deactivation moves sessions_from. This one is read before waiting, because that is when the button was pressed.
        const string same = "id = $1 and deactivated_at is not null and deleted_at is null and sessions_from is not distinct from $2::timestamptz";
        var found = await Read(db.CreateCommand("select sessions_from from people where id = $1 and deactivated_at is not null"),
            row => row.IsDBNull(0) ? (DateTime?)null : row.GetDateTime(0), person);
        if (found.Count == 0) return;
        await TakeTurn(person, async connection =>
        {
            if ((await Read(new($"select from people where {same}", connection), _ => true, person, found[0])).Count == 0) return;
            await open();
            // A sign-in that began before Keycloak ended its sessions must not count from now on.
            await Execute(new($"update people set deactivated_at = null, keycloak_pending = false, sessions_from = $3 where {same}", connection),
                person, found[0], Now);
        });
    }

    /// <summary>
    /// Deletes someone deactivated who owns no group: their login, if <paramref name="deleteLogin"/> says that it is gone,
    /// then their name, their address and their place in every group. The row stays, still deactivated, so that what they
    /// signed in with before is still refused, and the clean-up still knows them.
    /// </summary>
    public async Task<Deletion> Delete(Guid person, Guid by, Func<Task<bool>> deleteLogin)
    {
        var result = Deletion.NotFound;
        await TakeTurn(person, async connection =>
        {
            // Once they are deactivated, they stay so until the turn ends, because reactivating takes this turn too.
            var found = await Read(new("""
                select deactivated_at is not null from people
                where id = $1 and deleted_at is null and exists (select from people where id = $2 and deactivated_at is null)
                """, connection), row => row.GetBoolean(0), person, by);
            if (found.Count == 0) return;
            result = !found[0] ? Deletion.StillActive : await OwnsAGroup(person) ? Deletion.OwnsAGroup
                : await deleteLogin() ? Deletion.Done : Deletion.LoginRemains;
            if (result != Deletion.Done) return;

            // The groups go first, as in every change to them and when one is deleted. So none of those can wait for this
            // while this waits for it.
            await LockGroupsOf(connection, person);
            await invitations.CancelAll(connection, person, null);
            await InvitationStore.ForgetPerson(connection, person);
            await Execute(new("delete from members where person_id = $1", connection), person);
            await Execute(new("""
                update people set name = '', email = '', keycloak_pending = false, last_seen_at = $2, deleted_at = $2 where id = $1
                """, connection), person, Now);
        });
        return result;
    }

    /// <summary>
    /// Whether someone deactivated owns a group once every hand-over under way is saved. One may have looked while they were
    /// still active. It holds its group until it is saved, so this waits for that, and any that starts later is refused.
    /// The groups are let go again before Keycloak is asked, so that nobody waits for that.
    /// </summary>
    private async Task<bool> OwnsAGroup(Guid person)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await LockGroupsOf(connection, person);
        return (await Read(new("select from members where person_id = $1 and role = 'owner'", connection), _ => true, person)).Count > 0;
    }

    private static Task LockGroupsOf(NpgsqlConnection connection, Guid person) => Execute(new("""
        select from groups where id in (select group_id from members where person_id = $1) order by id for no key update
        """, connection), person);

    /// <summary>
    /// Calls to Keycloak about one person take turns, and each looks again at what is saved by then. It isn't the person's
    /// row that is locked, because deactivating them must never wait for Keycloak. A database connection is held for as
    /// long as Keycloak takes to answer, which is fine for the few calls that an admin makes.
    /// </summary>
    private async Task TakeTurn(Guid person, Func<NpgsqlConnection, Task> call)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Execute(new("select pg_advisory_xact_lock(hashtextextended($1, 0))", connection), person.ToString());
        await call(connection);
        await transaction.CommitAsync();
    }

    /// <summary>Signs someone out everywhere, for good. Returns false when they are deactivated.</summary>
    public async Task<bool> EndSessions(Guid person) => await Execute(
        db.CreateCommand("update people set sessions_from = $2 where id = $1 and deactivated_at is null"), person, Now) > 0;

    /// <summary>In the order they were started.</summary>
    public Task<Page<KnownGroup>> Groups(Cursor? after) => ReadPage(db.CreateCommand($"""
        select g.id, g.name, owner.name, owner.deactivated_at is not null,
            (select count(*) from members where group_id = g.id)::int,
            (select coalesce(sum(length(content)), 0) from notes where group_id = g.id)::bigint,
            array(select p.id {Editors}), array(select p.name {Editors}), g.created_at, g.id
        from groups g
        left join members m on m.group_id = g.id and m.role = 'owner'
        left join people owner on owner.id = m.person_id
        where $1::timestamptz is null or (g.created_at, g.id) > ($1, $2::uuid)
        order by g.created_at, g.id limit {PageSize + 1}
        """), ReadGroup, after?.At, after?.Id);

    /// <summary>
    /// Hands on a deactivated owner's group to someone who can edit it, for an admin. Returns null when there is no such
    /// group, or whoever asks is deactivated.
    /// </summary>
    public async Task<MemberChange?> HandOn(Guid group, Guid by, Guid person)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (!await KeepRight(connection, by, null)) return null;
        // Takes its turn with ChangeGroup.
        if ((await Read(new("select from groups where id = $1 for no key update", connection), _ => true, group)).Count == 0) return null;
        // The old owner goes first, because the database never lets a group have two.
        if (await Execute(new("""
            update members set role = 'edit' where group_id = $1 and role = 'owner'
                and exists (select from people where id = person_id and deactivated_at is not null)
            """, connection), group) == 0) return MemberChange.OwnerIsActive;
        if (await Execute(new("""
            update members set role = 'owner' where group_id = $1 and person_id = $2 and role = 'edit'
                and exists (select from people where id = person_id and deactivated_at is null)
            """, connection), group, person) == 0) return MemberChange.CannotEdit;
        await transaction.CommitAsync();
        return MemberChange.Done;
    }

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
        // Locked, so that a link being made right now is saved first, and can then be taken away.
        var roles = (await Read(new("select person_id, role from members where group_id = $1 and person_id in ($2, $3) for update", connection),
            row => (Id: row.GetGuid(0), Role: GroupRoles.Read(row.GetString(1))), group, by, person)).ToDictionary(row => row.Id, row => row.Role);
        if (!roles.TryGetValue(by, out var mine) || !roles.TryGetValue(person, out var theirs)) return MemberChange.NotAMember;
        var result = await change(connection, mine, theirs);
        if (result == MemberChange.Done) await transaction.CommitAsync();
        return result;
    }

    private const string SelectPeople = """
        select p.id, p.name, p.email, (select count(*) from members where person_id = p.id)::int, p.last_seen_at,
            p.deactivated_at is not null, p.keycloak_pending, p.created_at, p.id
        from people p where p.deleted_at is null
        """;

    private static KnownPerson ReadPerson(NpgsqlDataReader row) => new(
        row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetInt32(3), row.GetDateTime(4), row.GetBoolean(5), row.GetBoolean(6));

    // Those who could be handed the group g.
    private const string Editors = """
        from members e join people p on p.id = e.person_id
        where e.group_id = g.id and e.role = 'edit' and p.deactivated_at is null order by p.name, p.id
        """;

    private static KnownGroup ReadGroup(NpgsqlDataReader row)
    {
        var (owner, ownerDeactivated) = (row.IsDBNull(2) ? null : row.GetString(2), row.GetBoolean(3));
        var editors = row.GetFieldValue<Guid[]>(6).Zip(row.GetFieldValue<string[]>(7), (id, name) => new PersonName(id, name));
        return new(row.GetGuid(0), row.GetString(1), owner, ownerDeactivated, row.GetInt32(4), row.GetInt64(5),
            ownerDeactivated ? [.. editors] : null);
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}
