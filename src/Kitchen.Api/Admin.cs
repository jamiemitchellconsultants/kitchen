namespace Kitchen.Api;

public record NewOwner(Guid Person);

/// <summary>A temporary password. This is the only answer that holds it.</summary>
public record NewPassword(string Password);

/// <summary>What an admin can do about the people and groups here. None of it shows what is in a group.</summary>
public static class Admin
{
    public static void MapPeopleAndGroups(this RouteGroupBuilder admin)
    {
        var people = admin.MapGroup("/people").WithTags("Admin");
        people.MapGet("/", (Cursor? after, AccountStore accounts) => accounts.People(after));
        people.MapPost("/{id:guid}/deactivate", Deactivate).Produces<KnownPerson>();
        people.MapPost("/{id:guid}/reactivate", Reactivate).Produces<KnownPerson>();
        people.MapPost("/{id:guid}/new-password", GivePassword).Produces<NewPassword>();
        people.MapDelete("/{id:guid}", Delete).Produces(204);

        var groups = admin.MapGroup("/groups").WithTags("Admin");
        groups.MapGet("/", (Cursor? after, AccountStore accounts) => accounts.Groups(after));
        groups.MapPut("/{id:guid}/owner", async (Guid id, NewOwner asked, HttpContext http, AccountStore accounts) =>
            await accounts.HandOn(id, http.Visitor().Person, asked.Person) is { } change ? Groups.Answer(change) : await http.RefusalNow());
    }

    /// <summary>
    /// Kitchen's mark is saved first, and is enough to shut someone out. It stays pending until Keycloak has shut the
    /// account too, and pressing the button again asks again.
    /// </summary>
    private static async Task<IResult> Deactivate(Guid id, HttpContext http, AccountStore accounts, IKeycloak keycloak)
    {
        var by = http.Visitor().Person;
        if (id == by) return Results.Problem("You can't deactivate yourself. Ask another admin.", statusCode: 409);
        if (!await accounts.Deactivate(id, by)) return await http.RefusalNow();
        try
        {
            await accounts.ShutAccount(id, () => keycloak.Disable(id));
        }
        catch (Exception e)
        {
            Log(http).LogWarning("Keycloak didn't confirm that an account is shut: {Why}", e.Message);
        }
        return Results.Ok(await accounts.Person(id));
    }

    /// <summary>Keycloak goes first, because it may still have sessions that would let someone in without a password.</summary>
    private static async Task<IResult> Reactivate(Guid id, HttpContext http, AccountStore accounts, IKeycloak keycloak)
    {
        try
        {
            // Whoever asks was active when they were let in. If they have been deactivated since, this must not undo it.
            if (id != http.Visitor().Person) await accounts.Reactivate(id, () => keycloak.Enable(id));
        }
        catch (Exception e)
        {
            Log(http).LogWarning("Keycloak didn't confirm that an account is open: {Why}", e.Message);
            return Results.Problem("Keycloak didn't confirm it, so this person is still deactivated. Try again in a minute.", statusCode: 502);
        }
        return await accounts.Person(id) is { } person ? Results.Ok(person) : Results.NotFound();
    }

    private static async Task<IResult> GivePassword(Guid id, HttpContext http, AccountStore accounts, IKeycloak keycloak)
    {
        if (id == http.Visitor().Person) return Results.Problem("Change your own password on Keycloak's page.", statusCode: 409);
        if (await accounts.Person(id) is not { } person) return Results.NotFound();
        if (person.Deactivated) return Deactivated();
        var password = Secrets.NewPassword();
        try
        {
            await keycloak.SetTemporaryPassword(id, password);
        }
        catch (Exception e)
        {
            Log(http).LogWarning("Keycloak didn't confirm a new password: {Why}", e.Message);
            return Results.Problem("Keycloak didn't confirm the new password. The old one may have stopped working, so try again in a minute.",
                statusCode: 502);
        }
        return await accounts.EndSessions(id) ? Results.Ok(new NewPassword(password)) : Deactivated();

        static IResult Deactivated() => Results.Problem("This person is deactivated. Reactivate them first.", statusCode: 409);
    }

    /// <summary>
    /// Deletes the login, and then the name and address here. What they made stays with their groups. If only Keycloak did
    /// its part, pressing the button again does the rest.
    /// </summary>
    private static async Task<IResult> Delete(Guid id, HttpContext http, AccountStore accounts, IKeycloak keycloak)
    {
        return await accounts.Delete(id, http.Visitor().Person, DeleteLogin) switch
        {
            Deletion.Done => Results.NoContent(),
            Deletion.StillActive => Results.Problem("Deactivate them first.", statusCode: 409),
            Deletion.OwnsAGroup => Results.Problem("They own a group. Hand it to someone else first.", statusCode: 409),
            Deletion.LoginRemains => Results.Problem(
                "Keycloak didn't confirm that the login is deleted, so nothing was changed here. Try again in a minute.", statusCode: 502),
            _ => await http.RefusalNow(),
        };

        async Task<bool> DeleteLogin()
        {
            try
            {
                await keycloak.Delete(id);
                return true;
            }
            catch (Exception e)
            {
                Log(http).LogWarning("Keycloak didn't confirm that an account is deleted: {Why}", e.Message);
                return false;
            }
        }
    }

    private static ILogger Log(HttpContext http) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Admin).FullName!);
}
