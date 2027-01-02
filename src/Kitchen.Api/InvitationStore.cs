using Npgsql;
using static Kitchen.Api.Database;

namespace Kitchen.Api;

/// <summary>Keeps the links that let someone join a group, or start one.</summary>
public sealed class InvitationStore(NpgsqlDataSource db, TimeProvider clock, IConfiguration settings)
{
    /// <summary>How many links can be open at once for a group, and how many of those that start one.</summary>
    public int Most { get; } = settings.GetValue("Limits:Invitations", 100);

    /// <summary>
    /// Makes a link to join the group, or to start one when there is no group. It works once, for 7 days. There is no
    /// place for it when the person can't make one now.
    /// </summary>
    public async Task<Added<NewInvitation>> Invite(Guid? group, GroupRole? role, string label, Guid by)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // With a group, this also takes turns with others who add to it.
        if (!await AccountStore.KeepRight(connection, by, group)) return new(Addition.NoPlace);
        if (group is null) await Execute(new("select pg_advisory_xact_lock(5459488)", connection));
        var open = await Read(new($"with links as ({Links}) select count(*) from links where state = 'open' and {OfGroup}", connection),
            row => row.GetInt64(0), Now, group);
        if (open.Single() >= Most) return new(Addition.TooMany);

        var (token, hash) = Secrets.NewToken();
        var now = Now;
        var made = await Read(new("""
            insert into invitations (id, token_hash, label, group_id, role, created_by, created_at, expires_at)
            values ($1, $2, $3, $4, $5, $6, $7, $8) returning id, expires_at
            """, connection), row => new NewInvitation(row.GetGuid(0), label, role, row.GetDateTime(1), token),
            Guid.CreateVersion7(), hash, label, group, role?.Text(), by, now, now.AddDays(7));
        await transaction.CommitAsync();
        return new(Addition.Done, made.Single());
    }

    /// <summary>The group's links that still work, or those that start a group when there is no group. Newest first.</summary>
    public Task<Page<Invitation>> Invitations(Guid? group, Cursor? after) => ReadPage(db.CreateCommand($"""
        with links as ({Links})
        select id, label, role, expires_at, created_at, id from links
        where state = 'open' and {OfGroup} and ($3::timestamptz is null or (created_at, id) < ($3, $4::uuid))
        order by created_at desc, id desc limit {PageSize + 1}
        """), row => new Invitation(row.GetGuid(0), row.GetString(1), ReadRole(row, 2), row.GetDateTime(3)),
        Now, group, after?.At, after?.Id);

    /// <summary>
    /// Returns false when it has been used, and null when there is none or the person can't edit the group now. Without
    /// a group it is for admins, which the database doesn't know about.
    /// </summary>
    public async Task<bool?> CancelInvitation(Guid? group, Guid id, Guid by)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Looked at only once it is locked, as when accepting.
        await Execute(new("select from invitations where id = $1 for update", connection), id);
        var cancelled = await Read(new($"""
            update invitations set cancelled_at = case when accepted_at is null then coalesce(cancelled_at, $1) end, label = ''
            where id = $3 and {OfGroup} and ($2 is null or exists (
                select from members where group_id = $2 and person_id = $4 and role in ('edit', 'owner')))
            returning accepted_at is null
            """, connection), row => (bool?)row.GetBoolean(0), Now, group, id, by);
        await transaction.CommitAsync();
        return cancelled.SingleOrDefault();
    }

    /// <summary>
    /// Cancels every unused link that someone made, for good: getting back the right to invite doesn't bring them back.
    /// Without a group, that is their links for every group and those that start one.
    /// </summary>
    public async Task CancelAll(NpgsqlConnection connection, Guid by, Guid? group)
    {
        const string unused = "created_by = $1 and ($2::uuid is null or group_id = $2) and accepted_at is null and cancelled_at is null";
        // In the order that deleting a group locks them, so that the two can't wait for each other.
        await Execute(new($"select from invitations where {unused} order by id for update", connection), by, group);
        await Execute(new($"update invitations set cancelled_at = $3, label = '' where {unused}", connection), by, group, Now);
    }

    /// <summary>
    /// Empties the labels of links that don't work any more. A label says who a link is for, and is only shown while it is
    /// open. Using or cancelling a link empties it too, so this is for those that expired, and those from before that was so.
    /// </summary>
    public Task ForgetLabels() => EmptyLabels($"id in (with links as ({Links}) select id from links where state <> 'open')", Now);

    /// <summary>Empties every label that has someone's name or email address in it, and those of the links that they used.</summary>
    public static Task ForgetPerson(NpgsqlConnection connection, Guid person) => EmptyLabels(connection, """
        accepted_by = $1 or exists (select from people where id = $1 and
            (btrim(name) <> '' and strpos(lower(label), lower(btrim(name))) > 0 or email <> '' and strpos(lower(label), lower(email)) > 0))
        """, person);

    private async Task EmptyLabels(string which, params object?[] values)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await EmptyLabels(connection, which, values);
        await transaction.CommitAsync();
    }

    private static async Task EmptyLabels(NpgsqlConnection connection, string which, params object?[] values)
    {
        // In the same order as CancelAll, for the same reason.
        await Execute(new($"select from invitations where label <> '' and ({which}) order by id for update", connection), values);
        await Execute(new($"update invitations set label = '' where label <> '' and ({which})", connection), values);
    }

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
        await Execute(new("update invitations set accepted_at = $2, accepted_by = $3, group_id = $4, label = '' where id = $1", connection),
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
}
