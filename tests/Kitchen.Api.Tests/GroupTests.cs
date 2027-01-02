using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kitchen.Api.Tests;

/// <summary>Manages a group and the people in it.</summary>
public class GroupTests(KitchenFactory factory) : IClassFixture<KitchenFactory>
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    private static async Task<HttpStatusCode> SetRole(HttpClient client, Guid person, string role) =>
        (await client.PutAsJsonAsync($"members/{person}", new JsonObject { ["role"] = role }, Stop)).StatusCode;

    private static async Task<HttpStatusCode> Remove(HttpClient client, Guid person) =>
        (await client.DeleteAsync($"members/{person}", Stop)).StatusCode;

    private static async Task<JsonObject> Get(HttpClient client, string path) =>
        (await client.GetFromJsonAsync<JsonObject>(path, Stop))!;

    private async Task<(Guid Id, HttpClient Client)> Join(Guid group, GroupRole role)
    {
        var person = Guid.NewGuid();
        await factory.AddMember(group, person, role);
        return (person, KitchenFactory.Inside(group, factory.As(person)));
    }

    private async Task<string?> RoleOf(Guid group, Guid person) =>
        (await factory.Read<string>("select role from members where group_id = $1 and person_id = $2", group, person)).SingleOrDefault();

    private Task<List<Guid>> Owners(Guid group) =>
        factory.Read<Guid>("select person_id from members where group_id = $1 and role = 'owner'", group);

    [Fact]
    public async Task Everyone_sees_the_group_and_its_owner_renames_it()
    {
        var home = await factory.NewHousehold();
        var (editor, edits) = await Join(home.Group, GroupRole.Edit);
        var (_, views) = await Join(home.Group, GroupRole.View);

        async Task Called(string name, string role, HttpClient client)
        {
            var group = await Get(client, "");
            Assert.True(JsonNode.DeepEquals(new JsonObject { ["id"] = home.Group.ToString(), ["name"] = name, ["role"] = role }, group), group.ToJsonString());
        }

        Task<HttpResponseMessage> Rename(HttpClient client, string name) => client.PutAsJsonAsync("", new JsonObject { ["name"] = name }, Stop);

        await Called("Made-up family", "view", views);
        Assert.Equal(HttpStatusCode.Forbidden, (await Rename(edits, "Theirs")).StatusCode);
        foreach (var bad in new[] { "", "  ", "Two\nlines", new string('x', 101) })
            Assert.Equal(HttpStatusCode.BadRequest, (await Rename(home.Client, bad)).StatusCode);
        await Called("Made-up family", "edit", edits);

        var renamed = await Rename(home.Client, " Smith family ");
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("Smith family", (string)(await renamed.Content.ReadFromJsonAsync<JsonObject>(Stop))!["name"]!);
        await Called("Smith family", "view", views);

        var members = (await Get(views, "members"))["items"]!.AsArray();
        Assert.Equal(["owner", "edit", "view"], members.Select(member => (string)member!["role"]!));
        Assert.True(JsonNode.DeepEquals(new JsonObject
        {
            ["id"] = editor.ToString(), ["name"] = "Made-up person", ["email"] = $"{editor:n}@example.test", ["role"] = "edit",
        }, members[1]));
    }

    [Fact]
    public async Task Renaming_looks_again_at_who_is_asking()
    {
        var home = await factory.NewHousehold();
        var (editor, _) = await Join(home.Group, GroupRole.Edit);
        var asked = await factory.AskDuring($"""
            select from groups where id = '{home.Group}' for no key update;
            update members set role = 'edit' where person_id = '{home.Owner}';
            update members set role = 'owner' where person_id = '{editor}';
            """, () => home.Client.PutAsJsonAsync("", new JsonObject { ["name"] = "Smith family" }, Stop));
        Assert.Equal(HttpStatusCode.Forbidden, asked.StatusCode);
        Assert.Equal("Made-up family", (string)(await Get(home.Client, ""))["name"]!);
    }

    [Fact]
    public async Task Only_the_owner_manages_people()
    {
        var home = await factory.NewHousehold();
        var (editor, edits) = await Join(home.Group, GroupRole.Edit);
        var (viewer, views) = await Join(home.Group, GroupRole.View);

        foreach (var client in new[] { edits, views })
        {
            Assert.Equal(HttpStatusCode.Forbidden, await SetRole(client, viewer, "edit"));
            Assert.Equal(HttpStatusCode.Forbidden, await SetRole(client, editor, "owner"));
            Assert.Equal(HttpStatusCode.Forbidden, await Remove(client, home.Owner));
        }
        Assert.Equal(HttpStatusCode.Forbidden, await Remove(edits, viewer));
        Assert.Equal(HttpStatusCode.Forbidden, await Remove(views, editor));

        Assert.Equal(HttpStatusCode.NoContent, await SetRole(home.Client, viewer, "edit"));
        Assert.Equal("edit", await RoleOf(home.Group, viewer));
        Assert.Equal(HttpStatusCode.NoContent, await SetRole(home.Client, editor, "view"));
        Assert.Equal("view", await RoleOf(home.Group, editor));
        Assert.Equal(HttpStatusCode.NoContent, await Remove(home.Client, editor));
        Assert.Equal(HttpStatusCode.NotFound, (await edits.GetAsync("members", Stop)).StatusCode);

        // Someone who isn't in this group, even if they are in another.
        var other = await factory.NewHousehold();
        foreach (var person in new[] { editor, other.Owner, Guid.NewGuid() })
        {
            Assert.Equal(HttpStatusCode.NotFound, await SetRole(home.Client, person, "edit"));
            Assert.Equal(HttpStatusCode.NotFound, await Remove(home.Client, person));
        }
        Assert.Equal("owner", await RoleOf(other.Group, other.Owner));
    }

    [Fact]
    public async Task A_person_can_leave_but_an_owner_must_hand_over_first()
    {
        var home = await factory.NewHousehold();
        var (editor, edits) = await Join(home.Group, GroupRole.Edit);
        var (viewer, views) = await Join(home.Group, GroupRole.View);
        Assert.Equal(HttpStatusCode.NoContent, await Remove(views, viewer));
        Assert.Null(await RoleOf(home.Group, viewer));

        var refused = await home.Client.DeleteAsync($"members/{home.Owner}", Stop);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("The group needs an owner. Hand it to someone else first.",
            (await refused.Content.ReadFromJsonAsync<ProblemDetails>(Stop))!.Detail);
        // Nor can they step down without handing it on.
        foreach (var role in new[] { "view", "edit" }) Assert.Equal(HttpStatusCode.Conflict, await SetRole(home.Client, home.Owner, role));
        Assert.Equal([home.Owner], await Owners(home.Group));

        Assert.Equal(HttpStatusCode.NoContent, await SetRole(home.Client, editor, "owner"));
        Assert.Equal(HttpStatusCode.NoContent, await Remove(home.Client, home.Owner));
        Assert.Equal([editor], await Owners(home.Group));
        Assert.Equal(HttpStatusCode.OK, (await edits.GetAsync("", Stop)).StatusCode);
    }

    [Fact]
    public async Task Handing_over_makes_the_old_owner_an_editor()
    {
        var home = await factory.NewHousehold();
        var (editor, edits) = await Join(home.Group, GroupRole.Edit);
        // To themselves, it changes nothing.
        Assert.Equal(HttpStatusCode.NoContent, await SetRole(home.Client, home.Owner, "owner"));
        Assert.Equal([home.Owner], await Owners(home.Group));

        Assert.Equal(HttpStatusCode.NoContent, await SetRole(home.Client, editor, "owner"));
        Assert.Equal([editor], await Owners(home.Group));
        Assert.Equal("edit", await RoleOf(home.Group, home.Owner));
        Assert.Equal(HttpStatusCode.Forbidden, await SetRole(home.Client, home.Owner, "owner"));
        Assert.Equal(HttpStatusCode.NoContent, await SetRole(edits, home.Owner, "view"));
    }

    [Fact]
    public async Task A_viewer_cannot_be_handed_the_group()
    {
        var home = await factory.NewHousehold();
        var (viewer, _) = await Join(home.Group, GroupRole.View);
        var (shutOut, _) = await Join(home.Group, GroupRole.Edit);
        await factory.Deactivate(shutOut);
        // Someone who is shut out can't edit either, and would leave the group with nobody to manage it.
        foreach (var person in new[] { viewer, shutOut })
            Assert.Equal(HttpStatusCode.Conflict, await SetRole(home.Client, person, "owner"));
        Assert.Equal([home.Owner], await Owners(home.Group));
    }

    [Fact]
    public async Task Changes_made_together_leave_one_owner()
    {
        for (var i = 0; i < 10; i++)
        {
            var home = await factory.NewHousehold();
            var (a, _) = await Join(home.Group, GroupRole.Edit);
            var (b, _) = await Join(home.Group, GroupRole.Edit);
            var handed = await Task.WhenAll(SetRole(home.Client, a, "owner"), SetRole(home.Client, b, "owner"));
            Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Forbidden], handed.Order());
            Assert.Equal(handed[0] == HttpStatusCode.NoContent ? a : b, Assert.Single(await Owners(home.Group)));
        }
        for (var i = 0; i < 10; i++)
        {
            var home = await factory.NewHousehold();
            var (a, leaves) = await Join(home.Group, GroupRole.Edit);
            var all = await Task.WhenAll(SetRole(home.Client, a, "owner"), Remove(leaves, a), SetRole(home.Client, a, "view"));
            Assert.All(all, status => Assert.True((int)status < 500, $"It broke: {status}."));
            Assert.Single(await Owners(home.Group));
        }
    }

    [Fact]
    public async Task Deleting_a_group_deletes_everything_in_it_and_nothing_else()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var (editor, edits) = await Join(home.Group, GroupRole.Edit);
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'view')", other.Group, home.Owner);
        foreach (var group in new[] { home.Group, other.Group })
        {
            var (room, maker) = (Guid.NewGuid(), group == home.Group ? home.Owner : other.Owner);
            await factory.Run("insert into rooms (id, group_id, document) values ($1, $2, '{}')", room, group);
            await factory.Run("insert into options (id, room_id, document) values (gen_random_uuid(), $1, '{}')", room);
            await factory.Run("insert into products (id, group_id, document) values (gen_random_uuid(), $1, '{}')", group);
            await factory.Run("insert into notes (group_id, name, title, section, out_of_date, content) values ($1, 'plan.md', 'Plan', 'Notes', false, 'x')", group);
            await factory.Run("insert into invitations (id, token_hash, label, group_id, role, created_by, expires_at) values (gen_random_uuid(), $1, '', $2, 'view', $3, now())",
                group.ToByteArray(), group, maker);
            await factory.Run("insert into access_keys (id, group_id, person_id, name, role, key_hash, expires_at) values (gen_random_uuid(), $1, $2, 'Script', 'view', $3, now())",
                group, maker, group.ToByteArray());
        }

        async Task<long[]> Kept(Guid group) => [.. await factory.Read<long>("""
            select count(*) from groups where id = $1
            union all select count(*) from members where group_id = $1
            union all select count(*) from rooms where group_id = $1
            union all select count(*) from options o join rooms r on r.id = o.room_id where r.group_id = $1
            union all select count(*) from products where group_id = $1
            union all select count(*) from notes where group_id = $1
            union all select count(*) from invitations where group_id = $1
            union all select count(*) from access_keys where group_id = $1
            """, group)];
        var before = await Kept(other.Group);
        Assert.DoesNotContain(0, before);

        Assert.Equal(HttpStatusCode.Forbidden, (await edits.DeleteAsync("", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await home.Client.DeleteAsync("", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await home.Client.GetAsync("", Stop)).StatusCode);
        Assert.Equal(new long[8], await Kept(home.Group));
        Assert.Equal(before, await Kept(other.Group));
        Assert.Equal(2, (await factory.Read<Guid>("select id from people where id = any($1)", new[] { home.Owner, editor })).Count);
    }

    [Fact]
    public async Task Deleting_a_group_while_people_accept_breaks_nothing()
    {
        for (var i = 0; i < 10; i++)
        {
            var home = await factory.NewHousehold();
            var tokens = new List<string>();
            for (var j = 0; j < 5; j++)
            {
                var made = await home.Client.PostAsJsonAsync("invitations", new JsonObject { ["role"] = "view" }, Stop);
                tokens.Add((string)(await made.Content.ReadFromJsonAsync<JsonObject>(Stop))!["token"]!);
            }
            var all = await Task.WhenAll([home.Client.DeleteAsync("", Stop), .. tokens.Select(token =>
                factory.As(Guid.NewGuid()).PostAsJsonAsync("/api/invitations/accept", new JsonObject { ["token"] = token }, Stop))]);
            Assert.Equal(HttpStatusCode.NoContent, all[0].StatusCode);
            Assert.All(all[1..], answer => Assert.Contains(answer.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound }));
            Assert.Empty(await factory.Read<Guid>("select person_id from members where group_id = $1", home.Group));
        }
    }

    [Fact]
    public async Task Deleting_a_group_while_people_lose_their_links_breaks_nothing()
    {
        for (var i = 0; i < 20; i++)
        {
            var home = await factory.NewHousehold();
            var (editor, edits) = await Join(home.Group, GroupRole.Edit);
            for (var j = 0; j < 5; j++)
                (await edits.PostAsJsonAsync("invitations", new JsonObject { ["role"] = "view" }, Stop)).EnsureSuccessStatusCode();
            var (deleting, lowering, leaving) = (home.Client.DeleteAsync("", Stop), SetRole(home.Client, editor, "view"), Remove(edits, editor));
            Assert.Equal(HttpStatusCode.NoContent, (await deleting).StatusCode);
            foreach (var status in new[] { await lowering, await leaving })
                Assert.Contains(status, new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound });
        }
    }

    [Theory]
    [InlineData("invitations", "taking away")]
    [InlineData("invitations", "deleting")]
    [InlineData("access_keys", "taking away")]
    [InlineData("access_keys", "deleting")]
    public async Task Links_and_keys_are_locked_in_the_order_of_their_ids(string table, string how)
    {
        // Two that each lock several must go in the same order, or each could wait for the other.
        var home = await factory.NewHousehold();
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        var (low, high) = (ids.MinBy(id => id.ToString()), ids.MaxBy(id => id.ToString()));
        foreach (var id in new[] { high, low })
            await factory.Run(table == "invitations"
                ? "insert into invitations (id, group_id, created_by, token_hash, label, role, expires_at) values ($1, $2, $3, sha256($1::text::bytea), '', 'view', now() + interval '1 day')"
                : "insert into access_keys (id, group_id, person_id, key_hash, name, role, expires_at) values ($1, $2, $3, sha256($1::text::bytea), '', 'view', now() + interval '1 day')",
                id, home.Group, home.Owner);

        string Lock(Guid id) => $"select from {table} where id = '{id}' for update";
        var answer = await factory.AskDuring(Lock(low), async () =>
        {
            if (how == "deleting") return (await home.Client.DeleteAsync("", Stop)).StatusCode;
            await using var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Stop);
            await using var transaction = await connection.BeginTransactionAsync(Stop);
            if (table == "invitations") await factory.Services.GetRequiredService<InvitationStore>().CancelAll(connection, home.Owner, null);
            else await factory.Services.GetRequiredService<KeyStore>().DeleteAll(connection, home.Owner, null);
            await transaction.CommitAsync(Stop);
            return HttpStatusCode.NoContent;
        }, Lock(high));
        Assert.Equal(HttpStatusCode.NoContent, answer);
        Assert.Empty(await factory.Read<Guid>(table == "invitations"
            ? "select id from invitations where group_id = $1 and cancelled_at is null"
            : "select id from access_keys where group_id = $1", home.Group));
    }

    [Fact]
    public async Task Lists_come_a_page_at_a_time()
    {
        var home = await factory.NewHousehold();
        // All at one moment, so that the id has to settle the order.
        await factory.Run("""
            with added as (insert into people (id, name, email)
                select gen_random_uuid(), 'Made-up person', 'made-up@example.test' from generate_series(1, 118) returning id)
            insert into members (group_id, person_id, role) select $1, id, 'view' from added
            """, home.Group);

        var pages = new List<JsonObject> { await Get(home.Client, "members") };
        var (late, _) = await Join(home.Group, GroupRole.View);
        while (pages[^1]["next"] is { } next) pages.Add(await Get(home.Client, $"members?after={next}"));

        Assert.Equal([50, 50, 20], pages.Select(page => page["items"]!.AsArray().Count));
        var people = pages.SelectMany(page => page["items"]!.AsArray()).Select(member => (Guid)member!["id"]!).ToList();
        Assert.Equal(120, people.Distinct().Count());
        Assert.Equal((home.Owner, late), (people[0], people[^1]));
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("!!!!")]
    [InlineData("________________________________")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task A_bad_place_to_carry_on_from_is_refused(string after)
    {
        var home = await factory.NewHousehold();
        foreach (var list in new[] { "members", "invitations", "keys" })
            Assert.Equal(HttpStatusCode.BadRequest, (await home.Client.GetAsync($"{list}?after={after}", Stop)).StatusCode);
    }
}
