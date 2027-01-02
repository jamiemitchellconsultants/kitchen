using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kitchen.Api.Tests;

/// <summary>What an admin can do about people and groups, and what Keycloak is told.</summary>
public class AdminTests(KitchenFactory factory) : IClassFixture<KitchenFactory>, IDisposable
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    public void Dispose() => factory.KeycloakAdmin.ComeBack();

    private static Task<HttpResponseMessage> Press(HttpClient admin, Guid person, string button) =>
        admin.PostAsync($"/api/admin/people/{person}/{button}", null, Stop);

    /// <summary>Gives the person's row, as it is after pressing the button.</summary>
    private static async Task<JsonObject> Pressed(HttpClient admin, Guid person, string button)
    {
        var response = await Press(admin, person, button);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!;
    }

    private static void Is(JsonObject row, bool deactivated, bool pending) =>
        Assert.Equal((deactivated, pending), ((bool)row["deactivated"]!, (bool)row["keycloakPending"]!));

    private static async Task<HttpStatusCode> Get(HttpClient client, string path = "/api/me") => (await client.GetAsync(path, Stop)).StatusCode;

    private static async Task<JsonObject> Made(HttpClient client, string path, JsonObject asked)
    {
        var response = await client.PostAsJsonAsync(path, asked, Stop);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!;
    }

    private static Task<HttpResponseMessage> HandOn(HttpClient admin, Guid group, Guid person) =>
        admin.PutAsJsonAsync($"/api/admin/groups/{group}/owner", new JsonObject { ["person"] = person.ToString() }, Stop);

    private static async Task<List<JsonObject>> Everything(HttpClient admin, string path)
    {
        var (rows, next) = (new List<JsonObject>(), "");
        do
        {
            var page = (await admin.GetFromJsonAsync<JsonObject>($"{path}{next}", Stop))!;
            rows.AddRange(page["items"]!.AsArray().Select(row => row!.AsObject()));
            next = page["next"] is { } after ? $"?after={after}" : null;
        } while (next is not null);
        return rows;
    }

    private static string[] Names(JsonObject row) => [.. row.Select(field => field.Key).Order()];

    [Fact]
    public async Task Only_admins_get_in()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var (admin, client) = await factory.NewAdmin();
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'edit')", home.Group, admin);
        var key = await factory.WithKey(admin, home.Group, GroupRole.Edit);
        (HttpMethod, string)[] paths =
        [
            (HttpMethod.Get, "people"), (HttpMethod.Post, $"people/{other.Owner}/deactivate"), (HttpMethod.Post, $"people/{other.Owner}/reactivate"),
            (HttpMethod.Post, $"people/{other.Owner}/new-password"), (HttpMethod.Get, "groups"), (HttpMethod.Put, $"groups/{other.Group}/owner"),
        ];
        foreach (var (method, path) in paths)
        {
            async Task<HttpStatusCode> Ask(HttpClient asking) => (await asking.SendAsync(new(method, $"/api/admin/{path}"), Stop)).StatusCode;
            foreach (var outsider in new[] { home.Client, factory.As(Guid.NewGuid()), key }) Assert.Equal(HttpStatusCode.NotFound, await Ask(outsider));
            Assert.Equal(HttpStatusCode.Unauthorized, await Ask(factory.Nobody()));
            // Nothing is sent, which only a path that is there can mind.
            Assert.Equal(method == HttpMethod.Put ? HttpStatusCode.BadRequest : HttpStatusCode.OK, await Ask(client));
        }
    }

    [Fact]
    public async Task Deactivating_stops_the_next_request_and_their_keys()
    {
        var (home, person) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, person, GroupRole.Edit);
        var (_, admin) = await factory.NewAdmin();
        var theirs = KitchenFactory.Inside(home.Group, factory.As(person));
        var script = KitchenFactory.Inside(home.Group,
            factory.Script((string)(await Made(theirs, "keys", new() { ["name"] = "Script", ["role"] = "edit" }))["key"]!));
        var link = await Made(theirs, "invitations", new() { ["role"] = "view" });
        foreach (var client in new[] { theirs, script, home.Client }) Assert.Equal(HttpStatusCode.OK, await Get(client, "rooms"));

        var row = await Pressed(admin, person, "deactivate");
        Is(row, deactivated: true, pending: false);
        Assert.Equal((person, 1), ((Guid)row["id"]!, (int)row["groups"]!));
        foreach (var client in new[] { theirs, script }) Assert.Equal(HttpStatusCode.Unauthorized, await Get(client, "rooms"));
        Assert.Equal(HttpStatusCode.OK, await Get(home.Client, "rooms"));
        Assert.Equal(["disable"], factory.KeycloakAdmin.AskedAbout(person));

        // Their links and keys don't come back with them.
        Is(await Pressed(admin, person, "reactivate"), deactivated: false, pending: false);
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(script, "rooms"));
        var looked = await factory.Nobody().PostAsJsonAsync("/api/invitations/look", new JsonObject { ["token"] = (string)link["token"]! }, Stop);
        Assert.Equal("cancelled", (string)(await looked.Content.ReadFromJsonAsync<JsonObject>(Stop))!["state"]!);
    }

    [Fact]
    public async Task It_works_even_if_Keycloak_does_not_answer()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        factory.KeycloakAdmin.GoAway();
        Is(await Pressed(admin, home.Owner, "deactivate"), deactivated: true, pending: true);
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(home.Client));
        Is(await Pressed(admin, home.Owner, "deactivate"), deactivated: true, pending: true);

        factory.KeycloakAdmin.ComeBack();
        Is(await Pressed(admin, home.Owner, "deactivate"), deactivated: true, pending: false);
        Assert.Equal(["disable", "disable", "disable"], factory.KeycloakAdmin.AskedAbout(home.Owner));
    }

    [Fact]
    public async Task Reactivating_undoes_both()
    {
        var (home, browser) = (await factory.NewHousehold(), factory.Browser());
        var (_, admin) = await factory.NewAdmin();
        await Pressed(admin, home.Owner, "deactivate");
        factory.KeycloakAdmin.GoAway();
        Is(await Pressed(admin, home.Owner, "reactivate"), deactivated: false, pending: true);
        await factory.SignInAs(browser, home.Owner);
        Assert.Equal(HttpStatusCode.OK, await Get(browser, $"/api/groups/{home.Group}/rooms"));

        factory.KeycloakAdmin.ComeBack();
        Is(await Pressed(admin, home.Owner, "reactivate"), deactivated: false, pending: false);
        Assert.Equal(["disable", "enable", "enable"], factory.KeycloakAdmin.AskedAbout(home.Owner));
        Assert.Equal(HttpStatusCode.OK, await Get(browser));
    }

    [Fact]
    public async Task Keycloak_may_have_done_half_of_it_so_undoing_it_is_still_asked_for()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        factory.KeycloakAdmin.GoAway();
        await Pressed(admin, home.Owner, "deactivate");
        // The account may be disabled, with only its sessions left to end.
        Is(await Pressed(admin, home.Owner, "reactivate"), deactivated: false, pending: true);
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("all but ending sessions")]
    public async Task Reactivating_ends_the_Keycloak_sessions_that_deactivating_could_not(string answered)
    {
        // Kitchen's own client, and an account on the other side that a lost phone is still signed in to.
        var (enabled, signedIn, away) = (true, true, true);
        var network = new KeycloakNetwork
        {
            Answer = request =>
            {
                var logout = request.RequestUri!.AbsolutePath.EndsWith("/logout", StringComparison.Ordinal);
                if (away && (logout || answered == "nothing")) return new(HttpStatusCode.BadGateway);
                if (logout) signedIn = false;
                else enabled = request.Content!.ReadAsStringAsync(Stop).Result.Contains("true");
                return new(HttpStatusCode.NoContent);
            },
        };
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new KitchenFactory().Settings!).Build();
        using var keycloak = new Keycloak(settings, TimeProvider.System, network);
        await using var api = new KitchenFactory { OtherKeycloakAdmin = keycloak };
        var (home, (_, admin)) = (await api.NewHousehold(), await api.NewAdmin());

        Is(await Pressed(admin, home.Owner, "deactivate"), deactivated: true, pending: true);
        Is(await Pressed(admin, home.Owner, "reactivate"), deactivated: false, pending: true);
        Assert.True(signedIn);
        // It stays disabled for as long as the phone is signed in.
        Assert.Equal(answered == "nothing", enabled);

        away = false;
        Is(await Pressed(admin, home.Owner, "reactivate"), deactivated: false, pending: false);
        Assert.Equal((true, false), (enabled, signedIn));
    }

    [Fact]
    public async Task Keycloak_is_told_last_what_was_saved_last()
    {
        var home = await factory.NewHousehold();
        var (by, admin) = await factory.NewAdmin();
        var (started, finish) = (new TaskCompletionSource(), new TaskCompletionSource());
        factory.KeycloakAdmin.Before = async (what, _) =>
        {
            if (what != "disable") return;
            started.SetResult();
            await finish.Task;
        };
        var deactivating = Pressed(admin, home.Owner, "deactivate");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Stop);
        var reactivating = Pressed(admin, home.Owner, "reactivate");
        await KitchenFactory.Until(async () =>
            (await factory.Read<bool>("select deactivated_at is null from people where id = $1", home.Owner)).Single());
        Assert.Equal(["disable"], factory.KeycloakAdmin.AskedAbout(home.Owner));
        finish.SetResult();
        await deactivating;
        Is(await reactivating, deactivated: false, pending: false);
        Assert.Equal(["disable", "enable"], factory.KeycloakAdmin.AskedAbout(home.Owner));

        // The other way about: whoever's turn comes late tells it what is true by then, and not what they pressed.
        var (accounts, told) = (factory.Services.GetRequiredService<AccountStore>(), new List<bool>());
        foreach (var active in new[] { false, true }) Assert.True(await accounts.SetActive(home.Owner, by, active));
        for (var turn = 0; turn < 2; turn++)
            await accounts.TellKeycloak(home.Owner, deactivated => { told.Add(deactivated); return Task.CompletedTask; });
        Assert.Equal([false, false], told);

        // What changes while Keycloak is being told has still to be told.
        await accounts.TellKeycloak(home.Owner, _ => accounts.SetActive(home.Owner, by, false));
        Assert.True((await accounts.Person(home.Owner))!.KeycloakPending);
    }

    [Fact]
    public async Task Admins_cannot_deactivate_themselves()
    {
        var ((first, admin), (second, other)) = (await factory.NewAdmin(), await factory.NewAdmin());
        Assert.Equal(HttpStatusCode.Conflict, (await Press(admin, first, "deactivate")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Get(admin));
        Assert.Empty(factory.KeycloakAdmin.AskedAbout(first));

        Is(await Pressed(admin, second, "deactivate"), deactivated: true, pending: false);
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(other, "/api/admin/people"));
    }

    [Fact]
    public async Task Two_admins_cannot_deactivate_each_other()
    {
        var ((first, admin), (second, _)) = (await factory.NewAdmin(), await factory.NewAdmin());
        foreach (var button in new[] { "deactivate", "reactivate" })
        {
            await factory.Run("update people set deactivated_at = null where id = $1", first);
            var asked = await factory.AskDuring($"update people set deactivated_at = now() where id = '{first}'", () => Press(admin, second, button));
            Assert.Equal(HttpStatusCode.Unauthorized, asked.StatusCode);
        }
        Assert.True((await factory.Read<bool>("select deactivated_at is null from people where id = $1", second)).Single());
        Assert.Empty(factory.KeycloakAdmin.AskedAbout(second));
    }

    [Fact]
    public async Task Someone_unknown_is_not_found()
    {
        var (_, admin) = await factory.NewAdmin();
        foreach (var button in new[] { "deactivate", "reactivate", "new-password" })
        {
            var nobody = Guid.NewGuid();
            Assert.Equal(HttpStatusCode.NotFound, (await Press(admin, nobody, button)).StatusCode);
            Assert.Empty(factory.KeycloakAdmin.AskedAbout(nobody));
        }
    }

    [Theory]
    [InlineData("deactivate", "reactivate")]
    [InlineData("new-password")]
    public async Task Sessions_from_before_stay_ended(params string[] buttons)
    {
        var (home, old, fresh) = (await factory.NewHousehold(), factory.Browser(), factory.Browser());
        var (_, admin) = await factory.NewAdmin();
        await factory.SignInAs(old, home.Owner);
        Assert.Equal(HttpStatusCode.OK, await Get(old));

        foreach (var button in buttons) await Pressed(admin, home.Owner, button);
        foreach (var path in new[] { "/api/me", "/openapi/v1.json", $"/api/groups/{home.Group}/rooms" })
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(old, path));
        await factory.SignInAs(fresh, home.Owner);
        Assert.Equal(HttpStatusCode.OK, await Get(fresh));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(old));
    }

    [Fact]
    public async Task A_session_from_the_same_moment_has_ended_too()
    {
        // The database keeps a tenth of this, so the two times must be cut short in the same way.
        var second = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var clock = new FakeTimeProvider(second.AddTicks(1_234_567));
        await using var api = new KitchenFactory { Clock = clock };
        var (home, old, fresh) = (await api.NewHousehold(), api.Browser(), api.Browser());
        var (_, admin) = await api.NewAdmin();
        await api.SignInAs(old, home.Owner);
        Assert.Equal(HttpStatusCode.OK, await Get(old));
        await Pressed(admin, home.Owner, "deactivate");
        await Pressed(admin, home.Owner, "reactivate");
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(old));

        clock.Advance(TimeSpan.FromMicroseconds(1));
        await api.SignInAs(fresh, home.Owner);
        Assert.Equal(HttpStatusCode.OK, await Get(fresh));
    }

    [Theory]
    [InlineData("deactivate", "reactivate")]
    [InlineData("new-password")]
    public async Task Signing_in_while_sessions_are_ended_gives_one_that_has_ended(params string[] buttons)
    {
        await using var api = new KitchenFactory();
        var (home, browser) = (await api.NewHousehold(), api.Browser());
        var (_, admin) = await api.NewAdmin();
        api.Keycloak.Meanwhile = async () =>
        {
            foreach (var button in buttons) await Pressed(admin, home.Owner, button);
        };
        var back = await api.SignInAs(browser, home.Owner);
        Assert.Contains(back.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith($"{SignIn.Session}=", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(browser));
    }

    [Fact]
    public async Task A_deactivated_owners_group_can_be_handed_on()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var (editor, viewer, shutOut) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await factory.AddMember(home.Group, editor, GroupRole.Edit);
        await factory.AddMember(home.Group, viewer, GroupRole.View);
        await factory.AddMember(home.Group, shutOut, GroupRole.Edit);
        var (_, admin) = await factory.NewAdmin();
        await Pressed(admin, shutOut, "deactivate");
        Task<List<string>> Roles() => factory.Read<string>("""
            select role from members where group_id = $1 order by array_position(array[$2, $3, $4, $5]::uuid[], person_id)
            """, home.Group, home.Owner, editor, viewer, shutOut);

        Assert.Equal(HttpStatusCode.Conflict, (await HandOn(admin, home.Group, editor)).StatusCode);
        await Pressed(admin, home.Owner, "deactivate");
        foreach (var person in new[] { viewer, shutOut, home.Owner, other.Owner, Guid.NewGuid() })
            Assert.Equal(HttpStatusCode.Conflict, (await HandOn(admin, home.Group, person)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await HandOn(admin, Guid.NewGuid(), editor)).StatusCode);
        Assert.Equal(["owner", "edit", "view", "edit"], await Roles());

        Assert.Equal(HttpStatusCode.NoContent, (await HandOn(admin, home.Group, editor)).StatusCode);
        Assert.Equal(["edit", "owner", "view", "edit"], await Roles());
        // It has an active owner now.
        Assert.Equal(HttpStatusCode.Conflict, (await HandOn(admin, home.Group, editor)).StatusCode);
    }

    [Fact]
    public async Task Handing_on_a_group_looks_again_at_what_people_can_do()
    {
        var (home, editor) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, editor, GroupRole.Edit);
        var (_, admin) = await factory.NewAdmin();
        await factory.Deactivate(home.Owner);
        // The group is locked first, as when its owner changes who can do what.
        var asked = await factory.AskDuring($"select from groups where id = '{home.Group}' for no key update",
            () => HandOn(admin, home.Group, editor), next: $"update members set role = 'view' where person_id = '{editor}'");
        Assert.Equal(HttpStatusCode.Conflict, asked.StatusCode);
        Assert.Equal([home.Owner], await factory.Read<Guid>("select person_id from members where group_id = $1 and role = 'owner'", home.Group));
    }

    [Fact]
    public async Task The_group_list_says_nothing_about_what_is_in_them()
    {
        await using var database = await EmptyDatabase.Create();
        await using var api = new KitchenFactory { Settings = { ["ConnectionStrings:Kitchen"] = database.Connection } };
        var (_, admin) = await api.NewAdmin();
        await api.Run("insert into groups (id, name, created_at) values ($1, 'My kitchen', now() - interval '1 day')", Guid.NewGuid());
        var (home, editor, shutOut) = (await api.NewHousehold(), Guid.NewGuid(), Guid.NewGuid());
        await api.AddMember(home.Group, editor, GroupRole.Edit);
        await api.AddMember(home.Group, shutOut, GroupRole.Edit);
        await api.AddMember(home.Group, Guid.NewGuid(), GroupRole.View);
        await api.Deactivate(shutOut);
        foreach (var (name, size) in new[] { ("secret-plan.png", 300), ("b.png", 20) })
            (await home.Client.PutAsync($"notes/{name}?title=Secret&section=photos", new ByteArrayContent(new byte[size]), Stop)).EnsureSuccessStatusCode();

        var listed = await Everything(admin, "/api/admin/groups");
        // Nobody owns what was here before, until an admin signs in.
        Assert.True(JsonNode.DeepEquals(new JsonObject
        {
            ["id"] = (string)listed[0]["id"]!, ["name"] = "My kitchen", ["ownerDeactivated"] = false, ["people"] = 0, ["bytes"] = 0,
        }, listed[0]), listed[0].ToJsonString());
        var expected = new JsonObject
        {
            ["id"] = home.Group.ToString(), ["name"] = "Made-up family", ["owner"] = "Made-up person", ["ownerDeactivated"] = false, ["people"] = 4, ["bytes"] = 320,
        };
        Assert.Equal(2, listed.Count);
        Assert.True(JsonNode.DeepEquals(expected, listed[1]), listed[1].ToJsonString());

        await Pressed(admin, home.Owner, "deactivate");
        expected["ownerDeactivated"] = true;
        expected["editors"] = new JsonArray(new JsonObject { ["id"] = editor.ToString(), ["name"] = "Made-up person" });
        var after = (await Everything(admin, "/api/admin/groups"))[1];
        Assert.True(JsonNode.DeepEquals(expected, after), after.ToJsonString());

        await api.Run("update members set role = 'view' where person_id = $1", editor);
        Assert.Empty((await Everything(admin, "/api/admin/groups"))[1]["editors"]!.AsArray());
    }

    [Fact]
    public async Task People_and_groups_come_a_page_at_a_time()
    {
        await using var database = await EmptyDatabase.Create();
        await using var api = new KitchenFactory { Settings = { ["ConnectionStrings:Kitchen"] = database.Connection } };
        var (id, admin) = await api.NewAdmin();
        // All at one moment, so that the id has to settle the order.
        await api.Run("insert into people (id, name, email) select gen_random_uuid(), 'Made-up ' || n, n || '@example.test' from generate_series(1, 60) n");
        await api.Run("insert into groups (id, name) select gen_random_uuid(), 'Family ' || n from generate_series(1, 60) n");
        foreach (var (path, count) in new[] { ("people", 61), ("groups", 60) })
        {
            var rows = await Everything(admin, $"/api/admin/{path}");
            Assert.Equal((count, count), (rows.Count, rows.DistinctBy(row => (Guid)row["id"]!).Count()));
        }

        var first = (await Everything(admin, "/api/admin/people"))[0];
        Assert.Equal(["deactivated", "email", "groups", "id", "keycloakPending", "lastSeenAt", "name"], Names(first));
        Assert.Equal((id, "Made-up person", $"{id:n}@example.test", 0),
            ((Guid)first["id"]!, (string)first["name"]!, (string)first["email"]!, (int)first["groups"]!));
        Assert.InRange((DateTime)first["lastSeenAt"]!, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
    }

    [Fact]
    public async Task A_new_password_is_long_and_shown_once()
    {
        var home = await factory.NewHousehold();
        var script = KitchenFactory.Inside(home.Group, await factory.WithKey(home.Owner, home.Group, GroupRole.View));
        var (_, admin) = await factory.NewAdmin();
        var response = await Press(admin, home.Owner, "new-password");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var answer = (await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!;
        Assert.Equal(["password"], Names(answer));
        var password = (string)answer["password"]!;
        Assert.Matches("^([A-HJ-NP-Za-km-z2-9]{5}-){3}[A-HJ-NP-Za-km-z2-9]{5}$", password);
        Assert.Equal(password, factory.KeycloakAdmin.Passwords[home.Owner]);
        Assert.NotEqual(password, (string)(await Pressed(admin, home.Owner, "new-password"))["password"]!);

        Assert.DoesNotContain(factory.Logged, line => line.Contains(password));
        Assert.DoesNotContain(password, Assert.Single(await factory.Read<string>("select people::text from people where id = $1", home.Owner)));
        // Scripts don't use the password.
        Assert.Equal(HttpStatusCode.OK, await Get(script, "rooms"));
    }

    [Fact]
    public async Task Without_Keycloak_there_is_no_new_password_and_nobody_is_signed_out()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        factory.KeycloakAdmin.GoAway();
        var response = await Press(admin, home.Owner, "new-password");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("Keycloak didn't confirm the new password. The old one may have stopped working, so try again in a minute.",
            (string)(await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!["detail"]!);
        Assert.Equal(HttpStatusCode.OK, await Get(home.Client));
    }

    [Fact]
    public async Task Some_people_cannot_be_given_a_new_password()
    {
        var home = await factory.NewHousehold();
        var (me, admin) = await factory.NewAdmin();
        Assert.Equal(HttpStatusCode.Conflict, (await Press(admin, me, "new-password")).StatusCode);
        await Pressed(admin, home.Owner, "deactivate");
        Assert.Equal(HttpStatusCode.Conflict, (await Press(admin, home.Owner, "new-password")).StatusCode);
        Assert.Empty(factory.KeycloakAdmin.AskedAbout(me));
        Assert.DoesNotContain("password", factory.KeycloakAdmin.AskedAbout(home.Owner));
    }

    [Fact]
    public async Task Someone_deactivated_while_getting_a_new_password_is_not_given_it()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        factory.KeycloakAdmin.Before = (_, person) => factory.Deactivate(person);
        Assert.Equal(HttpStatusCode.Conflict, (await Press(admin, home.Owner, "new-password")).StatusCode);
    }
}
