using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Time.Testing;

namespace Kitchen.Api.Tests;

/// <summary>Makes access keys, and uses them as a script would.</summary>
public class KeyTests(KitchenFactory factory) : IClassFixture<KitchenFactory>
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    private static JsonNode Design() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", "options.json")))![0]!;

    private static async Task<JsonObject> Created(Task<HttpResponseMessage> asked)
    {
        var response = await asked;
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!;
    }

    private static Task<HttpResponseMessage> AskFor(HttpClient client, string role, string name = "Script") =>
        client.PostAsJsonAsync("keys", new JsonObject { ["name"] = name, ["role"] = role }, Stop);

    private static async Task<string> Key(HttpClient client, string role) => (string)(await Created(AskFor(client, role)))["key"]!;

    private static async Task<List<JsonNode>> Listed(HttpClient client) =>
        [.. (await client.GetFromJsonAsync<JsonObject>("keys", Stop))!["items"]!.AsArray().Select(key => key!)];

    /// <summary>Where a design of the group's can be read and changed.</summary>
    private static async Task<string> Option(Household home)
    {
        var room = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "samples", "room.json"), Stop))!;
        var id = (await Created(home.Client.PostAsJsonAsync("rooms", room, Stop)))["id"];
        return $"options/{(await Created(home.Client.PostAsJsonAsync($"rooms/{id}/options", Design(), Stop)))["id"]}";
    }

    private static async Task<HttpStatusCode> Read(HttpClient client, string path) => (await client.GetAsync(path, Stop)).StatusCode;

    private static async Task<HttpStatusCode> Change(HttpClient client, string option) =>
        (await client.PutAsJsonAsync(option, Design(), Stop)).StatusCode;

    private async Task<(Guid Id, HttpClient Client)> Join(Guid group, GroupRole role)
    {
        var person = Guid.NewGuid();
        await factory.AddMember(group, person, role);
        return (person, KitchenFactory.Inside(group, factory.As(person)));
    }

    [Fact]
    public async Task A_key_reads_and_changes_its_own_group_only()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        // Whoever makes the key can edit the other group too, and the key still can't.
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'edit')", other.Group, home.Owner);
        var (option, theirs) = (await Option(home), await Option(other));
        var key = await Key(home.Client, "edit");
        var script = KitchenFactory.Inside(home.Group, factory.Script(key));
        Assert.Equal(HttpStatusCode.OK, await Read(script, option));
        Assert.Equal(HttpStatusCode.OK, await Change(script, option));
        Assert.Equal(HttpStatusCode.NotFound, await Read(script, theirs));

        var elsewhere = KitchenFactory.Inside(other.Group, factory.Script(key));
        Assert.Equal(HttpStatusCode.NotFound, await Read(elsewhere, theirs));
        Assert.Equal(HttpStatusCode.NotFound, await Change(elsewhere, theirs));
    }

    [Fact]
    public async Task A_view_key_changes_nothing()
    {
        var home = await factory.NewHousehold();
        var option = await Option(home);
        var script = KitchenFactory.Inside(home.Group, factory.Script(await Key(home.Client, "view")));
        Assert.Equal(HttpStatusCode.OK, await Read(script, option));
        Assert.Equal(HttpStatusCode.Forbidden, await Change(script, option));
    }

    [Fact]
    public async Task A_key_never_does_more_than_its_maker()
    {
        var home = await factory.NewHousehold();
        var option = await Option(home);
        var (maker, client) = await Join(home.Group, GroupRole.Edit);
        var script = KitchenFactory.Inside(home.Group, factory.Script(await Key(client, "edit")));
        Assert.Equal(HttpStatusCode.OK, await Change(script, option));

        (await home.Client.PutAsJsonAsync($"members/{maker}", new JsonObject { ["role"] = "view" }, Stop)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, await Change(script, option));
        Assert.Equal(HttpStatusCode.OK, await Read(script, option));

        // Kitchen deletes the keys of someone it removes. This shows what would happen to one that was left.
        await factory.Run("delete from members where person_id = $1", maker);
        Assert.Equal(HttpStatusCode.NotFound, await Read(script, option));

        string[] outsideGroups = ["/openapi/v1.json", "/api/me", "/no-such-path"];
        Assert.Equal(HttpStatusCode.OK, await Read(script, outsideGroups[0]));
        await factory.Deactivate(maker);
        foreach (var path in outsideGroups.Append(option)) Assert.Equal(HttpStatusCode.Unauthorized, await Read(script, path));
    }

    [Fact]
    public async Task A_key_cannot_manage_people_invitations_or_keys()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var (ours, theirs) = (factory.Script(await Key(home.Client, "edit")), factory.Script(await Key(other.Client, "edit")));
        var paths = factory.Endpoints.Where(endpoint => endpoint.Metadata.GetMetadata<PeopleOnlyPath>() is not null).ToList();
        Assert.Contains(paths, endpoint => endpoint.RoutePattern.RawText!.Contains("/keys"));
        foreach (var endpoint in paths)
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods)
            {
                var route = "/" + endpoint.RoutePattern.RawText!.Trim('/');
                var path = Regex.Replace(route.Replace("{group:guid}", $"{home.Group}"), @"\{[^}]+\}", Guid.NewGuid().ToString());
                async Task Gives(HttpStatusCode expected, HttpClient script)
                {
                    var response = await script.SendAsync(new(new(method), path), Stop);
                    Assert.True(response.StatusCode == expected, $"{method} {route} gave {response.StatusCode}.");
                }
                await Gives(HttpStatusCode.Forbidden, ours);
                // A key for another group isn't told that this one is here.
                await Gives(route.Contains("{group:guid}") ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden, theirs);
            }
    }

    [Fact]
    public async Task Keys_end_after_a_year_or_when_deleted()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var api = new KitchenFactory { Clock = clock };
        var home = await api.NewHousehold();
        var (kept, deleted) = (await Created(AskFor(home.Client, "view")), await Created(AskFor(home.Client, "view")));
        Assert.Equal(clock.GetUtcNow().AddDays(365).UtcDateTime, (DateTime)kept["expiresAt"]!, TimeSpan.FromMilliseconds(1));
        HttpClient Script(JsonObject made) => KitchenFactory.Inside(home.Group, api.Script((string)made["key"]!));

        Assert.Equal(HttpStatusCode.OK, await Read(Script(deleted), "rooms"));
        Assert.Equal(HttpStatusCode.NoContent, (await home.Client.DeleteAsync($"keys/{deleted["id"]}", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await Read(Script(deleted), "rooms"));

        clock.Advance(TimeSpan.FromDays(365) - TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, await Read(Script(kept), "rooms"));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Unauthorized, await Read(Script(kept), "rooms"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Read(Script(kept), "/openapi/v1.json"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://elsewhere.example.test")]
    public async Task A_key_needs_no_origin(string? origin)
    {
        var home = await factory.NewHousehold();
        var option = await Option(home);
        var script = KitchenFactory.Inside(home.Group, factory.Script(await Key(home.Client, "edit")));
        if (origin is not null) script.DefaultRequestHeaders.Add("Origin", origin);
        Assert.Equal(HttpStatusCode.OK, await Change(script, option));
    }

    [Fact]
    public async Task Viewers_cannot_make_keys()
    {
        var home = await factory.NewHousehold();
        var (_, viewer) = await Join(home.Group, GroupRole.View);
        foreach (var role in new[] { "view", "edit" })
            Assert.Equal(HttpStatusCode.Forbidden, (await AskFor(viewer, role)).StatusCode);
        Assert.Empty(await Listed(viewer));
        Assert.Empty(await Listed(home.Client));
    }

    [Theory]
    [InlineData("Script", "owner")]
    [InlineData("Script", "view, edit")]
    [InlineData("", "view")]
    [InlineData("  ", "view")]
    [InlineData("Two\nlines", "view")]
    [InlineData("101", "view")]
    public async Task A_key_needs_a_name_and_is_to_view_or_edit(string name, string role)
    {
        var home = await factory.NewHousehold();
        if (name == "101") name = new('x', 101);
        Assert.Equal(HttpStatusCode.BadRequest, (await AskFor(home.Client, role, name)).StatusCode);
        Assert.Empty(await Listed(home.Client));
    }

    [Fact]
    public async Task A_request_with_a_key_is_the_keys_even_with_a_session()
    {
        var home = await factory.NewHousehold();
        var (option, key) = (await Option(home), await Key(home.Client, "view"));
        async Task<HttpStatusCode> With(string authorization)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, option) { Content = JsonContent.Create(Design()) };
            Assert.True(request.Headers.TryAddWithoutValidation("Authorization", authorization));
            return (await home.Client.SendAsync(request, Stop)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await With($"Bearer {key}"));
        Assert.Equal(HttpStatusCode.Forbidden, await With($"bearer  {key} "));
        foreach (var bad in new[] { "kitchen_", "kitchen_nothing", $"{key}x", $"kitchen_{key}", $"{key}, {key}", "kitchen_\u00e9" })
            Assert.Equal(HttpStatusCode.Unauthorized, await With($"Bearer {bad}"));
        // What isn't a key doesn't take the session away.
        Assert.Equal(HttpStatusCode.OK, await With("Basic bm9ib2R5"));
        Assert.Equal(HttpStatusCode.OK, await With("Bearer something-else"));
    }

    [Fact]
    public async Task People_see_and_delete_their_own_keys_and_the_owner_all_of_them()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var (_, a) = await Join(home.Group, GroupRole.Edit);
        var (_, b) = await Join(home.Group, GroupRole.Edit);
        var (owners, first, second) = (await Created(AskFor(home.Client, "edit", "Layouts")),
            await Created(AskFor(a, "view", " Notes ")), await Created(AskFor(b, "edit", "Agent")));
        Assert.Equal(["expiresAt", "id", "key", "name", "role"], first.Select(field => field.Key).Order());

        var listed = Assert.Single(await Listed(a));
        var expected = first.DeepClone().AsObject();
        expected.Remove("key");
        expected["madeBy"] = "Made-up person";
        Assert.Equal("Notes", (string)expected["name"]!);
        Assert.True(JsonNode.DeepEquals(expected, listed), listed.ToJsonString());
        Assert.Equal(["Agent", "Notes", "Layouts"], (await Listed(home.Client)).Select(key => (string)key["name"]!));

        async Task<HttpStatusCode> Delete(HttpClient client, JsonObject key) => (await client.DeleteAsync($"keys/{key["id"]}", Stop)).StatusCode;
        foreach (var key in new[] { second, owners }) Assert.Equal(HttpStatusCode.NotFound, await Delete(a, key));
        Assert.Equal(HttpStatusCode.NotFound, await Delete(other.Client, first));
        Assert.Equal(3, (await Listed(home.Client)).Count);

        Assert.Equal(HttpStatusCode.NoContent, await Delete(a, first));
        Assert.Equal(HttpStatusCode.NotFound, await Delete(a, first));
        Assert.Equal(HttpStatusCode.NoContent, await Delete(home.Client, second));
        Assert.Equal("Layouts", (string)Assert.Single(await Listed(home.Client))["name"]!);
    }

    [Fact]
    public async Task Someone_lowered_to_view_can_still_see_and_delete_their_keys()
    {
        var home = await factory.NewHousehold();
        var (maker, client) = await Join(home.Group, GroupRole.Edit);
        var (theirs, owners) = (await Created(AskFor(client, "view")), await Created(AskFor(home.Client, "view")));
        (await home.Client.PutAsJsonAsync($"members/{maker}", new JsonObject { ["role"] = "view" }, Stop)).EnsureSuccessStatusCode();

        Assert.Equal((Guid)theirs["id"]!, (Guid)Assert.Single(await Listed(client))["id"]!);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"keys/{owners["id"]}", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"keys/{theirs["id"]}", Stop)).StatusCode);
        Assert.Equal((Guid)owners["id"]!, (Guid)Assert.Single(await Listed(home.Client))["id"]!);
        Assert.Equal(HttpStatusCode.Unauthorized, await Read(factory.Script((string)theirs["key"]!), "/openapi/v1.json"));
    }

    [Fact]
    public async Task Keys_come_newest_first_a_page_at_a_time()
    {
        var home = await factory.NewHousehold();
        // All at one moment, so that the id has to settle the order.
        await factory.Run("""
            insert into access_keys (id, group_id, person_id, name, role, key_hash, expires_at)
            select gen_random_uuid(), $1, $2, 'Script', 'view', sha256(($1::text || n)::bytea), now() from generate_series(1, 60) n
            """, home.Group, home.Owner);
        var first = (await home.Client.GetFromJsonAsync<JsonObject>("keys", Stop))!;
        var second = (await home.Client.GetFromJsonAsync<JsonObject>($"keys?after={first["next"]}", Stop))!;
        Assert.Null(second["next"]);
        var ids = new[] { first, second }.SelectMany(page => page["items"]!.AsArray()).Select(key => (Guid)key!["id"]!).ToList();
        Assert.Equal((60, 60), (ids.Count, ids.Distinct().Count()));
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("left")]
    public async Task Leaving_a_group_deletes_its_keys(string how)
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var (maker, client) = await Join(home.Group, GroupRole.Edit);
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'edit')", other.Group, maker);
        var inOther = KitchenFactory.Inside(other.Group, factory.As(maker));
        var (gone, elsewhere, owners) = (await Key(client, "edit"), await Key(inOther, "edit"), await Key(home.Client, "edit"));

        var by = how == "removed" ? home.Client : client;
        Assert.Equal(HttpStatusCode.NoContent, (await by.DeleteAsync($"members/{maker}", Stop)).StatusCode);
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'edit')", home.Group, maker);

        Assert.Equal(HttpStatusCode.Unauthorized, await Read(KitchenFactory.Inside(home.Group, factory.Script(gone)), "rooms"));
        Assert.Equal(HttpStatusCode.OK, await Read(KitchenFactory.Inside(home.Group, factory.Script(owners)), "rooms"));
        Assert.Equal(HttpStatusCode.OK, await Read(KitchenFactory.Inside(other.Group, factory.Script(elsewhere)), "rooms"));
    }

    [Fact]
    public async Task Making_a_key_while_losing_the_right_to_makes_none()
    {
        var home = await factory.NewHousehold();
        var (maker, client) = await Join(home.Group, GroupRole.Edit);
        var asked = await factory.AskDuring($"update members set role = 'view' where person_id = '{maker}'", () => AskFor(client, "view"));
        Assert.Equal(HttpStatusCode.Forbidden, asked.StatusCode);
        Assert.Empty(await factory.Read<Guid>("select id from access_keys where person_id = $1", maker));
    }

    [Fact]
    public async Task The_database_never_holds_a_key()
    {
        var home = await factory.NewHousehold();
        var key = await Key(home.Client, "view");
        Assert.Matches("^kitchen_[A-Za-z0-9_-]{43}$", key);
        Assert.Equal(HttpStatusCode.OK, await Read(KitchenFactory.Inside(home.Group, factory.Script(key)), "rooms"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Read(factory.Script(key + "x"), "/api/me"));

        var token = key["kitchen_".Length..];
        var hash = Assert.Single(await factory.Read<byte[]>("select key_hash from access_keys where group_id = $1", home.Group));
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(token)), hash);
        Assert.DoesNotContain(token, Assert.Single(await factory.Read<string>("select access_keys::text from access_keys where group_id = $1", home.Group)));
        Assert.DoesNotContain(factory.Logged, line => line.Contains(token));
    }
}
