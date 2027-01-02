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
}
