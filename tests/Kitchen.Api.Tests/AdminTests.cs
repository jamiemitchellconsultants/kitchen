using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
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
        (HttpMethod, string)[] paths =
        [
            (HttpMethod.Get, "people"), (HttpMethod.Post, $"people/{other.Owner}/deactivate"), (HttpMethod.Post, $"people/{other.Owner}/reactivate"),
            (HttpMethod.Post, $"people/{other.Owner}/new-password"), (HttpMethod.Delete, $"people/{other.Owner}"),
            (HttpMethod.Get, "groups"), (HttpMethod.Put, $"groups/{other.Group}/owner"),
        ];
        var agent = factory.Agent(admin, "kitchen:all");
        foreach (var (method, path) in paths)
        {
            async Task<HttpStatusCode> Ask(HttpClient asking) => (await asking.SendAsync(new(method, $"/api/admin/{path}"), Stop)).StatusCode;
            foreach (var outsider in new[] { home.Client, factory.As(Guid.NewGuid()), agent }) Assert.Equal(HttpStatusCode.NotFound, await Ask(outsider));
            Assert.Equal(HttpStatusCode.Unauthorized, await Ask(factory.Nobody()));
            // Nothing is sent, which only a path that is there can mind. So is someone who isn't deactivated.
            Assert.Equal(method == HttpMethod.Put ? HttpStatusCode.BadRequest : method == HttpMethod.Delete ? HttpStatusCode.Conflict : HttpStatusCode.OK,
                await Ask(client));
        }
    }

    [Fact]
    public async Task Deactivating_stops_the_next_request_and_their_links()
    {
        var (home, person) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, person, GroupRole.Edit);
        var (_, admin) = await factory.NewAdmin();
        var theirs = KitchenFactory.Inside(home.Group, factory.As(person));
        var link = await Made(theirs, "invitations", new() { ["role"] = "view" });
        foreach (var client in new[] { theirs, home.Client }) Assert.Equal(HttpStatusCode.OK, await Get(client, "rooms"));

        var row = await Pressed(admin, person, "deactivate");
        Is(row, deactivated: true, pending: false);
        Assert.Equal((person, 1), ((Guid)row["id"]!, (int)row["groups"]!));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(theirs, "rooms"));
        Assert.Equal(HttpStatusCode.OK, await Get(home.Client, "rooms"));
        Assert.Equal(["disable"], factory.KeycloakAdmin.AskedAbout(person));

        // Their links don't come back with them.
        Is(await Pressed(admin, person, "reactivate"), deactivated: false, pending: false);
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
        Is(await Pressed(admin, home.Owner, "reactivate"), deactivated: false, pending: false);
        Assert.Equal(["disable", "enable"], factory.KeycloakAdmin.AskedAbout(home.Owner));
        await factory.SignInAs(browser, home.Owner);
        Assert.Equal(HttpStatusCode.OK, await Get(browser, $"/api/groups/{home.Group}/rooms"));
    }

    [Fact]
    public async Task Without_Keycloak_nobody_is_reactivated()
    {
        var (home, browser) = (await factory.NewHousehold(), factory.Browser());
        var (_, admin) = await factory.NewAdmin();
        await Pressed(admin, home.Owner, "deactivate");
        factory.KeycloakAdmin.GoAway();
        var response = await Press(admin, home.Owner, "reactivate");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("Keycloak didn't confirm it, so this person is still deactivated. Try again in a minute.",
            (string)(await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!["detail"]!);
        await factory.SignInAs(browser, home.Owner);
        foreach (var client in new[] { home.Client, browser }) Assert.Equal(HttpStatusCode.Unauthorized, await Get(client));

        factory.KeycloakAdmin.ComeBack();
        Is(await Pressed(admin, home.Owner, "reactivate"), deactivated: false, pending: false);
    }

    [Fact]
    public async Task Reactivating_someone_active_changes_nothing_and_asks_nobody()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        Task<List<string>> Row() => factory.Read<string>("select people::text from people where id = $1", home.Owner);
        var before = await Row();
        Is(await Pressed(admin, home.Owner, "reactivate"), deactivated: false, pending: false);
        Assert.Equal(before, await Row());
        Assert.Empty(factory.KeycloakAdmin.AskedAbout(home.Owner));
        Assert.Equal(HttpStatusCode.OK, await Get(home.Client));
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("all but ending sessions")]
    public async Task Reactivating_ends_Keycloaks_sessions_before_it_lets_anyone_in(string answered)
    {
        // Kitchen's own client, and an account on the other side that a lost phone is still signed in to.
        var (enabled, signedIn, away) = (true, true, true);
        static bool IsLogout(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.EndsWith("/logout", StringComparison.Ordinal);
        var network = new KeycloakNetwork
        {
            Answer = request =>
            {
                if (away && (IsLogout(request) || answered == "nothing")) return new(HttpStatusCode.BadGateway);
                if (IsLogout(request)) signedIn = false;
                else enabled = request.Content!.ReadAsStringAsync(Stop).Result.Contains("true");
                return new(HttpStatusCode.NoContent);
            },
        };
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new KitchenFactory().Settings!).Build();
        using var keycloak = new Keycloak(settings, TimeProvider.System, network);
        await using var api = new KitchenFactory { OtherKeycloakAdmin = keycloak };
        var (home, (_, admin)) = (await api.NewHousehold(), await api.NewAdmin());
        Is(await Pressed(admin, home.Owner, "deactivate"), deactivated: true, pending: true);

        Assert.Equal(HttpStatusCode.BadGateway, (await Press(admin, home.Owner, "reactivate")).StatusCode);
        Assert.Equal((answered == "nothing", true), (enabled, signedIn));

        away = false;
        var order = new List<string>();
        var phone = api.Browser();
        network.Before = async request =>
        {
            order.Add(IsLogout(request) ? "end sessions" : "enable");
            Assert.True((await api.Read<bool>("select deactivated_at is not null from people where id = $1", home.Owner)).Single());
            await api.SignInAs(phone, home.Owner);
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(phone));
        };
        Is(await Pressed(admin, home.Owner, "reactivate"), deactivated: false, pending: false);
        Assert.Equal(["end sessions", "enable"], order);
        Assert.Equal((true, false), (enabled, signedIn));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(phone));
    }

    [Fact]
    public async Task A_sign_in_from_before_reactivating_ends_with_it()
    {
        // Keycloak gave out the tokens before it ended the sessions, and Kitchen looks at them only afterwards.
        await using var api = new KitchenFactory();
        var (home, browser) = (await api.NewHousehold(), api.Browser());
        var (_, admin) = await api.NewAdmin();
        await Pressed(admin, home.Owner, "deactivate");
        api.Keycloak.Meanwhile = () => Pressed(admin, home.Owner, "reactivate");
        await api.SignInAs(browser, home.Owner);
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(browser));

        api.Keycloak.Meanwhile = null;
        await api.SignInAs(browser, home.Owner);
        Assert.Equal(HttpStatusCode.OK, await Get(browser));
    }

    /// <summary>Makes Keycloak wait before it answers this. Gives when it has been asked, and what lets it answer.</summary>
    private (Task Asked, TaskCompletionSource Finish) Hold(string held)
    {
        var (asked, finish) = (new TaskCompletionSource(), new TaskCompletionSource());
        factory.KeycloakAdmin.Before = (what, _) =>
        {
            if (what != held) return Task.CompletedTask;
            asked.TrySetResult();
            return finish.Task;
        };
        return (asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Stop), finish);
    }

    /// <summary>Waits until this many calls about the person are waiting for their turn with Keycloak.</summary>
    private Task TurnIsAwaited(Guid person, int by) => KitchenFactory.Until(async () => (await factory.Read<long>("""
        select count(*) from pg_locks where locktype = 'advisory' and not granted
            and (classid::bigint << 32 | objid::bigint) = hashtextextended($1, 0)
        """, person.ToString())).Single() == by);

    [Fact]
    public async Task Deactivating_while_Keycloak_is_asked_to_reactivate_wins()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        await Pressed(admin, home.Owner, "deactivate");
        var (asked, finish) = Hold("enable");
        var first = Pressed(admin, home.Owner, "reactivate");
        await asked;
        // One that hasn't had its turn yet was pressed before too.
        var second = Pressed(admin, home.Owner, "reactivate");
        await TurnIsAwaited(home.Owner, by: 1);
        var deactivating = Pressed(admin, home.Owner, "deactivate");
        await TurnIsAwaited(home.Owner, by: 2);
        finish.SetResult();

        Is(await deactivating, deactivated: true, pending: false);
        foreach (var reactivating in new[] { first, second }) Assert.True((bool)(await reactivating)["deactivated"]!);
        Assert.Equal(["disable", "enable", "disable"], factory.KeycloakAdmin.AskedAbout(home.Owner));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(home.Client));
    }

    [Fact]
    public async Task Reactivating_while_Keycloak_is_asked_to_deactivate_comes_after()
    {
        var home = await factory.NewHousehold();
        var (by, admin) = await factory.NewAdmin();
        var (asked, finish) = Hold("disable");
        var deactivating = Pressed(admin, home.Owner, "deactivate");
        await asked;
        var reactivating = Pressed(admin, home.Owner, "reactivate");
        await TurnIsAwaited(home.Owner, by: 1);
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(home.Client));
        finish.SetResult();

        await deactivating;
        Is(await reactivating, deactivated: false, pending: false);
        Assert.Equal(["disable", "enable"], factory.KeycloakAdmin.AskedAbout(home.Owner));

        // If reactivating has its turn first, there is nothing left to shut.
        var accounts = factory.Services.GetRequiredService<AccountStore>();
        Assert.True(await accounts.Deactivate(home.Owner, by));
        await accounts.Reactivate(home.Owner, () => Task.CompletedTask);
        await accounts.ShutAccount(home.Owner, () => throw new InvalidOperationException("Shut someone active."));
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
    public async Task A_request_already_running_cannot_undo_its_own_deactivation()
    {
        var (id, admin) = await factory.NewAdmin();
        Is(await Pressed(admin, id, "reactivate"), deactivated: false, pending: false);

        // Their request has been let in, and they are deactivated before it does anything.
        await factory.Deactivate(id);
        await using var scope = factory.Services.CreateAsyncScope();
        var answer = new MemoryStream();
        var http = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new(new ClaimsIdentity([new(Claims.Sub, id.ToString()), new(Claims.Admin, "true")], "test")),
            Request = { Method = "POST", RouteValues = { ["id"] = id.ToString() } },
            Response = { Body = answer },
        };
        var button = factory.Endpoints.Single(endpoint => endpoint.RoutePattern.RawText!.EndsWith("/people/{id:guid}/reactivate", StringComparison.Ordinal));
        await button.RequestDelegate!(http);

        Assert.Equal(200, http.Response.StatusCode);
        Assert.True((bool)JsonNode.Parse(answer.ToArray())!["deactivated"]!);
        Assert.True((await factory.Read<bool>("select deactivated_at is not null from people where id = $1", id)).Single());
        Assert.Empty(factory.KeycloakAdmin.AskedAbout(id));
    }

    [Fact]
    public async Task Two_admins_cannot_deactivate_each_other()
    {
        var ((first, admin), (second, _)) = (await factory.NewAdmin(), await factory.NewAdmin());
        var asked = await factory.AskDuring($"update people set deactivated_at = now() where id = '{first}'", () => Press(admin, second, "deactivate"));
        Assert.Equal(HttpStatusCode.Unauthorized, asked.StatusCode);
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

    private static Task<HttpResponseMessage> Delete(HttpClient admin, Guid person) => admin.DeleteAsync($"/api/admin/people/{person}", Stop);

    private static async Task Refused(HttpStatusCode status, string why, Task<HttpResponseMessage> asked)
    {
        var response = await asked;
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(why, (string?)(await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!["detail"]);
    }

    /// <summary>What is kept about someone, as the database has it, and which groups they are in.</summary>
    private Task<List<string>> Kept(Guid person) => factory.Read<string>("""
        select people::text from people where id = $1 union all select members::text from members where person_id = $1 order by 1
        """, person);

    /// <summary>The tables that have this anywhere in a row, whatever the column. Only the notes' files aren't looked in.</summary>
    private async Task<List<string>> TablesWith(string text)
    {
        var found = new List<string>();
        var tables = await factory.Read<string[]>("""
            select array[table_name::text, string_agg(quote_ident(column_name), ', ')] from information_schema.columns
            where table_schema = current_schema() and data_type <> 'bytea' group by table_name order by table_name
            """);
        foreach (var table in tables)
            if ((await factory.Read<bool>($"select exists (select from {table[0]} where strpos(lower(concat_ws(' ', {table[1]})), lower($1)) > 0)", text)).Single())
                found.Add(table[0]);
        return found;
    }

    /// <summary>Someone with a name of their own who was invited, by a link labelled with it, and can edit the group.</summary>
    private async Task<(Guid Id, string Name, string Email, HttpClient Browser)> Invited(Household home)
    {
        var (id, browser) = (Guid.NewGuid(), factory.Browser());
        var (name, email) = ($"Jo_Smith% {id:n}", $"jo-{id:n}@post.example.test");
        var link = await Made(home.Client, "invitations", new() { ["role"] = "edit", ["label"] = $"{name}, {email}" });
        await factory.SignInAs(browser, id, name, email);
        (await browser.PostAsJsonAsync("/api/invitations/accept", new JsonObject { ["token"] = (string)link["token"]! }, Stop)).EnsureSuccessStatusCode();
        return (id, name, email, browser);
    }

    [Fact]
    public async Task Deleting_someone_leaves_no_name_or_address()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var (_, admin) = await factory.NewAdmin();
        var (jo, name, email, _) = await Invited(home);
        var theirs = KitchenFactory.Inside(home.Group, factory.As(jo));
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'view')", other.Group, jo);
        var (waiting, used) = (await Made(theirs, "invitations", new() { ["role"] = "view" }), await Made(theirs, "invitations", new() { ["role"] = "view" }));
        var friend = factory.As(Guid.NewGuid());
        (await friend.PostAsJsonAsync("/api/invitations/accept", new JsonObject { ["token"] = (string)used["token"]! }, Stop)).EnsureSuccessStatusCode();
        // Links that were meant for them and that they didn't use. The cancelled one is from before labels were emptied.
        async Task<Guid> Labelled(string label) =>
            (Guid)(await Made(home.Client, "invitations", new() { ["role"] = "view", ["label"] = label }))["id"]!;
        var (expired, cancelled) = (await Labelled(name), await Labelled($"For {email.ToUpperInvariant()}"));
        await factory.Run("update invitations set expires_at = now() - interval '1 minute' where id = $1", expired);
        await factory.Run("update invitations set cancelled_at = now() where id = $1", cancelled);
        foreach (var label in new[] { $"{name.ToUpperInvariant()} (again)", email }) await Labelled(label);
        // Only a pattern would find the name or address in these.
        string[] others = [name.Replace('_', 'x').Replace("%", "yy"), email.Replace('.', 'x')];
        foreach (var label in others) await Labelled(label);
        Assert.Equal(["invitations", "people"], await TablesWith(name));
        Assert.Equal(["invitations", "people"], await TablesWith(email));

        await Pressed(admin, jo, "deactivate");
        Assert.Equal(HttpStatusCode.NoContent, (await Delete(admin, jo)).StatusCode);
        Assert.Equal(["exists", "disable", "delete"], factory.KeycloakAdmin.AskedAbout(jo));
        Assert.Empty(await TablesWith(name));
        Assert.Empty(await TablesWith(email));
        Assert.Equal([true], await factory.Read<bool>(
            "select deleted_at is not null and deactivated_at is not null and sessions_from is not null and not keycloak_pending from people where id = $1", jo));
        // When they were last here is gone too.
        Assert.Equal([true], await factory.Read<bool>("select last_seen_at = deleted_at from people where id = $1", jo));
        // The links that are still open work on, and the others' labels are untouched.
        var open = await Everything(home.Client, "invitations");
        Assert.Equal(["", "", .. others.Order()], open.Select(link => (string)link["label"]!).Order());

        // They are in no list, and nobody is without a name in one.
        Assert.DoesNotContain(await Everything(admin, "/api/admin/people"), row => (Guid)row["id"]! == jo || (string)row["name"]! == "");
        foreach (var household in new[] { home, other })
        {
            Assert.DoesNotContain(await Everything(household.Client, "members"), row => (Guid)row["id"]! == jo || (string)row["name"]! == "");
            var group = Assert.Single(await Everything(admin, "/api/admin/groups"), row => (Guid)row["id"]! == household.Group);
            Assert.Equal((household == home ? 2 : 1, "Made-up person"), ((int)group["people"]!, (string)group["owner"]!));
        }
        foreach (var (link, state) in new[] { (waiting, "cancelled"), (used, "used") })
        {
            var looked = await factory.Nobody().PostAsJsonAsync("/api/invitations/look", new JsonObject { ["token"] = (string)link["token"]! }, Stop);
            Assert.Equal($$"""{"state":"{{state}}"}""", await looked.Content.ReadAsStringAsync(Stop));
        }
        Assert.DoesNotContain(factory.Logged, line => line.Contains(name) || line.Contains(email));
    }

    [Fact]
    public async Task What_they_made_stays_with_the_group()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        var (jo, _, _, _) = await Invited(home);
        var things = await AccessTests.Furnish(home with { Client = KitchenFactory.Inside(home.Group, factory.As(jo)) }, jo);
        string[] paths = ["rooms", $"rooms/{things.Room}/options", "products", "notes", $"notes/{things.Note}"];
        async Task<string[]> Everything() => await Task.WhenAll(paths.Select(path => home.Client.GetStringAsync(path, Stop)));
        var before = await Everything();

        await Pressed(admin, jo, "deactivate");
        Assert.Equal(HttpStatusCode.NoContent, (await Delete(admin, jo)).StatusCode);
        Assert.Equal(before, await Everything());
    }

    [Fact]
    public async Task Only_someone_deactivated_who_owns_nothing_can_be_deleted()
    {
        var (home, editor) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, editor, GroupRole.Edit);
        var (me, admin) = await factory.NewAdmin();
        foreach (var person in new[] { home.Owner, me }) await Refused(HttpStatusCode.Conflict, "Deactivate them first.", Delete(admin, person));
        await Pressed(admin, home.Owner, "deactivate");
        var before = await Kept(home.Owner);
        await Refused(HttpStatusCode.Conflict, "They own a group. Hand it to someone else first.", Delete(admin, home.Owner));
        Assert.Equal(before, await Kept(home.Owner));
        Assert.DoesNotContain("delete", factory.KeycloakAdmin.AskedAbout(home.Owner));
        Assert.Empty(factory.KeycloakAdmin.AskedAbout(me));

        Assert.Equal(HttpStatusCode.NoContent, (await HandOn(admin, home.Group, editor)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Delete(admin, home.Owner)).StatusCode);
        Assert.Single(await Kept(home.Owner));
        foreach (var gone in new[] { home.Owner, Guid.NewGuid() }) Assert.Equal(HttpStatusCode.NotFound, (await Delete(admin, gone)).StatusCode);
        Assert.Equal(["disable", "delete"], factory.KeycloakAdmin.AskedAbout(home.Owner));
    }

    [Fact]
    public async Task Someone_being_handed_a_group_is_not_deleted()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        var (jo, _, _, _) = await Invited(home);
        await Pressed(admin, jo, "deactivate");
        var before = await factory.Read<string>("select people::text from people where id = $1", jo);
        // The hand-over looked before they were deactivated, and is saved only after the deletion has looked.
        var refused = factory.AskDuring($"""
            select from groups where id = '{home.Group}' for no key update;
            update members set role = 'edit' where group_id = '{home.Group}' and role = 'owner';
            update members set role = 'owner' where group_id = '{home.Group}' and person_id = '{jo}';
            """, () => Delete(admin, jo));
        await Refused(HttpStatusCode.Conflict, "They own a group. Hand it to someone else first.", refused);
        Assert.Equal([jo], await factory.Read<Guid>("select person_id from members where group_id = $1 and role = 'owner'", home.Group));
        Assert.Equal(before, await factory.Read<string>("select people::text from people where id = $1", jo));
        Assert.DoesNotContain("delete", factory.KeycloakAdmin.AskedAbout(jo));
    }

    [Fact]
    public async Task If_Keycloak_does_not_answer_nothing_is_deleted()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        var (jo, _, _, _) = await Invited(home);
        await Pressed(admin, jo, "deactivate");
        var before = await Kept(jo);
        factory.KeycloakAdmin.GoAway();
        await Refused(HttpStatusCode.BadGateway, "Keycloak didn't confirm that the login is deleted, so nothing was changed here. Try again in a minute.",
            Delete(admin, jo));
        Assert.Equal(before, await Kept(jo));
        Assert.Equal(2, before.Count);

        factory.KeycloakAdmin.ComeBack();
        Assert.Equal(HttpStatusCode.NoContent, (await Delete(admin, jo)).StatusCode);
    }

    [Fact]
    public async Task Someone_whose_login_is_gone_already_can_be_deleted()
    {
        // As when Keycloak did it, and its answer was lost.
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new KitchenFactory().Settings!).Build();
        using var keycloak = new Keycloak(settings, TimeProvider.System, new KeycloakNetwork { Answer = _ => new(HttpStatusCode.NotFound) });
        await using var api = new KitchenFactory { OtherKeycloakAdmin = keycloak };
        var (home, jo, (_, admin)) = (await api.NewHousehold(), Guid.NewGuid(), await api.NewAdmin());
        await api.AddMember(home.Group, jo, GroupRole.Edit);
        await Pressed(admin, jo, "deactivate");
        Assert.Equal(HttpStatusCode.NoContent, (await Delete(admin, jo)).StatusCode);
        Assert.Equal([""], await api.Read<string>("select name || email from people where id = $1", jo));
    }

    [Fact]
    public async Task Someone_deleted_stays_shut_out()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        var (jo, name, email, browser) = await Invited(home);
        HttpClient[] theirs = [browser, factory.As(jo), factory.Agent(jo, "kitchen:all"), factory.Agent(jo, "kitchen:rooms")];
        foreach (var client in theirs) Assert.Equal(HttpStatusCode.OK, await Get(client));
        await Pressed(admin, jo, "deactivate");
        Assert.Equal(HttpStatusCode.NoContent, (await Delete(admin, jo)).StatusCode);

        var before = await Kept(jo);
        foreach (var client in theirs)
            foreach (var path in new[] { "/api/me", $"/api/groups/{home.Group}/rooms" }) Assert.Equal(HttpStatusCode.Unauthorized, await Get(client, path));
        foreach (var button in new[] { "deactivate", "reactivate", "new-password" })
            Assert.Equal(HttpStatusCode.NotFound, (await Press(admin, jo, button)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await HandOn(admin, Guid.NewGuid(), jo)).StatusCode);
        // Keycloak's own sessions are gone with the account. This is if it lets them in all the same.
        var link = await Made(home.Client, "invitations", new() { ["role"] = "edit" });
        foreach (var roles in new string[][] { [], [SignIn.AdminRole] }) await factory.SignInAs(factory.Browser(), jo, name, email, roles);
        var accepted = await factory.Agent(jo, "kitchen:all").PostAsJsonAsync("/api/invitations/accept", new JsonObject { ["token"] = (string)link["token"]! }, Stop);
        Assert.Equal(HttpStatusCode.Unauthorized, accepted.StatusCode);
        Assert.Equal(before, await Kept(jo));
        Assert.Equal(["exists", "disable", "delete"], factory.KeycloakAdmin.AskedAbout(jo));
    }

    [Fact]
    public async Task Reactivating_while_Keycloak_is_asked_to_delete_finds_nobody()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        var (jo, _, _, _) = await Invited(home);
        await Pressed(admin, jo, "deactivate");
        var (asked, finish) = Hold("delete");
        var deleting = Delete(admin, jo);
        await asked;
        var reactivating = Press(admin, jo, "reactivate");
        await TurnIsAwaited(jo, by: 1);
        finish.SetResult();
        Assert.Equal(HttpStatusCode.NoContent, (await deleting).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reactivating).StatusCode);
        Assert.DoesNotContain("enable", factory.KeycloakAdmin.AskedAbout(jo));
    }

    [Fact]
    public async Task Someone_reactivated_just_before_is_not_deleted()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        var (jo, name, _, _) = await Invited(home);
        await Pressed(admin, jo, "deactivate");
        var (asked, finish) = Hold("enable");
        var reactivating = Pressed(admin, jo, "reactivate");
        await asked;
        var deleting = Delete(admin, jo);
        await TurnIsAwaited(jo, by: 1);
        finish.SetResult();
        Is(await reactivating, deactivated: false, pending: false);
        await Refused(HttpStatusCode.Conflict, "Deactivate them first.", deleting);
        Assert.Contains(await Kept(jo), row => row.Contains(name));
        Assert.DoesNotContain("delete", factory.KeycloakAdmin.AskedAbout(jo));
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
