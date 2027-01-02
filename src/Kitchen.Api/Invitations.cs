namespace Kitchen.Api;

public record InviteRequest(GroupRole Role, string? Label = null);

public record InviteHouseholdRequest(string? Label = null);

public record LookRequest(string Token);

public record AcceptRequest(string Token, string? GroupName = null);

public record Joined(GroupName Group);

/// <summary>Links that let someone join a group, or start one. The token is never logged, and only its maker is sent it.</summary>
public static class Invitations
{
    /// <summary>Links to join a group, made by those who can edit it.</summary>
    public static void MapInvitations(this RouteGroupBuilder api)
    {
        var invitations = api.MapGroup("/invitations").PeopleOnly().WithTags("Invitations");
        invitations.MapGet("/", (Guid group, Cursor? after, AccountStore accounts) => accounts.Invitations(group, after))
            .Needs(GroupRole.Edit);
        invitations.MapPost("/", async (Guid group, InviteRequest asked, HttpContext http, AccountStore accounts) =>
            asked.Role == GroupRole.Owner
                ? Results.Problem("You can invite someone to view or to edit, but not to own the group.", statusCode: 400)
                : await Invite(group, asked.Role, asked.Label, http, accounts))
            .Produces<NewInvitation>(201).Needs(GroupRole.Edit);
        invitations.MapDelete("/{id:guid}", (Guid group, Guid id, AccountStore accounts) => Cancel(group, id, accounts))
            .Needs(GroupRole.Edit);
    }

    /// <summary>Links to start a group, made by admins.</summary>
    public static void MapHouseholdInvitations(this RouteGroupBuilder admin)
    {
        var invitations = admin.MapGroup("/invitations").WithTags("Admin");
        invitations.MapGet("/", (Cursor? after, AccountStore accounts) => accounts.Invitations(null, after));
        invitations.MapPost("/", (InviteHouseholdRequest asked, HttpContext http, AccountStore accounts) =>
            Invite(null, null, asked.Label, http, accounts)).Produces<NewInvitation>(201);
        invitations.MapDelete("/{id:guid}", (Guid id, AccountStore accounts) => Cancel(null, id, accounts));
    }

    /// <summary>What someone who was sent a link does with it.</summary>
    public static void MapAccepting(this WebApplication app)
    {
        var invitations = app.MapGroup("/api/invitations").PeopleOnly().WithTags("Invitations");
        // A POST, so that the token stays out of the address.
        invitations.MapPost("/look", (LookRequest asked, AccountStore accounts) => accounts.Look(Secrets.Hash(asked.Token)))
            .AllowAnonymous();
        invitations.MapPost("/accept", async (AcceptRequest asked, HttpContext http, AccountStore accounts) =>
        {
            var groupName = Groups.OneLine(asked.GroupName ?? "") is { Length: > 0 } name ? name : null;
            return await accounts.Accept(Secrets.Hash(asked.Token), http.Visitor(), groupName) switch
            {
                null => Results.Unauthorized(),
                { Group: { } group } => Results.Ok(new Joined(group)),
                { State: InvitationState.Open } => Groups.BadName(),
                { State: InvitationState.Used } => Dead("This link has been used. Ask for another."),
                { State: InvitationState.Expired } => Dead("This link has expired. Ask for another."),
                { State: InvitationState.Cancelled } => Dead("This link was cancelled. Ask for another."),
                _ => Results.Problem("This link isn't one of ours. Check that you have all of it.", statusCode: 404),
            };
        }).Produces<Joined>();

        static IResult Dead(string why) => Results.Problem(why, statusCode: 409);
    }

    private static async Task<IResult> Invite(Guid? group, GroupRole? role, string? label, HttpContext http, AccountStore accounts) =>
        Groups.OneLine(label ?? "") is { } line
            ? Results.Created((string?)null, await accounts.Invite(group, role, line, http.Visitor().Person))
            : Results.Problem("The label must be one line of up to 100 characters.", statusCode: 400);

    private static async Task<IResult> Cancel(Guid? group, Guid id, AccountStore accounts) =>
        await accounts.CancelInvitation(group, id) switch
        {
            null => Results.NotFound(),
            true => Results.NoContent(),
            false => Results.Problem("This link has already been used.", statusCode: 409),
        };
}
