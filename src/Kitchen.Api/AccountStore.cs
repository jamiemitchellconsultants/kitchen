using Npgsql;

namespace Kitchen.Api;

/// <summary>Keeps people, the groups they belong to, and invitations.</summary>
public sealed class AccountStore(NpgsqlDataSource db, TimeProvider clock)
{
    private const int PageSize = 50;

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

    /// <summary>Returns false when there is no such group.</summary>
    public async Task<bool> Rename(Guid group, string name) =>
        await Execute(db.CreateCommand("update groups set name = $2 where id = $1"), group, name) > 0;

    /// <summary>Deletes the group and everything in it. Returns false when the person doesn't own it now.</summary>
    public async Task<bool> DeleteGroup(Guid group, Guid by)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Accepting locks an invitation and then the group, so this does too. Otherwise each could wait for the other.
        await Execute(new("select from invitations where group_id = $1 for update", connection), group);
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

    /// <summary>Changes what someone can do. Making someone the owner hands the group over, and the old owner can then edit.</summary>
    public Task<MemberChange> ChangeRole(Guid group, Guid by, Guid person, GroupRole role) =>
        ChangeMember(group, by, person, async (connection, mine, theirs) =>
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
            await Execute(new("update members set role = $3 where group_id = $1 and person_id = $2", connection),
                group, person, role.Text());
            return MemberChange.Done;
        });

    /// <summary>Removes someone. Anyone but the owner can remove themselves.</summary>
    public Task<MemberChange> RemoveMember(Guid group, Guid by, Guid person) =>
        ChangeMember(group, by, person, async (connection, mine, theirs) =>
        {
            if (by != person && mine != GroupRole.Owner) return MemberChange.NotTheOwner;
            if (theirs == GroupRole.Owner) return MemberChange.NeedsAnOwner;
            await Execute(new("delete from members where group_id = $1 and person_id = $2", connection), group, person);
            return MemberChange.Done;
        });

    /// <summary>Makes a link to join the group, or to start one when there is no group. It works once, for 7 days.</summary>
    public async Task<NewInvitation> Invite(Guid? group, GroupRole? role, string label, Guid by)
    {
        var (token, hash) = Secrets.NewToken();
        var now = Now;
        return (await Read(db.CreateCommand("""
            insert into invitations (id, token_hash, label, group_id, role, created_by, created_at, expires_at)
            values ($1, $2, $3, $4, $5, $6, $7, $8) returning id, expires_at
            """), row => new NewInvitation(row.GetGuid(0), label, role, row.GetDateTime(1), token),
            Guid.CreateVersion7(), hash, label, group, role?.Text(), by, now, now.AddDays(7))).Single();
    }

    /// <summary>The group's links that still work, or those that start a group when there is no group. Newest first.</summary>
    public Task<Page<Invitation>> Invitations(Guid? group, Cursor? after) => ReadPage(db.CreateCommand($"""
        with links as ({Links})
        select id, label, role, expires_at, created_at, id from links
        where state = 'open' and {OfGroup} and ($3::timestamptz is null or (created_at, id) < ($3, $4::uuid))
        order by created_at desc, id desc limit {PageSize + 1}
        """), row => new Invitation(row.GetGuid(0), row.GetString(1), ReadRole(row, 2), row.GetDateTime(3)),
        Now, group, after?.At, after?.Id);

    /// <summary>Returns false when it has been used, and null when there is none.</summary>
    public async Task<bool?> CancelInvitation(Guid? group, Guid id) => (await Read(db.CreateCommand($"""
        update invitations set cancelled_at = case when accepted_at is null then coalesce(cancelled_at, $1) end
        where id = $3 and {OfGroup} returning accepted_at is null
        """), row => (bool?)row.GetBoolean(0), Now, group, id)).SingleOrDefault();

    public async Task<InvitationDetails> Look(byte[] hash) => await Find(db.CreateCommand(FindLink), hash) switch
    {
        null => new(InvitationState.Unknown),
        { State: InvitationState.Open } link => new(link.State, link.Group, link.Role, link.Maker),
        var link => new(link.State),
    };

    /// <summary>
    /// Adds someone to the group, or starts one that they own. Returns null when they are deactivated. Someone already
    /// in the group stays as they are, and the link can still be used.
    /// </summary>
    public async Task<Acceptance?> Accept(byte[] hash, Visitor visitor, string? groupName)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var person = visitor.Person;
        // Undone with everything else if the link is no good.
        await Execute(new("insert into people (id, name, email) values ($1, $2, $3) on conflict do nothing", connection),
            person, visitor.Name, visitor.Email);
        var active = await Read(new("select deactivated_at is null from people where id = $1 for share", connection),
            row => row.GetBoolean(0), person);
        if (!active.Single()) return null;

        // Looked at only once it is locked, to see what was saved while this waited.
        await Execute(new("select from invitations where token_hash = $1 for update", connection), hash);
        if (await Find(new(FindLink, connection), hash) is not { } link) return new(InvitationState.Unknown);

        // Pressing the button twice, or coming back to the page, isn't a mistake.
        if (link is { State: InvitationState.Used, Group: { } joined } && link.UsedBy == person && await IsIn(joined.Id))
            return new(link.State, joined);
        if (link.State != InvitationState.Open) return new(link.State);

        var group = link.Group;
        if (group is null)
        {
            if (groupName is null) return new(link.State);
            group = new(Guid.CreateVersion7(), groupName);
            await Execute(new("insert into groups (id, name) values ($1, $2)", connection), group.Id, group.Name);
        }
        var added = await Execute(new(
            "insert into members (group_id, person_id, role) values ($1, $2, $3) on conflict do nothing", connection),
            group.Id, person, (link.Role ?? GroupRole.Owner).Text());
        if (added == 0) return new(link.State, group);

        // A link that started a group remembers which, so that accepting it again finds the group.
        await Execute(new("update invitations set accepted_at = $2, accepted_by = $3, group_id = $4 where id = $1", connection),
            link.Id, Now, person, group.Id);
        await transaction.CommitAsync();
        return new(InvitationState.Used, group);

        async Task<bool> IsIn(Guid id) => (await Read(
            new("select from members where group_id = $1 and person_id = $2", connection), _ => true, id, person)).Count > 0;
    }

    private record Link(Guid Id, InvitationState State, GroupName? Group, GroupRole? Role, string Maker, Guid? UsedBy);

    // $1 is the time. A link stops working when whoever made it could no longer make it.
    private const string Links = """
        select i.id, i.token_hash, i.label, i.role, i.created_at, i.expires_at, i.accepted_by,
            i.group_id, g.name as group_name, maker.name as maker_name,
            case
                when i.accepted_at is not null then 'used'
                when i.cancelled_at is not null then 'cancelled'
                when i.expires_at <= $1 then 'expired'
                when maker.deactivated_at is not null then 'cancelled'
                when i.role is not null and m.role is distinct from 'edit' and m.role is distinct from 'owner' then 'cancelled'
                else 'open'
            end as state
        from invitations i
        join people maker on maker.id = i.created_by
        left join groups g on g.id = i.group_id
        left join members m on m.group_id = i.group_id and m.person_id = i.created_by
        """;

    private const string FindLink = $"""
        with links as ({Links})
        select id, state, group_id, group_name, role, maker_name, accepted_by from links where token_hash = $2
        """;

    // $2 is the group, or null for links that start one. Those have no role, and get a group only once they are used.
    private const string OfGroup = "(role is null) = ($2::uuid is null) and ($2 is null or group_id = $2)";

    private async Task<Link?> Find(NpgsqlCommand findLink, byte[] hash) => (await Read(findLink, row => new Link(
        row.GetGuid(0), Enum.Parse<InvitationState>(row.GetString(1), ignoreCase: true),
        row.IsDBNull(2) ? null : new(row.GetGuid(2), row.GetString(3)), ReadRole(row, 4), row.GetString(5),
        row.IsDBNull(6) ? null : row.GetGuid(6)), Now, hash)).SingleOrDefault();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Changes to who is in a group take turns, and each looks again at what both people can do, because the turn
    /// before may have changed it.
    /// </summary>
    private async Task<MemberChange> ChangeMember(Guid group, Guid by, Guid person,
        Func<NpgsqlConnection, GroupRole, GroupRole, Task<MemberChange>> change)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Execute(new("select from groups where id = $1 for no key update", connection), group);
        var roles = (await Read(new("select person_id, role from members where group_id = $1 and person_id in ($2, $3)", connection),
            row => (Id: row.GetGuid(0), Role: GroupRoles.Read(row.GetString(1))), group, by, person)).ToDictionary(row => row.Id, row => row.Role);
        if (!roles.TryGetValue(by, out var mine) || !roles.TryGetValue(person, out var theirs)) return MemberChange.NotAMember;
        var result = await change(connection, mine, theirs);
        if (result == MemberChange.Done) await transaction.CommitAsync();
        return result;
    }

    private static GroupRole? ReadRole(NpgsqlDataReader row, int column) =>
        row.IsDBNull(column) ? null : GroupRoles.Read(row.GetString(column));

    /// <summary>The query's last two columns are what it is sorted by, and it asks for one row more than a page.</summary>
    private static async Task<Page<T>> ReadPage<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, params object?[] values)
    {
        var rows = await Read(command, row => (Item: read(row),
            Key: new Cursor(row.GetDateTime(row.FieldCount - 2), row.GetGuid(row.FieldCount - 1))), values);
        return new([.. rows.Take(PageSize).Select(row => row.Item)], rows.Count > PageSize ? rows[PageSize - 1].Key.ToString() : null);
    }

    private static async Task<List<T>> Read<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> read, params object?[] values)
    {
        await using var _ = command;
        AddValues(command, values);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync()) rows.Add(read(reader));
        return rows;
    }

    private static async Task<int> Execute(NpgsqlCommand command, params object?[] values)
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
