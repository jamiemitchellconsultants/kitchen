using Microsoft.AspNetCore.Authentication;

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
        invitations.MapGet("/", (Guid group, Cursor? after, InvitationStore store) => store.Invitations(group, after))
            .Needs(GroupRole.Edit);
        invitations.MapPost("/", async (Guid group, InviteRequest asked, HttpContext http, InvitationStore store) =>
            asked.Role == GroupRole.Owner
                ? Results.Problem("You can invite someone to view or to edit, but not to own the group.", statusCode: 400)
                : await Invite(group, asked.Role, asked.Label, http, store))
            .Produces<NewInvitation>(201).Needs(GroupRole.Edit);
        invitations.MapDelete("/{id:guid}", (Guid group, Guid id, HttpContext http, InvitationStore store) => Cancel(group, id, http, store))
            .Needs(GroupRole.Edit);
    }

    /// <summary>Links to start a group, made by admins.</summary>
    public static void MapHouseholdInvitations(this RouteGroupBuilder admin)
    {
        var invitations = admin.MapGroup("/invitations").WithTags("Admin");
        invitations.MapGet("/", (Cursor? after, InvitationStore store) => store.Invitations(null, after));
        invitations.MapPost("/", (InviteHouseholdRequest asked, HttpContext http, InvitationStore store) =>
            Invite(null, null, asked.Label, http, store)).Produces<NewInvitation>(201);
        invitations.MapDelete("/{id:guid}", (Guid id, HttpContext http, InvitationStore store) => Cancel(null, id, http, store));
    }

    /// <summary>What someone who was sent a link does with it.</summary>
    public static void MapAccepting(this WebApplication app)
    {
        // Anyone can send these, and a link's token is short.
        var invitations = app.MapGroup("/api/invitations").PeopleOnly().WithTags("Invitations").TakesUpTo(8 * 1024);
        // A POST, so that the token stays out of the address.
        invitations.MapPost("/look", (LookRequest asked, InvitationStore store) => store.Look(Secrets.Hash(asked.Token)))
            .AllowAnonymous();
        invitations.MapPost("/accept", async (AcceptRequest asked, HttpContext http, InvitationStore store, AccountStore accounts, IKeycloak keycloak) =>
        {
            if (await CheckAccount(http, accounts, keycloak) is { } refusal) return refusal;
            var groupName = Groups.OneLine(asked.GroupName ?? "") is { Length: > 0 } name ? name : null;
            return await store.Accept(Secrets.Hash(asked.Token), http.Visitor(), groupName) switch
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

    /// <summary>
    /// The clean-up may have deleted the account of someone not known here, while they stayed signed in to Kitchen. If
    /// they joined with it, they could never sign in again. This goes before the store locks anything.
    /// </summary>
    private static async Task<IResult?> CheckAccount(HttpContext http, AccountStore accounts, IKeycloak keycloak)
    {
        var person = http.Visitor().Person;
        if (await accounts.IsKnown(person)) return null;
        try
        {
            if (await keycloak.Exists(person)) return null;
        }
        catch (Exception e)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Invitations).FullName!)
                .LogWarning("Keycloak didn't say whether an account exists: {Why}", e.Message);
            return Results.Problem("Your account couldn't be checked just now. Try again in a moment.", statusCode: 502);
        }
        await http.SignOutAsync(SignIn.Session);
        return Results.Unauthorized();
    }

    private static async Task<IResult> Invite(Guid? group, GroupRole? role, string? label, HttpContext http, InvitationStore store)
    {
        if (Groups.OneLine(label ?? "") is not { } line)
            return Results.Problem("The label must be one line of up to 100 characters.", statusCode: 400);
        return await store.Invite(group, role, line, http.Visitor().Person) switch
        {
            { Saved: { } made } => Results.Created((string?)null, made),
            { Result: Addition.TooMany } => Results.Problem(
                $"There are {store.Most} invitations waiting, and there can't be more. Cancel one first.", statusCode: 409),
            _ => await http.RefusalNow(),
        };
    }

    private static async Task<IResult> Cancel(Guid? group, Guid id, HttpContext http, InvitationStore store) =>
        await store.CancelInvitation(group, id, http.Visitor().Person) switch
        {
            null => await http.RefusalNow(),
            true => Results.NoContent(),
            false => Results.Problem("This link has already been used.", statusCode: 409),
        };
}
