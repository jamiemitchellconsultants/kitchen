using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;

namespace Kitchen.Api.Tests;

/// <summary>Invites people to a group, or to start one, and accepts.</summary>
public class InvitationTests(KitchenFactory factory) : IClassFixture<KitchenFactory>
{
    private const string Expired = "This link has expired. Ask for another.";
    private const string Cancelled = "This link was cancelled. Ask for another.";
    private const string Used = "This link has been used. Ask for another.";

    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    private static async Task<JsonObject> Json(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!;

    private static async Task<JsonObject> Ok(Task<HttpResponseMessage> asked)
    {
        var response = await asked;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await Json(response);
    }

    private static async Task Refused(HttpStatusCode status, string why, Task<HttpResponseMessage> asked)
    {
        var response = await asked;
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(why, (await response.Content.ReadFromJsonAsync<ProblemDetails>(Stop))!.Detail);
    }

    /// <summary>Makes a link. Without a role, it is an admin's, to start a group.</summary>
    private static async Task<JsonObject> Invite(HttpClient client, string? role = null, string? label = null)
    {
        var asked = new JsonObject();
        if (role is not null) asked["role"] = role;
        if (label is not null) asked["label"] = label;
        var response = await client.PostAsJsonAsync(role is null ? "/api/admin/invitations" : "invitations", asked, Stop);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Json(response);
    }

    private static async Task<string> Token(HttpClient client, string? role = null) => (string)(await Invite(client, role))["token"]!;

    private static Task<HttpResponseMessage> Accept(HttpClient client, string token, string? groupName = null)
    {
        var asked = new JsonObject { ["token"] = token };
        if (groupName is not null) asked["groupName"] = groupName;
        return client.PostAsJsonAsync("/api/invitations/accept", asked, Stop);
    }

    private static async Task<Guid> Accepted(HttpClient client, string token, string? groupName = null) =>
        (Guid)(await Ok(Accept(client, token, groupName)))["group"]!["id"]!;

    /// <summary>What the link says to someone who isn't signed in.</summary>
    private static Task<JsonObject> Look(KitchenFactory api, string token) =>
        Ok(api.Nobody().PostAsJsonAsync("/api/invitations/look", new JsonObject { ["token"] = token }, Stop));

    private static void Same(JsonNode expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"Expected {expected.ToJsonString()} but got {actual?.ToJsonString()}.");

    private async Task Says(string state, string token) => Same(new JsonObject { ["state"] = state }, await Look(factory, token));

    private async Task<string?> RoleOf(Guid group, Guid person) =>
        (await factory.Read<string>("select role from members where group_id = $1 and person_id = $2", group, person)).SingleOrDefault();

    private static async Task<JsonArray> Waiting(HttpClient client, string path = "invitations") =>
        (await Ok(client.GetAsync(path, Stop)))["items"]!.AsArray();

    [Fact]
    public async Task An_admin_invites_a_household_which_gets_its_own_empty_group()
    {
        var (_, admin) = await factory.NewAdmin();
        var person = Guid.NewGuid();
        var token = await Token(admin);
        Same(new JsonObject { ["state"] = "open", ["invitedBy"] = "Made-up person" }, await Look(factory, token));

        var client = factory.As(person);
        var group = await Accepted(client, token, "  Smith family ");
        Same(new JsonArray(new JsonObject { ["id"] = group.ToString(), ["name"] = "Smith family", ["role"] = "owner" }),
            (await client.GetFromJsonAsync<JsonObject>("/api/me", Stop))!["groups"]);
        client = KitchenFactory.Inside(group, factory.As(person));
        foreach (var list in new[] { "rooms", "products", "notes" })
            Assert.Empty((await client.GetFromJsonAsync<JsonArray>(list, Stop))!);
        Assert.Empty(await Waiting(client));
        Assert.Equal($"Made-up person {person:n}@example.test",
            Assert.Single(await factory.Read<string>("select name || ' ' || email from people where id = $1", person)));
        await Says("used", token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("Two\nlines")]
    [InlineData("101")]
    public async Task Starting_a_group_needs_a_name(string? name)
    {
        var (_, admin) = await factory.NewAdmin();
        var (token, person) = (await Token(admin), Guid.NewGuid());
        if (name == "101") name = new('x', 101);
        Assert.Equal(HttpStatusCode.BadRequest, (await Accept(factory.As(person), token, name)).StatusCode);
        // The link is still good, and nobody was added.
        Assert.Equal("open", (string)(await Look(factory, token))["state"]!);
        Assert.Empty(await factory.Read<Guid>("select id from people where id = $1", person));
        await Accepted(factory.As(person), token, new string('x', 100));
    }

    [Theory]
    [InlineData("view")]
    [InlineData("edit")]
    public async Task Someone_joins_with_the_permission_they_were_given(string role)
    {
        var (home, person) = (await factory.NewHousehold(), Guid.NewGuid());
        var made = await Invite(home.Client, role, " Kitchen fitter ");
        Assert.Equal(["expiresAt", "id", "label", "role", "token"], made.Select(field => field.Key).Order());
        Assert.Equal("Kitchen fitter", (string)made["label"]!);
        Same(new JsonObject
        {
            ["state"] = "open", ["group"] = new JsonObject { ["id"] = home.Group.ToString(), ["name"] = "Made-up family" },
            ["role"] = role, ["invitedBy"] = "Made-up person",
        }, await Look(factory, (string)made["token"]!));

        // A name for the group means nothing here.
        Assert.Equal(home.Group, await Accepted(factory.As(person), (string)made["token"]!, new string('x', 500)));
        Assert.Equal(role, await RoleOf(home.Group, person));
    }

    [Fact]
    public async Task Looking_uses_nothing_up()
    {
        var home = await factory.NewHousehold();
        var token = await Token(home.Client, "view");
        for (var i = 0; i < 10; i++) Assert.Equal("open", (string)(await Look(factory, token))["state"]!);
        Assert.Equal(home.Group, await Accepted(factory.As(Guid.NewGuid()), token));
    }

    [Fact]
    public async Task Only_one_of_many_people_can_accept_at_once()
    {
        var home = await factory.NewHousehold();
        var token = await Token(home.Client, "edit");
        var people = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
        var answers = await Task.WhenAll(people.Select(person => Accept(factory.As(person), token)));
        Assert.Single(answers, answer => answer.StatusCode == HttpStatusCode.OK);
        Assert.Equal(9, answers.Count(answer => answer.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(2, (await factory.Read<Guid>("select person_id from members where group_id = $1", home.Group)).Count);
        // Being refused adds nobody.
        Assert.Single(await factory.Read<Guid>("select id from people where id = any($1)", people));
    }

    [Fact]
    public async Task Accepting_twice_lands_in_the_group()
    {
        var (home, person) = (await factory.NewHousehold(), Guid.NewGuid());
        var (_, admin) = await factory.NewAdmin();
        var client = factory.As(person);
        var (join, start) = (await Token(home.Client, "view"), await Token(admin));

        Assert.Equal([home.Group, home.Group], await Task.WhenAll(Accepted(client, join), Accepted(client, join)));
        var started = await Task.WhenAll(Accepted(client, start, "Smith family"), Accepted(client, start, "Smith family"));
        Assert.Equal(started[0], started[1]);
        Assert.Equal(started[0], await Accepted(client, start));
        Assert.Equal(2, (await factory.Read<Guid>("select group_id from members where person_id = $1", person)).Count);

        // It is used for everyone else, whether or not they are in the group.
        await Refused(HttpStatusCode.Conflict, Used, Accept(home.Client, join));

        // It doesn't let them back in once they have been removed.
        await factory.Run("delete from members where group_id = $1 and person_id = $2", home.Group, person);
        await Refused(HttpStatusCode.Conflict, Used, Accept(client, join));
        Assert.Null(await RoleOf(home.Group, person));
    }

    [Fact]
    public async Task Expired_cancelled_and_used_links_say_so()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var api = new KitchenFactory { Clock = clock };
        var home = await api.NewHousehold();
        var (_, admin) = await api.NewAdmin();
        var (expired, used, start) = (await Token(home.Client, "view"), await Token(home.Client, "view"), await Token(admin));
        var cancelled = await Invite(home.Client, "view");
        Assert.Equal(clock.GetUtcNow().AddDays(7).UtcDateTime, (DateTime)cancelled["expiresAt"]!, TimeSpan.FromMilliseconds(1));
        await Accepted(api.As(Guid.NewGuid()), used);
        Assert.Equal(HttpStatusCode.NoContent, (await home.Client.DeleteAsync($"invitations/{cancelled["id"]}", Stop)).StatusCode);

        async Task Dead(string state, string why, string token)
        {
            Same(new JsonObject { ["state"] = state }, await Look(api, token));
            await Refused(HttpStatusCode.Conflict, why, Accept(api.As(Guid.NewGuid()), token, "Smith family"));
        }

        await Dead("used", Used, used);
        await Dead("cancelled", Cancelled, (string)cancelled["token"]!);

        clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        Assert.Equal("open", (string)(await Look(api, expired))["state"]!);
        Assert.Equal("open", (string)(await Look(api, start))["state"]!);
        Assert.Single(await Waiting(home.Client));
        clock.Advance(TimeSpan.FromSeconds(1));
        await Dead("expired", Expired, expired);
        await Dead("expired", Expired, start);
        await Dead("used", Used, used);
        Assert.Empty(await Waiting(home.Client));
    }

    [Fact]
    public async Task An_unknown_link_says_so()
    {
        foreach (var token in new[] { "", "nothing", new string('x', 43) })
        {
            await Says("unknown", token);
            Assert.Equal(HttpStatusCode.NotFound, (await Accept(factory.As(Guid.NewGuid()), token)).StatusCode);
        }
    }

    [Theory]
    [InlineData("update members set role = 'view' where person_id = $1")]
    [InlineData("delete from members where person_id = $1")]
    [InlineData("update people set deactivated_at = now() where id = $1")]
    public async Task A_link_stops_when_its_maker_can_no_longer_invite(string change)
    {
        var (home, maker) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, maker, GroupRole.Edit);
        var token = await Token(KitchenFactory.Inside(home.Group, factory.As(maker)), "view");
        Assert.Equal("open", (string)(await Look(factory, token))["state"]!);
        await factory.Run(change, maker);
        await Says("cancelled", token);
        await Refused(HttpStatusCode.Conflict, Cancelled, Accept(factory.As(Guid.NewGuid()), token));
        Assert.Empty(await Waiting(home.Client));
    }

    [Theory]
    [InlineData("lowered")]
    [InlineData("removed")]
    [InlineData("left")]
    public async Task Losing_the_right_to_invite_cancels_links_for_good(string how)
    {
        var (home, other, maker) = (await factory.NewHousehold(), await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, maker, GroupRole.Edit);
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'edit')", other.Group, maker);
        HttpClient Maker(Guid group) => KitchenFactory.Inside(group, factory.As(maker));
        var (lost, used) = (await Token(Maker(home.Group), "view"), await Token(Maker(home.Group), "view"));
        var (elsewhere, owners) = (await Token(Maker(other.Group), "view"), await Token(home.Client, "view"));
        await Accepted(factory.As(Guid.NewGuid()), used);

        var member = $"members/{maker}";
        var answer = how switch
        {
            "lowered" => await home.Client.PutAsJsonAsync(member, new JsonObject { ["role"] = "view" }, Stop),
            "removed" => await home.Client.DeleteAsync(member, Stop),
            _ => await Maker(home.Group).DeleteAsync(member, Stop),
        };
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        await factory.Run("""
            insert into members (group_id, person_id, role) values ($1, $2, 'edit')
            on conflict (group_id, person_id) do update set role = 'edit'
            """, home.Group, maker);

        await Says("cancelled", lost);
        await Refused(HttpStatusCode.Conflict, Cancelled, Accept(factory.As(Guid.NewGuid()), lost));
        await Says("used", used);
        foreach (var token in new[] { elsewhere, owners }) Assert.Equal("open", (string)(await Look(factory, token))["state"]!);
    }

    [Theory]
    [InlineData("update members set role = 'view' where person_id = '{0}'", HttpStatusCode.Forbidden)]
    [InlineData("delete from members where person_id = '{0}'", HttpStatusCode.NotFound)]
    [InlineData("update people set deactivated_at = now() where id = '{0}'", HttpStatusCode.Unauthorized)]
    public async Task Inviting_while_losing_the_right_to_makes_no_link(string change, HttpStatusCode answer)
    {
        var (home, maker) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, maker, GroupRole.Edit);
        var client = KitchenFactory.Inside(home.Group, factory.As(maker));
        var asked = await factory.AskDuring(string.Format(change, maker),
            () => client.PostAsJsonAsync("invitations", new JsonObject { ["role"] = "view" }, Stop));
        Assert.Equal(answer, asked.StatusCode);
        Assert.Empty(await factory.Read<Guid>("select id from invitations where created_by = $1", maker));
    }

    [Fact]
    public async Task A_link_made_just_before_someone_is_removed_is_cancelled_too()
    {
        var (home, maker) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, maker, GroupRole.Edit);
        var removed = await factory.AskDuring($"""
            select from members where person_id = '{maker}' for share;
            insert into invitations (id, token_hash, label, group_id, role, created_by, expires_at)
                values (gen_random_uuid(), sha256('{maker}'), '', '{home.Group}', 'view', '{maker}', now() + interval '7 days');
            """, () => home.Client.DeleteAsync($"members/{maker}", Stop));
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal([true], await factory.Read<bool>("select cancelled_at is not null from invitations where created_by = $1", maker));
    }

    [Theory]
    [InlineData("lowered")]
    [InlineData("removed")]
    public async Task Accepting_your_own_link_while_losing_the_right_to_invite_breaks_nothing(string how)
    {
        var (home, maker) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, maker, GroupRole.Edit);
        var link = await Invite(KitchenFactory.Inside(home.Group, factory.As(maker)), "view");
        // The two steps of accepting that wait for others. The link is taken before, and the place in the group after.
        var answer = await factory.AskDuring($"select from invitations where id = '{link["id"]}' for update",
            () => how == "lowered"
                ? home.Client.PutAsJsonAsync($"members/{maker}", new JsonObject { ["role"] = "view" }, Stop)
                : home.Client.DeleteAsync($"members/{maker}", Stop),
            $"insert into members (group_id, person_id, role) values ('{home.Group}', '{maker}', 'view') on conflict do nothing");
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        Assert.Equal(how == "lowered" ? "view" : null, await RoleOf(home.Group, maker));
        await Says("cancelled", (string)link["token"]!);
    }

    [Fact]
    public async Task Cancelling_looks_again_at_who_is_asking()
    {
        var (home, editor) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, editor, GroupRole.Edit);
        var link = await Invite(home.Client, "view");
        var client = KitchenFactory.Inside(home.Group, factory.As(editor));
        var asked = await factory.AskDuring(
            $"select from invitations where id = '{link["id"]}' for update; update members set role = 'view' where person_id = '{editor}'",
            () => client.DeleteAsync($"invitations/{link["id"]}", Stop));
        Assert.Equal(HttpStatusCode.Forbidden, asked.StatusCode);
        Assert.Equal("open", (string)(await Look(factory, (string)link["token"]!))["state"]!);
    }

    [Fact]
    public async Task A_link_to_start_a_group_stops_when_its_maker_is_deactivated()
    {
        var (id, admin) = await factory.NewAdmin();
        var token = await Token(admin);
        await factory.Deactivate(id);
        await Says("cancelled", token);
        await Refused(HttpStatusCode.Conflict, Cancelled, Accept(factory.As(Guid.NewGuid()), token, "Smith family"));
    }

    [Theory]
    [InlineData("view")]
    [InlineData(null)]
    public async Task Someone_whose_account_is_gone_is_signed_out_and_the_link_still_works(string? role)
    {
        var maker = role is null ? (await factory.NewAdmin()).Client : (await factory.NewHousehold()).Client;
        var (token, browser, gone) = (await Token(maker, role), factory.Browser(), Guid.NewGuid());
        await factory.SignInAs(browser, gone);
        factory.KeycloakAdmin.Gone.Add(gone);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Accept(browser, token, "Smith family")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me", Stop)).StatusCode);
        Assert.Equal("open", (string)(await Look(factory, token))["state"]!);
        Assert.Empty(await factory.Read<Guid>("select id from people where id = $1", gone));

        // They register again, which gives them another id.
        await factory.SignInAs(browser, Guid.NewGuid());
        await Accepted(browser, token, "Smith family");
    }

    [Fact]
    public async Task Without_Keycloak_someone_new_cannot_accept_yet()
    {
        var (home, browser, person) = (await factory.NewHousehold(), factory.Browser(), Guid.NewGuid());
        var token = await Token(home.Client, "view");
        await factory.SignInAs(browser, person);
        factory.KeycloakAdmin.GoAway();
        try
        {
            await Refused(HttpStatusCode.BadGateway, "Your account couldn't be checked just now. Try again in a moment.", Accept(browser, token));
        }
        finally
        {
            factory.KeycloakAdmin.ComeBack();
        }
        Assert.Equal("open", (string)(await Look(factory, token))["state"]!);
        Assert.Empty(await factory.Read<Guid>("select id from people where id = $1", person));
        Assert.Equal(home.Group, await Accepted(browser, token));
    }

    [Fact]
    public async Task Someone_already_known_can_accept_without_Keycloak()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var token = await Token(home.Client, "view");
        factory.KeycloakAdmin.GoAway();
        try
        {
            Assert.Equal(home.Group, await Accepted(factory.As(other.Owner), token));
        }
        finally
        {
            factory.KeycloakAdmin.ComeBack();
        }
        Assert.Empty(factory.KeycloakAdmin.AskedAbout(other.Owner));
    }

    [Fact]
    public async Task Nothing_waits_while_Keycloak_is_asked()
    {
        var home = await factory.NewHousehold();
        var (token, first, second) = (await Token(home.Client, "view"), Guid.NewGuid(), Guid.NewGuid());
        factory.KeycloakAdmin.Before = async (_, person) =>
        {
            if (person == first) await Accepted(factory.As(second), token).WaitAsync(TimeSpan.FromSeconds(10), Stop);
        };
        try
        {
            await Refused(HttpStatusCode.Conflict, Used, Accept(factory.As(first), token));
        }
        finally
        {
            factory.KeycloakAdmin.ComeBack();
        }
    }

    [Fact]
    public async Task Someone_deactivated_cannot_accept()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var token = await Token(home.Client, "view");
        await factory.Deactivate(other.Owner);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Accept(factory.As(other.Owner), token)).StatusCode);
        Assert.Equal("open", (string)(await Look(factory, token))["state"]!);
    }

    [Fact]
    public async Task A_member_keeps_their_permission_and_the_link()
    {
        var home = await factory.NewHousehold();
        var token = await Token(home.Client, "view");
        Assert.Equal(home.Group, await Accepted(home.Client, token));
        Assert.Equal("owner", await RoleOf(home.Group, home.Owner));
        Assert.Equal("open", (string)(await Look(factory, token))["state"]!);
    }

    [Fact]
    public async Task Viewers_cannot_invite_and_nobody_can_invite_an_owner()
    {
        var home = await factory.NewHousehold();
        var viewer = await factory.Join(home.Group, GroupRole.View);
        foreach (var role in new[] { "view", "edit" })
            Assert.Equal(HttpStatusCode.Forbidden,
                (await viewer.PostAsJsonAsync("invitations", new JsonObject { ["role"] = role }, Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("invitations", Stop)).StatusCode);

        JsonObject[] bad = [new() { ["role"] = "owner" }, new() { ["role"] = "edit, owner" }, [], new() { ["role"] = "view", ["label"] = new string('x', 101) }];
        foreach (var asked in bad)
            Assert.Equal(HttpStatusCode.BadRequest, (await home.Client.PostAsJsonAsync("invitations", asked, Stop)).StatusCode);
        Assert.Empty(await Waiting(home.Client));
    }

    [Fact]
    public async Task Waiting_links_are_listed_without_their_tokens_and_cancelled_where_they_were_made()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var (_, admin) = await factory.NewAdmin();
        var (join, start) = (await Invite(home.Client, "view", "Plumber"), await Invite(admin, label: "The Joneses"));

        var listed = Assert.Single(await Waiting(home.Client))!;
        var expected = join.DeepClone().AsObject();
        expected.Remove("token");
        Same(expected, listed);
        var ours = (await Waiting(admin, "/api/admin/invitations")).Select(item => (Guid)item!["id"]!).ToList();
        Assert.Contains((Guid)start["id"]!, ours);
        Assert.DoesNotContain((Guid)join["id"]!, ours);

        async Task<HttpStatusCode> Cancel(HttpClient client, string path, JsonObject link) =>
            (await client.DeleteAsync($"{path}/{link["id"]}", Stop)).StatusCode;

        Assert.Equal(HttpStatusCode.NotFound, await Cancel(other.Client, "invitations", join));
        Assert.Equal(HttpStatusCode.NotFound, await Cancel(home.Client, "invitations", start));
        Assert.Equal(HttpStatusCode.NotFound, await Cancel(admin, "/api/admin/invitations", join));
        Assert.Equal("open", (string)(await Look(factory, (string)join["token"]!))["state"]!);
        Assert.Equal("open", (string)(await Look(factory, (string)start["token"]!))["state"]!);

        Assert.Equal(HttpStatusCode.NoContent, await Cancel(home.Client, "invitations", join));
        Assert.Equal(HttpStatusCode.NoContent, await Cancel(home.Client, "invitations", join));
        Assert.Equal(HttpStatusCode.NoContent, await Cancel(admin, "/api/admin/invitations", start));
        await Says("cancelled", (string)join["token"]!);
        await Says("cancelled", (string)start["token"]!);
    }

    [Fact]
    public async Task A_link_keeps_its_label_only_while_it_is_open()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        var editor = Guid.NewGuid();
        await factory.AddMember(home.Group, editor, GroupRole.Edit);
        async Task<List<string>> Labels() => await factory.Read<string>("select label from invitations where group_id = $1 and label <> '' order by label", home.Group);

        var (used, cancelled) = (await Invite(home.Client, "view", "Used"), await Invite(home.Client, "view", "Cancelled"));
        await Invite(home.Client, "view", "Open");
        await Invite(KitchenFactory.Inside(home.Group, factory.As(editor)), "view", "Their own");
        Assert.Equal(["Cancelled", "Open", "Their own", "Used"], await Labels());

        await Accepted(factory.As(Guid.NewGuid()), (string)used["token"]!);
        Assert.Equal(["Cancelled", "Open", "Their own"], await Labels());
        (await home.Client.DeleteAsync($"invitations/{cancelled["id"]}", Stop)).EnsureSuccessStatusCode();
        Assert.Equal(["Open", "Their own"], await Labels());
        // Theirs are cancelled when they can no longer invite.
        (await home.Client.DeleteAsync($"members/{editor}", Stop)).EnsureSuccessStatusCode();
        Assert.Equal(["Open"], await Labels());

        var start = await Invite(admin, label: "The Joneses");
        await Accepted(factory.As(Guid.NewGuid()), (string)start["token"]!, "Jones family");
        Assert.Equal([""], await factory.Read<string>("select label from invitations where id = $1", (Guid)start["id"]!));
    }

    [Fact]
    public async Task Cancelling_a_used_link_says_that_it_was_used()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        var (join, start) = (await Invite(home.Client, "view"), await Invite(admin));
        await Accepted(factory.As(Guid.NewGuid()), (string)join["token"]!);
        var starter = Guid.NewGuid();
        var started = await Accepted(factory.As(starter), (string)start["token"]!, "Smith family");
        Assert.Equal(HttpStatusCode.Conflict, (await home.Client.DeleteAsync($"invitations/{join["id"]}", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/admin/invitations/{start["id"]}", Stop)).StatusCode);
        // The link that started a group isn't one of the group's own.
        Assert.Equal(HttpStatusCode.NotFound,
            (await KitchenFactory.Inside(started, factory.As(starter)).DeleteAsync($"invitations/{start["id"]}", Stop)).StatusCode);
        await Says("used", (string)join["token"]!);
    }

    [Fact]
    public async Task A_link_is_either_used_or_cancelled()
    {
        var home = await factory.NewHousehold();
        for (var i = 0; i < 10; i++)
        {
            var (link, person) = (await Invite(home.Client, "view"), Guid.NewGuid());
            var (cancelling, accepting) = (home.Client.DeleteAsync($"invitations/{link["id"]}", Stop), Accept(factory.As(person), (string)link["token"]!));
            var (cancelled, accepted) = ((await cancelling).StatusCode, (await accepting).StatusCode);
            Assert.Contains((cancelled, accepted), new[]
                { (HttpStatusCode.NoContent, HttpStatusCode.Conflict), (HttpStatusCode.Conflict, HttpStatusCode.OK) });
            Assert.Equal(accepted == HttpStatusCode.OK ? "view" : null, await RoleOf(home.Group, person));
        }
    }

    [Fact]
    public async Task The_database_never_holds_a_token()
    {
        var home = await factory.NewHousehold();
        var token = await Token(home.Client, "view");
        Assert.Equal(43, token.Length);
        await Look(factory, token);
        await Accepted(factory.As(Guid.NewGuid()), token);

        var hash = Assert.Single(await factory.Read<byte[]>("select token_hash from invitations where group_id = $1", home.Group));
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(token)), hash);
        var row = Assert.Single(await factory.Read<string>("select invitations::text from invitations where group_id = $1", home.Group));
        Assert.DoesNotContain(token, row);
        Assert.DoesNotContain(factory.Logged, line => line.Contains(token));
    }

    [Fact]
    public async Task Waiting_links_come_newest_first_a_page_at_a_time()
    {
        var home = await factory.NewHousehold();
        for (var i = 0; i < 50; i++) await Invite(home.Client, "view", $"{i}");
        Assert.Null((await Ok(home.Client.GetAsync("invitations", Stop)))["next"]);

        for (var i = 50; i < 60; i++) await Invite(home.Client, "view", $"{i}");
        var first = await Ok(home.Client.GetAsync("invitations", Stop));
        await Invite(home.Client, "view", "late");
        var second = await Ok(home.Client.GetAsync($"invitations?after={first["next"]}", Stop));
        Assert.Null(second["next"]);
        var labels = new[] { first, second }.SelectMany(page => page["items"]!.AsArray()).Select(item => (string)item!["label"]!);
        Assert.Equal(Enumerable.Range(0, 60).Reverse().Select(i => $"{i}"), labels);
    }
}
