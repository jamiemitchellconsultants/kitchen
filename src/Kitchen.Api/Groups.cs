namespace Kitchen.Api;

public record GroupChange(string Name);

public record RoleChange(GroupRole Role);

/// <summary>The group itself, and who is in it.</summary>
public static class Groups
{
    public static void MapMembers(this RouteGroupBuilder api)
    {
        var people = api.MapGroup("").PeopleOnly().WithTags("Groups");
        people.MapGet("/", async (Guid group, HttpContext http, AccountStore accounts) =>
            await accounts.NameOf(group) is { } name ? Results.Ok(new Membership(group, name, http.Role())) : Results.NotFound())
            .Produces<Membership>().Needs(GroupRole.View);
        people.MapPut("/", async (Guid group, GroupChange asked, HttpContext http, AccountStore accounts) =>
        {
            if (OneLine(asked.Name) is not { Length: > 0 } name) return BadName();
            var change = await accounts.Rename(group, http.Visitor().Person, name);
            return change == MemberChange.Done ? Results.Ok(new Membership(group, name, http.Role())) : Answer(change);
        }).Produces<Membership>().Needs(GroupRole.Owner);
        people.MapDelete("/", async (Guid group, HttpContext http, AccountStore accounts) =>
            await accounts.DeleteGroup(group, http.Visitor().Person) ? Results.NoContent() : await http.RefusalNow())
            .Needs(GroupRole.Owner);

        var members = people.MapGroup("/members");
        members.MapGet("/", (Guid group, Cursor? after, AccountStore accounts) => accounts.Members(group, after)).Needs(GroupRole.View);
        members.MapPut("/{person:guid}", async (Guid group, Guid person, RoleChange change, HttpContext http, AccountStore accounts) =>
            Answer(await accounts.ChangeRole(group, http.Visitor().Person, person, change.Role))).Needs(GroupRole.Owner);
        // Anyone can leave. The store checks who is removing whom.
        members.MapDelete("/{person:guid}", async (Guid group, Guid person, HttpContext http, AccountStore accounts) =>
            Answer(await accounts.RemoveMember(group, http.Visitor().Person, person))).Needs(GroupRole.View);
    }

    /// <summary>A name or label without the spaces around it, or null when it is over 100 characters or has line breaks.</summary>
    public static string? OneLine(string text) =>
        text.Trim() is { Length: <= 100 } line && !line.Any(char.IsControl) ? line : null;

    public static IResult BadName() => Results.Problem("The group's name must be one line of 1 to 100 characters.", statusCode: 400);

    public static IResult Answer(MemberChange change) => change switch
    {
        MemberChange.Done => Results.NoContent(),
        MemberChange.NotAMember => Results.NotFound(),
        MemberChange.NotTheOwner => Access.NotTheOwner(),
        MemberChange.NeedsAnOwner => Results.Problem("The group needs an owner. Hand it to someone else first.", statusCode: 409),
        MemberChange.OwnerIsActive => Results.Problem("Only a deactivated owner's group can be handed on.", statusCode: 409),
        MemberChange.CannotEdit => Results.Problem("Only someone who can edit can be handed the group.", statusCode: 409),
        _ => throw new ArgumentOutOfRangeException(nameof(change)),
    };
}
