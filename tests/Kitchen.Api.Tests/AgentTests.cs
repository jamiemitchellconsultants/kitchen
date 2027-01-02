using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using static Kitchen.Api.Tests.AccessTests;

namespace Kitchen.Api.Tests;

/// <summary>Scripts and AI agents that someone signed in, with the tokens that Keycloak would give them.</summary>
public class AgentTests(KitchenFactory factory) : IClassFixture<KitchenFactory>
{
    private const string View = "kitchen:view";
    private const string Edit = "kitchen:edit";
    private const string All = "kitchen:all";
    private const string Rooms = "kitchen:rooms";

    private const string NotForAgents = "An agent can't do this. Sign in on Kitchen's page instead.";
    private const string NoLocking = "An agent can't lock or unlock a design.";
    private const string NoReplacing = "An agent can't replace a note. Choose another name.";
    private const string OnlyLook = "You can look at this kitchen, but not change it.";

    // Something that anyone signed in can read.
    private const string SignedInOnly = "/openapi/v1.json";

    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    private static JsonNode Design(string? name = null, bool? locked = null)
    {
        var design = Sample("options.json")[0]!;
        if (name is not null) design["name"] = name;
        if (locked is not null) design["locked"] = locked;
        return design;
    }

    private static async Task<HttpStatusCode> Get(HttpClient client, string path) => (await client.GetAsync(path, Stop)).StatusCode;

    private static async Task<HttpStatusCode> Put(HttpClient client, string path, JsonNode body) =>
        (await client.PutAsJsonAsync(path, body, Stop)).StatusCode;

    private static async Task<string?> Why(HttpResponseMessage response) =>
        (string?)(await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!["detail"];

    private static async Task Refused(string why, Task<HttpResponseMessage> asked)
    {
        var response = await asked;
        var request = $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri}";
        Assert.Equal((request, HttpStatusCode.Forbidden, why), (request, response.StatusCode, await Why(response)));
    }

    private HttpClient AgentIn(Guid group, Guid person, string scope) => KitchenFactory.Inside(group, factory.Agent(person, scope));

    private async Task<Guid> Join(Guid group, GroupRole role)
    {
        var person = Guid.NewGuid();
        await factory.AddMember(group, person, role);
        return person;
    }

    [Fact]
    public async Task An_agent_reaches_its_persons_groups_only()
    {
        var (home, other, strangers) = (await factory.NewHousehold(), await factory.NewHousehold(), await factory.NewHousehold());
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'edit')", other.Group, home.Owner);
        foreach (var (household, expected) in new[] { (home, HttpStatusCode.OK), (other, HttpStatusCode.OK), (strangers, HttpStatusCode.NotFound) })
        {
            var option = $"options/{(await Furnish(household, household.Owner)).Option}";
            var agent = AgentIn(household.Group, home.Owner, Edit);
            Assert.Equal(expected, await Get(agent, option));
            Assert.Equal(expected, await Put(agent, option, Design("By an agent")));
            Assert.Equal(expected == HttpStatusCode.OK ? "By an agent" : (string?)Design()["name"],
                (string?)(await household.Client.GetFromJsonAsync<JsonObject>(option, Stop))!["option"]!["name"]);
        }
        // Whose group it is comes before what the agent may do.
        Assert.Equal(HttpStatusCode.NotFound, (await AgentIn(strangers.Group, home.Owner, View).DeleteAsync("", Stop)).StatusCode);
    }

    public static IEnumerable<TheoryDataRow<string, string>> Paths() =>
        GroupPaths().Select(row => new TheoryDataRow<string, string>(row.Data.Item1, row.Data.Item2));

    // The least that an agent needs. What isn't about the group's plans, products or notes is never for agents, and what
    // isn't here needs "kitchen:all".
    private static readonly Dictionary<string, string> Least = new()
    {
        ["GET rooms"] = View, ["GET rooms/{id:guid}"] = View, ["GET rooms/{roomId:guid}/options"] = View, ["GET options/{id:guid}"] = View,
        ["GET products"] = View, ["GET notes"] = View, ["GET notes/{name}"] = View,
        ["POST rooms/{roomId:guid}/options"] = Edit, ["POST options/{id:guid}/copy"] = Edit, ["PUT options/{id:guid}"] = Edit,
        ["POST products"] = Edit, ["POST products/read"] = Edit, ["PUT notes/{name}"] = Edit,
    };

    [Theory]
    [MemberData(nameof(Paths), DisableDiscoveryEnumeration = true)]
    public async Task Agents_get_what_their_scope_allows(string method, string path)
    {
        string[] order = [View, Edit, All];
        var inside = path["/api/groups/{group:guid}".Length..].Trim('/');
        var least = Regex.IsMatch(inside, "^(rooms|options|products|notes)(/|$)") ? Least.GetValueOrDefault($"{method} {inside}", All) : null;
        foreach (var scope in order)
        {
            var home = await factory.NewHousehold();
            var person = await Join(home.Group, GroupRole.Edit);
            var things = await Furnish(home, person);
            // Nothing is sent, so an agent is refused before what it sent is looked at.
            var asked = factory.Agent(person, scope).SendAsync(new(new(method), Fill(path, things)), Stop);
            if (least is null || Array.IndexOf(order, scope) < Array.IndexOf(order, least)) await Refused(NotForAgents, asked);
            else
            {
                var status = (await asked).StatusCode;
                Assert.True((int)status < 500 && status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound),
                    $"{scope} gave {status}.");
            }
        }
    }

    [Fact]
    public void Every_path_in_the_list_is_there()
    {
        var there = Paths().Select(row => $"{row.Data.Item1} {row.Data.Item2["/api/groups/{group:guid}".Length..].Trim('/')}").ToHashSet();
        Assert.All(Least.Keys.Concat(ForTheScanner), path => Assert.Contains(path, there));
    }

    // All that the scanner reaches in a group. What isn't here is closed to it.
    private static readonly string[] ForTheScanner = ["GET rooms", "GET rooms/{id:guid}", "POST rooms", "PUT rooms/{id:guid}/scan"];

    [Theory]
    [MemberData(nameof(Paths), DisableDiscoveryEnumeration = true)]
    public async Task The_scanner_reaches_rooms_only(string method, string path)
    {
        var home = await factory.NewHousehold();
        var things = await Furnish(home, await Join(home.Group, GroupRole.View));
        // Its person owns the group, so only its own limit can refuse it. Nothing is sent, so that comes before what it sent.
        var asked = factory.Agent(home.Owner, Rooms).SendAsync(new(new(method), Fill(path, things)), Stop);
        if (ForTheScanner.Contains($"{method} {path["/api/groups/{group:guid}".Length..].Trim('/')}"))
        {
            var status = (await asked).StatusCode;
            Assert.True((int)status < 500 && status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound),
                $"It gave {status}.");
        }
        else await Refused(NotForAgents, asked);
    }

    [Fact]
    public async Task The_scanner_finds_its_groups()
    {
        var home = await factory.NewHousehold();
        var me = (await factory.Agent(home.Owner, $"{Rooms} offline_access").GetFromJsonAsync<JsonObject>("/api/me", Stop))!;
        Assert.Equal((home.Owner, false), ((Guid)me["id"]!, (bool)me["admin"]!));
        Assert.Equal(home.Group, (Guid)Assert.Single(me["groups"]!.AsArray())!["id"]!);
    }

    [Fact]
    public async Task The_scanner_does_no_more_than_its_person()
    {
        var (home, (person, _)) = (await factory.NewHousehold(), await factory.NewAdmin());
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'edit')", home.Group, person);
        var scanner = AgentIn(home.Group, person, Rooms);
        var room = $"rooms/{await Add(scanner, "rooms", Sample("room.json"))}";
        Assert.Equal(HttpStatusCode.OK, await Get(scanner, room));

        var forAdmins = factory.Endpoints.Where(IsForAdmins).ToList();
        Assert.NotEmpty(forAdmins);
        foreach (var endpoint in forAdmins)
            foreach (var method in MethodsOf(endpoint))
            {
                var path = Regex.Replace(PathOf(endpoint), @"\{[^}]+\}", Guid.NewGuid().ToString());
                Assert.Equal((path, HttpStatusCode.NotFound), (path, (await scanner.SendAsync(new(new(method), path), Stop)).StatusCode));
            }

        await factory.Run("update members set role = 'view' where person_id = $1", person);
        await Refused(OnlyLook, scanner.PostAsJsonAsync("rooms", Sample("room.json"), Stop));
        Assert.Equal(HttpStatusCode.OK, await Get(scanner, room));

        await factory.Run("delete from members where person_id = $1", person);
        foreach (var path in new[] { "rooms", room }) Assert.Equal(HttpStatusCode.NotFound, await Get(scanner, path));
        Assert.Equal(HttpStatusCode.NotFound, (await scanner.PostAsJsonAsync("rooms", Sample("room.json"), Stop)).StatusCode);

        await factory.Deactivate(person);
        foreach (var path in new[] { "rooms", room, "/api/me", SignedInOnly }) Assert.Equal(HttpStatusCode.Unauthorized, await Get(scanner, path));
    }

    [Theory]
    [InlineData("kitchen:rooms kitchen:view")]
    [InlineData("kitchen:edit kitchen:rooms")]
    [InlineData("openid kitchen:rooms offline_access kitchen:all")]
    [InlineData("kitchen:rooms kitchen:unknown")]
    public async Task A_token_for_rooms_and_something_else_is_refused(string scope)
    {
        var home = await factory.NewHousehold();
        foreach (var path in new[] { "rooms", "/api/me", SignedInOnly })
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(AgentIn(home.Group, home.Owner, scope), path));
    }

    /// <summary>A token may hold its scopes as a list in place of one text.</summary>
    private HttpClient AgentWithAList(Guid group, Guid person, params string[] scopes) => KitchenFactory.Inside(group, factory.WithToken(
        factory.Keycloak.AccessToken(person, "", token => token["scope"] = new JsonArray([.. scopes.Select(scope => (JsonNode)scope)]))));

    [Theory]
    [InlineData(Rooms, All)]
    [InlineData(All, Rooms)]
    [InlineData(Rooms, View)]
    [InlineData(View, Rooms)]
    [InlineData("openid", $"offline_access {Edit}", Rooms)]
    public async Task A_list_cannot_hide_that_a_token_is_for_rooms_and_something_else(params string[] scopes)
    {
        var home = await factory.NewHousehold();
        foreach (var path in new[] { "rooms", "/api/me", SignedInOnly })
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(AgentWithAList(home.Group, home.Owner, scopes), path));
    }

    [Theory]
    [InlineData($"{Rooms} {Rooms}")]
    [InlineData("KITCHEN:ALL kitchen:rooms Kitchen:Edit")]
    public async Task Naming_rooms_twice_or_something_in_another_case_gives_rooms_only(string scope)
    {
        var home = await factory.NewHousehold();
        // Keycloak's names have one spelling, so one in another case gives nothing.
        foreach (var scanner in new[] { AgentIn(home.Group, home.Owner, scope), AgentWithAList(home.Group, home.Owner, scope.Split(' ')) })
        {
            Assert.Equal(HttpStatusCode.OK, await Get(scanner, "rooms"));
            await Refused(NotForAgents, scanner.GetAsync("products", Stop));
        }
    }

    [Theory]
    [InlineData(null, false, false, true)]
    [InlineData(View, true, false, false)]
    [InlineData(Edit, true, false, false)]
    [InlineData(All, true, false, true)]
    [InlineData(Rooms, true, true, false)]
    public void Only_a_person_or_a_script_with_all_may_lock_and_replace_notes(string? scope, bool isAgent, bool isScanner, bool may)
    {
        List<Claim> claims = [new(Claims.Sub, Guid.NewGuid().ToString())];
        if (scope is not null) claims.Add(new(Claims.AgentScope, scope));
        var visitor = new DefaultHttpContext { User = new(new ClaimsIdentity(claims, "test")) }.Visitor();
        Assert.Equal((isAgent, isScanner, may, may), (visitor.IsAgent, visitor.IsScanner, visitor.MayLock, visitor.MayReplaceNotes));
    }

    [Fact]
    public void Outside_groups_agents_reach_only_these()
    {
        string[] open = ["/health", "/openapi/{documentName}.json", "/sign-in", "/sign-out", "/api/me", "/api/site"];
        Assert.Equal(open.Order(), factory.Endpoints
            .Where(endpoint => !IsInAGroup(endpoint) && !IsForAdmins(endpoint) && endpoint.Metadata.GetMetadata<PeopleOnlyPath>() is null)
            .Select(PathOf).Order());
    }

    [Fact]
    public async Task A_path_that_says_nothing_is_closed_to_agents()
    {
        var home = await factory.NewHousehold();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(factory.Services.GetRequiredService<AccountStore>());
        await using var app = builder.Build();
        app.Use((http, next) =>
        {
            http.User = new(new ClaimsIdentity(
                [new(Claims.Sub, home.Owner.ToString()), new(Claims.AgentScope, http.Request.Query["scope"].ToString())], "test"));
            return next(http);
        });
        app.MapGroupApi().MapGet("/new", () => "hello").Needs(GroupRole.View);
        await app.StartAsync(Stop);

        Task<HttpResponseMessage> Ask(string scope) => app.GetTestClient().GetAsync($"/api/groups/{home.Group}/new?scope={scope}", Stop);
        foreach (var scope in new[] { View, Edit, Rooms }) await Refused(NotForAgents, Ask(scope));
        Assert.Equal(HttpStatusCode.OK, (await Ask(All)).StatusCode);
    }

    [Fact]
    public async Task An_edit_agent_cannot_delete_or_replace_what_is_there()
    {
        var home = await factory.NewHousehold();
        var things = await Furnish(home, home.Owner);
        string[] kept = [$"rooms/{things.Room}", $"options/{things.Option}", "products", "notes", $"notes/{things.Note}"];
        async Task<string[]> Everything() => await Task.WhenAll(kept.Select(path => home.Client.GetStringAsync(path, Stop)));
        var before = await Everything();

        var agent = AgentIn(home.Group, home.Owner, $"{View} {Edit}");
        foreach (var path in new[] { $"options/{things.Option}", $"rooms/{things.Room}", $"products/{things.Product}", $"notes/{things.Note}" })
            await Refused(NotForAgents, agent.DeleteAsync(path, Stop));
        await Refused(NotForAgents, agent.PutAsJsonAsync($"rooms/{things.Room}", Sample("room.json"), Stop));
        await Refused(NotForAgents, agent.PutAsJsonAsync($"products/{things.Product}", Hob(), Stop));
        await NotReplaced(PutNote(agent, things.Note, "Theirs"u8.ToArray()));
        Assert.Equal(before, await Everything());
    }

    private static async Task NotReplaced(Task<HttpResponseMessage> asked)
    {
        var response = await asked;
        Assert.Equal((HttpStatusCode.Conflict, NoReplacing), (response.StatusCode, await Why(response)));
    }

    private static Task<HttpResponseMessage> PutPhoto(HttpClient client, string name, byte[] content, string title = "The hob") =>
        client.PutAsync($"notes/{name}?title={Uri.EscapeDataString(title)}&section=photos", new ByteArrayContent(content), Stop);

    [Fact]
    public async Task A_view_agent_reads_notes_and_adds_none()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        await Furnish(home, home.Owner);
        await Furnish(other, other.Owner);
        var agent = AgentIn(home.Group, home.Owner, View);
        var listed = await agent.GetStringAsync("notes", Stop);
        Assert.Equal(await home.Client.GetStringAsync("notes", Stop), listed);
        Assert.Equal("plan.md", (string?)Assert.Single(JsonNode.Parse(listed)!.AsArray())!["name"]);
        Assert.Equal("Ours", await agent.GetStringAsync("notes/plan.md", Stop));

        await Refused(NotForAgents, PutPhoto(agent, "hob.jpg", [1, 2, 3]));
        await Refused(NotForAgents, agent.DeleteAsync("notes/plan.md", Stop));
        Assert.Equal(listed, await home.Client.GetStringAsync("notes", Stop));

        foreach (var scope in new[] { View, Edit, All })
        {
            var stranger = AgentIn(other.Group, home.Owner, scope);
            foreach (var path in new[] { "notes", "notes/plan.md" }) Assert.Equal(HttpStatusCode.NotFound, await Get(stranger, path));
            foreach (var name in new[] { "plan.md", "new.md" })
                Assert.Equal(HttpStatusCode.NotFound, (await PutNote(stranger, name, "Theirs"u8.ToArray())).StatusCode);
        }
        Assert.Equal("plan.md", (string?)Assert.Single((await other.Client.GetFromJsonAsync<JsonArray>("notes", Stop))!)!["name"]);
    }

    [Fact]
    public async Task An_edit_agent_adds_a_photo_and_cannot_replace_it()
    {
        // With space for 1,000 bytes, so that a note that is there is what it hears about, even when its own wouldn't fit.
        await using var small = new KitchenFactory { Settings = { ["Limits:NotesPerGroup"] = "1000" } };
        var home = await small.NewHousehold();
        var agent = KitchenFactory.Inside(home.Group, small.Agent(home.Owner, Edit));
        (await PutNote(home.Client, "plan.md", new byte[500])).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await PutPhoto(agent, "hob.jpg", [1, 2, 3])).StatusCode);
        Assert.Equal([1, 2, 3], await agent.GetByteArrayAsync("notes/hob.jpg", Stop));

        var before = await home.Client.GetStringAsync("notes", Stop);
        foreach (var name in new[] { "hob.jpg", "plan.md" })
            foreach (var size in new[] { 3, 900 })
                await NotReplaced(agent.PutAsync($"notes/{name}?title=Changed&section=drawings&outOfDate=true", new ByteArrayContent(new byte[size]), Stop));
        Assert.Equal(before, await home.Client.GetStringAsync("notes", Stop));
        Assert.Equal([1, 2, 3], await home.Client.GetByteArrayAsync("notes/hob.jpg", Stop));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await PutPhoto(agent, "sink.jpg", new byte[600])).StatusCode);

        // Its person still can, and so can a script with everything.
        Assert.Equal(HttpStatusCode.OK, (await PutPhoto(home.Client, "hob.jpg", [4])).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutPhoto(KitchenFactory.Inside(home.Group, small.Agent(home.Owner, All)), "hob.jpg", [5])).StatusCode);
        Assert.Equal([5], await agent.GetByteArrayAsync("notes/hob.jpg", Stop));
    }

    [Fact]
    public async Task Of_10_notes_that_agents_add_at_once_with_one_name_one_is_saved()
    {
        var home = await factory.NewHousehold();
        var agent = AgentIn(home.Group, home.Owner, Edit);
        var sent = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => PutPhoto(agent, "hob.jpg", [(byte)i], $"Photo {i}")));
        var saved = Array.FindIndex(sent, response => response.StatusCode == HttpStatusCode.OK);
        for (var i = 0; i < sent.Length; i++)
            if (i != saved) await NotReplaced(Task.FromResult(sent[i]));
        Assert.Equal([(byte)saved], await home.Client.GetByteArrayAsync("notes/hob.jpg", Stop));
        Assert.Equal($"Photo {saved}", (string?)Assert.Single((await home.Client.GetFromJsonAsync<JsonArray>("notes", Stop))!)!["title"]);
    }

    [Fact]
    public async Task A_note_saved_while_an_agent_adds_one_with_its_name_stays_as_it_was()
    {
        var home = await factory.NewHousehold();
        var agent = AgentIn(home.Group, home.Owner, Edit);
        // Straight into the table, so only the statement that saves the agent's can find it.
        await NotReplaced(factory.AskDuring($"""
            insert into notes (group_id, name, title, section, out_of_date, content)
            values ('{home.Group}', 'hob.jpg', 'Ours', 'Photos', false, '\x01')
            """, () => PutPhoto(agent, "hob.jpg", [2])));
        Assert.Equal([1], await home.Client.GetByteArrayAsync("notes/hob.jpg", Stop));
        Assert.Equal("Ours", (string?)Assert.Single((await home.Client.GetFromJsonAsync<JsonArray>("notes", Stop))!)!["title"]);
    }

    [Fact]
    public async Task An_edit_agent_cannot_lock_or_unlock()
    {
        var home = await factory.NewHousehold();
        var things = await Furnish(home, home.Owner);
        var (option, agent) = ($"options/{things.Option}", AgentIn(home.Group, home.Owner, Edit));
        async Task<JsonNode> Saved() => (await home.Client.GetFromJsonAsync<JsonObject>(option, Stop))!["option"]!;

        await Refused(NoLocking, agent.PutAsJsonAsync(option, Design(locked: true), Stop));
        await Refused(NoLocking, agent.PutAsJsonAsync(option, Design("Changed", locked: true), Stop));
        await Refused(NoLocking, agent.PostAsJsonAsync($"rooms/{things.Room}/options", Design(locked: true), Stop));
        Assert.True(JsonNode.DeepEquals(Design(), await Saved()));
        // "Not locked" can be said or left out.
        Assert.Equal(HttpStatusCode.OK, await Put(agent, option, Design(locked: false)));
        Assert.Equal(HttpStatusCode.OK, await Put(agent, option, Design()));
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync($"rooms/{things.Room}/options", Design(locked: false), Stop)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, await Put(home.Client, option, Design(locked: true)));
        foreach (var off in new[] { Design(), Design(locked: false) }) await Refused(NoLocking, agent.PutAsJsonAsync(option, off, Stop));
        // Someone who can unlock couldn't save these either, so the lock is what they are told about.
        foreach (var changed in new[] { Design("Changed"), Design("Changed", locked: true) })
            Assert.Equal(HttpStatusCode.Conflict, await Put(agent, option, changed));
        // Sending it back as it is changes nothing.
        Assert.Equal(HttpStatusCode.OK, await Put(agent, option, Design(locked: true)));
        Assert.True(JsonNode.DeepEquals(Design(locked: true), await Saved()));

        var copied = await agent.PostAsJsonAsync($"{option}/copy", new JsonObject { ["name"] = "Copy" }, Stop);
        Assert.Equal(HttpStatusCode.Created, copied.StatusCode);
        Assert.Null((await copied.Content.ReadFromJsonAsync<JsonObject>(Stop))!["option"]!["locked"]);
        Assert.Equal(HttpStatusCode.NotFound, await Put(agent, $"options/{Guid.NewGuid()}", Design()));
    }

    [Fact]
    public async Task A_design_locked_while_an_agent_saves_it_stays_as_it_was()
    {
        var home = await factory.NewHousehold();
        var id = (await Furnish(home, home.Owner)).Option;
        var agent = AgentIn(home.Group, home.Owner, Edit);
        var asked = await factory.AskDuring($$"""update options set document = document || '{"locked": true}' where id = '{{id}}'""",
            () => agent.PutAsJsonAsync($"options/{id}", Design(), Stop));
        Assert.Equal(HttpStatusCode.Forbidden, asked.StatusCode);
        Assert.Equal(Design(locked: true).ToJsonString(),
            (await home.Client.GetFromJsonAsync<JsonObject>($"options/{id}", Stop))!["option"]!.ToJsonString());
    }

    [Fact]
    public async Task A_script_with_all_can_do_what_its_person_can()
    {
        var home = await factory.NewHousehold();
        var things = await Furnish(home, home.Owner);
        var (option, room) = ($"options/{things.Option}", $"rooms/{things.Room}");
        var script = AgentIn(home.Group, await Join(home.Group, GroupRole.Edit), $"{View} {All} {Edit}");
        var viewers = AgentIn(home.Group, await Join(home.Group, GroupRole.View), All);

        Assert.Equal(HttpStatusCode.OK, await Get(viewers, $"notes/{things.Note}"));
        await Refused(OnlyLook, PutNote(viewers, things.Note, "Theirs"u8.ToArray()));
        foreach (var path in new[] { option, room, $"products/{things.Product}", $"notes/{things.Note}" })
            await Refused(OnlyLook, viewers.DeleteAsync(path, Stop));

        Assert.Equal(HttpStatusCode.OK, await Put(script, option, Design(locked: true)));
        Assert.Equal(HttpStatusCode.Conflict, (await script.DeleteAsync(option, Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Put(script, option, Design()));
        Assert.Equal(HttpStatusCode.Created, (await script.PostAsJsonAsync($"{room}/options", Design(locked: true), Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutNote(script, "new.md", "New"u8.ToArray())).StatusCode);
        foreach (var path in new[] { option, $"products/{things.Product}", $"notes/{things.Note}", room })
            Assert.Equal(HttpStatusCode.NoContent, (await script.DeleteAsync(path, Stop)).StatusCode);
        // Not even everything its person can do in a group includes who is in it.
        await Refused(NotForAgents, AgentIn(home.Group, home.Owner, All).DeleteAsync("", Stop));
        await Refused(NotForAgents, viewers.DeleteAsync("", Stop));
    }

    [Fact]
    public async Task An_agents_token_from_before_a_new_password_is_refused()
    {
        var home = await factory.NewHousehold();
        var (_, admin) = await factory.NewAdmin();
        HttpClient Issued(int seconds) => factory.WithToken(factory.Keycloak.AccessToken(home.Owner, Edit, token => token["iat"] = (long)token["iat"]! + seconds));
        var (before, after) = (Issued(-1), Issued(2));
        Assert.Equal(HttpStatusCode.OK, await Get(before, "/api/me"));
        (await admin.PostAsync($"/api/admin/people/{home.Owner}/new-password", null, Stop)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(before, "/api/me"));
        Assert.Equal(HttpStatusCode.OK, await Get(after, "/api/me"));
    }

    [Theory]
    [InlineData("0.9", HttpStatusCode.Unauthorized)]
    [InlineData("0", HttpStatusCode.Unauthorized)]
    [InlineData("-0.1", HttpStatusCode.OK)]
    public async Task A_token_from_the_same_second_counts_as_before(string sessionsEndedAfter, HttpStatusCode expected)
    {
        var (home, issued) = (await factory.NewHousehold(), DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5);
        await factory.Run($"update people set sessions_from = to_timestamp({issued}) + interval '{sessionsEndedAfter} seconds' where id = $1", home.Owner);
        var token = factory.Keycloak.AccessToken(home.Owner, Edit, token => token["iat"] = issued);
        Assert.Equal(expected, await Get(factory.WithToken(token), "/api/me"));
    }

    [Fact]
    public async Task An_agent_never_does_more_than_its_person()
    {
        var home = await factory.NewHousehold();
        var things = await Furnish(home, home.Owner);
        var (option, note) = ($"options/{things.Option}", $"notes/{things.Note}");
        var person = await Join(home.Group, GroupRole.Edit);
        var agent = AgentIn(home.Group, person, Edit);
        Assert.Equal(HttpStatusCode.OK, await Put(agent, option, Design()));

        (await home.Client.PutAsJsonAsync($"members/{person}", new JsonObject { ["role"] = "view" }, Stop)).EnsureSuccessStatusCode();
        await Refused(OnlyLook, agent.PutAsJsonAsync(option, Design(), Stop));
        foreach (var name in new[] { things.Note, "new.md" }) await Refused(OnlyLook, PutNote(agent, name, "Theirs"u8.ToArray()));
        foreach (var path in new[] { option, "notes", note }) Assert.Equal(HttpStatusCode.OK, await Get(agent, path));
        // The agent's own limit is named first.
        await Refused(NotForAgents, AgentIn(home.Group, person, View).PutAsJsonAsync(option, Design(), Stop));

        (await home.Client.DeleteAsync($"members/{person}", Stop)).EnsureSuccessStatusCode();
        foreach (var path in new[] { option, "notes", note }) Assert.Equal(HttpStatusCode.NotFound, await Get(agent, path));
        Assert.Equal(HttpStatusCode.OK, await Get(agent, "/api/me"));

        var (_, admin) = await factory.NewAdmin();
        foreach (var button in new[] { "deactivate", "reactivate" })
        {
            (await admin.PostAsync($"/api/admin/people/{person}/{button}", null, Stop)).EnsureSuccessStatusCode();
            foreach (var path in new[] { option, "notes", note, "/api/me", SignedInOnly, "/no-such-path" })
                Assert.Equal(HttpStatusCode.Unauthorized, await Get(agent, path));
            Assert.Equal(HttpStatusCode.Unauthorized, (await PutNote(agent, "new.md", "Theirs"u8.ToArray())).StatusCode);
        }
    }

    [Fact]
    public async Task An_agent_cannot_manage_people_or_invitations()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var things = await Furnish(home, home.Owner);
        var paths = factory.Endpoints.Where(endpoint => endpoint.Metadata.GetMetadata<PeopleOnlyPath>() is not null).ToList();
        foreach (var part in new[] { "/members", "/{group:guid}/invitations", "/api/invitations/accept" })
            Assert.Contains(paths, endpoint => PathOf(endpoint).Contains(part));
        Assert.Contains(paths, endpoint => PathOf(endpoint) == "/api/groups/{group:guid}");
        foreach (var endpoint in paths)
            foreach (var method in MethodsOf(endpoint))
            {
                var path = Fill(PathOf(endpoint), things);
                foreach (var scope in new[] { View, All, Rooms }) await Refused(NotForAgents, factory.Agent(home.Owner, scope).SendAsync(new(new(method), path), Stop));
                // An agent of someone else isn't told that the group is here.
                Assert.Equal(IsInAGroup(endpoint) ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden,
                    (await factory.Agent(other.Owner, All).SendAsync(new(new(method), path), Stop)).StatusCode);
            }
    }

    [Fact]
    public async Task An_admins_agent_is_no_admin()
    {
        var (id, client) = await factory.NewAdmin();
        var agent = factory.WithToken(factory.Keycloak.AccessToken(id, All, token =>
        {
            token["roles"] = new JsonArray("kitchen-admin");
            token["realm_access"] = new JsonObject { ["roles"] = new JsonArray("kitchen-admin") };
            token["admin"] = "true";
        }));
        Assert.Equal(HttpStatusCode.OK, await Get(client, "/api/admin/people"));
        var paths = factory.Endpoints.Where(IsForAdmins).ToList();
        Assert.NotEmpty(paths);
        foreach (var endpoint in paths)
            foreach (var method in MethodsOf(endpoint))
            {
                var path = Regex.Replace(PathOf(endpoint), @"\{[^}]+\}", Guid.NewGuid().ToString());
                Assert.Equal((path, HttpStatusCode.NotFound), (path, (await agent.SendAsync(new(new(method), path), Stop)).StatusCode));
            }
        Assert.False((bool)(await agent.GetFromJsonAsync<JsonObject>("/api/me", Stop))!["admin"]!);
    }

    /// <summary>Like a good token but for one thing.</summary>
    private string Bad(string fault, Guid person)
    {
        string With(string name, JsonNode? value) => factory.Keycloak.AccessToken(person, Edit, token => token[name] = value);
        string Without(string name) => factory.Keycloak.AccessToken(person, Edit, token => token.Remove(name));
        JsonNode Ago(int seconds) => DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds;
        var good = factory.Keycloak.AccessToken(person, Edit);
        return fault switch
        {
            "an ID token" => factory.Keycloak.AccessToken(person, Edit, token =>
            {
                token.Remove("scope");
                (token["typ"], token["aud"]) = ("ID", "kitchen-agent");
            }),
            "an ID token made for Kitchen" => factory.Keycloak.AccessToken(person, Edit, token =>
            {
                token.Remove("scope");
                (token["typ"], token["aud"]) = ("ID", new JsonArray("kitchen-agent", KeycloakStandIn.AgentAudience));
            }),
            "an ID token made for Kitchen with a scope" => With("typ", "ID"),
            "no type" => Without("typ"),
            "another client's" => factory.Keycloak.AccessToken(person, "openid profile email", token => (token["azp"], token["aud"]) = ("made-up-client", "account")),
            "another audience" => With("aud", "https://kitchen.example.test"),
            "no audience" => Without("aud"),
            "another issuer" => With("iss", "https://keycloak.example.test/realms/other"),
            "expired 10 minutes ago" => With("exp", Ago(600)),
            "expired 70 seconds ago" => With("exp", Ago(70)),
            "signed by another key" => factory.Keycloak.AccessToken(person, Edit, signedBy: KeycloakStandIn.NewKey()),
            "signed by another key of the same name" => factory.Keycloak.AccessToken(person, Edit, signedBy: NewKeyNamedAs(good)),
            "unsigned" => new JsonWebTokenHandler().CreateToken(Payload(good)),
            "without its signature" => good[..(good.LastIndexOf('.') + 1)],
            "changed after signing" => string.Join('.', good.Split('.')[0], Base64UrlEncoder.Encode(Payload(good).Replace(Edit, All)), good.Split('.')[2]),
            "no kitchen scope" => With("scope", "openid kitchen:viewer KITCHEN:EDIT"),
            "no scope" => Without("scope"),
            "no person" => Without("sub"),
            "someone who isn't a UUID" => With("sub", "someone"),
            "no time of issue" => Without("iat"),
            "not a token" => "something-else",
            "nothing" => "",
            "two" => $"{good}, Bearer {good}",
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        };

        static string Payload(string token) => Base64UrlEncoder.Decode(token.Split('.')[1]);

        static RsaSecurityKey NewKeyNamedAs(string token)
        {
            var key = KeycloakStandIn.NewKey();
            key.KeyId = new JsonWebToken(token).Kid;
            return key;
        }
    }

    private static async Task<HttpStatusCode> Send(HttpClient client, string path, string authorization)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        Assert.True(request.Headers.TryAddWithoutValidation("Authorization", authorization));
        return (await client.SendAsync(request, Stop)).StatusCode;
    }

    [Theory]
    [InlineData("an ID token")]
    [InlineData("an ID token made for Kitchen")]
    [InlineData("an ID token made for Kitchen with a scope")]
    [InlineData("no type")]
    [InlineData("another client's")]
    [InlineData("another audience")]
    [InlineData("no audience")]
    [InlineData("another issuer")]
    [InlineData("expired 10 minutes ago")]
    [InlineData("expired 70 seconds ago")]
    [InlineData("signed by another key")]
    [InlineData("signed by another key of the same name")]
    [InlineData("unsigned")]
    [InlineData("without its signature")]
    [InlineData("changed after signing")]
    [InlineData("no kitchen scope")]
    [InlineData("no scope")]
    [InlineData("no person")]
    [InlineData("someone who isn't a UUID")]
    [InlineData("no time of issue")]
    [InlineData("not a token")]
    [InlineData("nothing")]
    [InlineData("two")]
    public async Task Bad_tokens_are_refused(string fault)
    {
        var home = await factory.NewHousehold();
        var bad = Bad(fault, home.Owner);
        foreach (var path in new[] { SignedInOnly, "/api/me", $"/api/groups/{home.Group}/rooms" })
        {
            Assert.Equal(HttpStatusCode.OK, await Send(factory.Nobody(), path, $"Bearer {factory.Keycloak.AccessToken(home.Owner, Edit)}"));
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(factory.Nobody(), path, $"Bearer {bad}"));
        }
    }

    [Theory]
    [InlineData("https://other.example.test", true)]
    [InlineData("https://\u00e9.example.test", false)]
    [InlineData("two\r\nlines", false)]
    [InlineData("a \" quote", false)]
    public async Task What_a_forged_token_says_cannot_break_the_answer(string issuer, bool repeated)
    {
        // The issuer is looked at before the signature, and the answer's header names it. The real server fails on a header
        // that it can't send.
        var forged = factory.Keycloak.AccessToken(Guid.NewGuid(), View, token => token["iss"] = issuer, KeycloakStandIn.NewKey());
        var response = await factory.WithToken(forged).GetAsync("/api/me", Stop);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var header = Assert.Single(response.Headers.NonValidated["WWW-Authenticate"]);
        Assert.StartsWith("Bearer error=\"invalid_token\"", header);
        Assert.Equal(repeated, header.Contains(issuer));
        Assert.DoesNotContain(header, letter => letter is < ' ' or > '~');
    }

    [Fact]
    public async Task A_token_may_be_out_by_less_than_a_minute_and_be_for_others_too()
    {
        var token = factory.Keycloak.AccessToken(Guid.NewGuid(), $"openid {View} offline_access", token =>
        {
            token["exp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30;
            token["aud"] = new JsonArray("account", KeycloakStandIn.AgentAudience);
        });
        Assert.Equal(HttpStatusCode.OK, await Get(factory.WithToken(token), SignedInOnly));
        Assert.Equal(HttpStatusCode.OK, await Send(factory.Nobody(), SignedInOnly, $"bearer  {token} "));
    }

    [Fact]
    public async Task A_bad_token_does_not_fall_back_to_the_cookie()
    {
        var home = await factory.NewHousehold();
        foreach (var path in new[] { "rooms", "invitations" }) Assert.Equal(HttpStatusCode.OK, await Get(home.Client, path));
        foreach (var authorization in new[] { "Bearer", "Bearer something-else", "Basic bm9ib2R5", $"Bearer {Bad("expired 10 minutes ago", home.Owner)}" })
            Assert.Equal((authorization, HttpStatusCode.Unauthorized), (authorization, await Send(home.Client, "rooms", authorization)));
        // A good one is the agent's request, and no more than that.
        Assert.Equal(HttpStatusCode.Forbidden, await Send(home.Client, "invitations", $"Bearer {factory.Keycloak.AccessToken(home.Owner, Edit)}"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://elsewhere.example.test")]
    public async Task An_agent_needs_no_origin(string? origin)
    {
        var home = await factory.NewHousehold();
        var option = $"options/{(await Furnish(home, home.Owner)).Option}";
        var agent = AgentIn(home.Group, home.Owner, Edit);
        if (origin is not null) agent.DefaultRequestHeaders.Add("Origin", origin);
        Assert.Equal(HttpStatusCode.OK, await Put(agent, option, Design()));
    }

    [Fact]
    public async Task An_agent_can_find_its_groups()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        await factory.Run("update people set name = 'Jo Smith', email = 'jo@example.test' where id = $1", home.Owner);
        await factory.Run("update groups set name = 'Another family' where id = $1", other.Group);
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'view')", other.Group, home.Owner);
        var agent = factory.WithToken(factory.Keycloak.AccessToken(home.Owner, View, token => token["name"] = "From the token"));
        var me = await agent.GetFromJsonAsync<JsonObject>("/api/me", Stop);
        Assert.True(JsonNode.DeepEquals(new JsonObject
        {
            ["id"] = home.Owner.ToString(), ["name"] = "Jo Smith", ["email"] = "jo@example.test", ["admin"] = false,
            ["groups"] = new JsonArray(
                new JsonObject { ["id"] = other.Group.ToString(), ["name"] = "Another family", ["role"] = "view" },
                new JsonObject { ["id"] = home.Group.ToString(), ["name"] = "Made-up family", ["role"] = "owner" }),
        }, me), me!.ToJsonString());
    }

    [Fact]
    public async Task An_agent_of_someone_unknown_belongs_to_nothing()
    {
        var (home, person) = (await factory.NewHousehold(), Guid.NewGuid());
        var agent = AgentIn(home.Group, person, All);
        var me = (await agent.GetFromJsonAsync<JsonObject>("/api/me", Stop))!;
        Assert.Equal((person, 0), ((Guid)me["id"]!, me["groups"]!.AsArray().Count));
        Assert.Equal(HttpStatusCode.NotFound, await Get(agent, "rooms"));
        Assert.Empty(await factory.Read<Guid>("select id from people where id = $1", person));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public async Task Without_an_audience_no_token_gets_in(string? audience)
    {
        await using var api = new KitchenFactory();
        if (audience is null) api.Settings.Remove("SignIn:AgentAudience");
        else api.Settings["SignIn:AgentAudience"] = audience;
        var home = await api.NewHousehold();
        Assert.Equal(HttpStatusCode.OK, await Get(home.Client, "/api/me"));
        foreach (var made in new JsonNode?[] { KeycloakStandIn.AgentAudience, audience })
            Assert.Equal(HttpStatusCode.Unauthorized,
                await Get(api.WithToken(api.Keycloak.AccessToken(home.Owner, All, token => token["aud"] = made?.DeepClone())), "/api/me"));
    }

    [Fact]
    public async Task Reading_product_links_counts_an_agent_with_its_person()
    {
        var home = await factory.NewHousehold();
        var agent = AgentIn(home.Group, home.Owner, Edit);
        static async Task<HttpStatusCode> Read(HttpClient client) =>
            (await client.PostAsJsonAsync("products/read", new JsonObject { ["text"] = "£59" }, Stop)).StatusCode;

        for (var i = 0; i < 15; i++)
            foreach (var client in new[] { home.Client, agent }) Assert.Equal(HttpStatusCode.OK, await Read(client));
        foreach (var client in new[] { home.Client, agent }) Assert.Equal(HttpStatusCode.TooManyRequests, await Read(client));
    }

    [Fact]
    public async Task Keycloaks_keys_come_from_the_metadata_address_and_can_change()
    {
        const string inside = "http://keycloak.test:8080/realms/kitchen";
        var (key, away) = (KeycloakStandIn.NewKey(), true);
        var network = new KeycloakNetwork
        {
            Answer = request => away ? throw new HttpRequestException("Connection refused") : new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create<object>(request.RequestUri!.ToString() == $"{inside}/metadata"
                    ? new { issuer = KeycloakStandIn.Realm, jwks_uri = $"{inside}/certs" }
                    : new { keys = new[] { Public(key) } }),
            },
        };
        await using var api = new KitchenFactory { AgentKeys = network, Settings = { ["SignIn:MetadataAddress"] = $"{inside}/metadata" } };
        var person = Guid.NewGuid();
        Task<HttpStatusCode> Ask() => Get(api.WithToken(api.Keycloak.AccessToken(person, View, signedBy: key)), SignedInOnly);

        // Keycloak is away before its keys were ever read, and people who are signed in don't notice.
        Assert.Equal(HttpStatusCode.Unauthorized, await Ask());
        Assert.Equal(HttpStatusCode.OK, await Get(api.As(person), SignedInOnly));
        away = false;
        Assert.Equal(HttpStatusCode.OK, await Ask());
        Assert.All(network.Sent, sent => Assert.StartsWith($"GET {inside}/", sent.Line));

        // The first token with a new key has the keys read again, which may not wait for the answer.
        key = KeycloakStandIn.NewKey();
        await KitchenFactory.Until(async () => await Ask() == HttpStatusCode.OK);

        // Once read, they are kept while Keycloak is away.
        away = true;
        Assert.Equal(HttpStatusCode.OK, await Ask());

        static object Public(RsaSecurityKey key)
        {
            var numbers = key.Rsa.ExportParameters(includePrivateParameters: false);
            return new { kty = "RSA", use = "sig", alg = "RS256", kid = key.KeyId, n = Base64UrlEncoder.Encode(numbers.Modulus), e = Base64UrlEncoder.Encode(numbers.Exponent) };
        }
    }

    [Fact]
    public async Task No_token_is_logged()
    {
        await using var api = new KitchenFactory();
        await using var alone = new KitchenFactory { AgentKeys = new KeycloakNetwork { Answer = _ => throw new HttpRequestException("Connection refused") } };
        var home = await api.NewHousehold();
        var good = api.Keycloak.AccessToken(home.Owner, Edit);
        string[] tokens =
        [
            good, api.Keycloak.AccessToken(home.Owner, Edit, token => token["aud"] = "https://other.example.test"),
            api.Keycloak.AccessToken(home.Owner, Edit, token => token["exp"] = 1), api.Keycloak.AccessToken(home.Owner, Edit, signedBy: KeycloakStandIn.NewKey()),
            api.Keycloak.AccessToken(home.Owner, "openid"), $"{good}x", "made-up.token-in.three-parts",
        ];
        foreach (var token in tokens)
        {
            await Get(api.WithToken(token), $"/api/groups/{home.Group}/rooms");
            await api.WithToken(token).PostAsync($"/api/groups/{home.Group}/products", new StringContent("{", null, "application/json"), Stop);
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(alone.WithToken(token), "/api/me"));
        }
        Assert.NotEmpty(api.Logged);
        var parts = tokens.SelectMany(token => token.Split('.')).Distinct().ToList();
        Assert.All(api.Logged.Concat(alone.Logged), line => Assert.DoesNotContain(parts, line.Contains));
    }

    [Fact]
    public async Task No_table_holds_keys()
    {
        // An empty one, because the database that the tests share may be older than this.
        await using var database = await EmptyDatabase.Create();
        await using var api = new KitchenFactory { Settings = { ["ConnectionStrings:Kitchen"] = database.Connection } };
        var tables = await api.Read<string>("select table_name::text from information_schema.tables where table_schema = current_schema()");
        Assert.Contains("people", tables);
        // These seal the cookies.
        Assert.Equal(["session_keys"], tables.Where(table => table.Contains("key")));
    }
}
