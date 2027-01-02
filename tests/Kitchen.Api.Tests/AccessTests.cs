using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kitchen.Api.Tests;

/// <summary>Who can reach what. The paths come from the running API, so new ones are covered too.</summary>
public partial class AccessTests(KitchenFactory factory) : IClassFixture<KitchenFactory>
{
    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;

    private record Things(Guid Group, Guid Caller, Guid Room, Guid Option, Guid Product, string Note, Guid Invitation);

    // What goes in a path's braces, by the word before them.
    private static readonly Dictionary<string, Func<Things, object>> Fillings = new()
    {
        ["groups"] = t => t.Group,
        ["rooms"] = t => t.Room,
        ["options"] = t => t.Option,
        ["products"] = t => t.Product,
        ["notes"] = t => t.Note,
        ["members"] = t => t.Caller,
        ["invitations"] = t => t.Invitation,
        // Who_gets_in gives a caller a key with the same id as theirs, because people can only delete their own.
        ["keys"] = t => t.Caller,
    };

    [GeneratedRegex(@"([^/]+)/\{[^}]+\}")]
    private static partial Regex Gap();

    private static string Fill(string path, Things things) => Gap().Replace(path, gap =>
    {
        var word = gap.Groups[1].Value;
        Assert.True(Fillings.ContainsKey(word), $"Say in {nameof(Fillings)} what goes after \"{word}/\" in {path}.");
        return $"{word}/{Fillings[word](things)}";
    });

    private static string PathOf(RouteEndpoint endpoint) => "/" + endpoint.RoutePattern.RawText!.Trim('/');

    private static bool IsInAGroup(RouteEndpoint endpoint) => PathOf(endpoint).StartsWith("/api/groups/", StringComparison.Ordinal);

    private static bool IsForAdmins(RouteEndpoint endpoint) => PathOf(endpoint).StartsWith("/api/admin", StringComparison.Ordinal);

    private static IEnumerable<string> MethodsOf(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];

    private static JsonNode Sample(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", file)))!;

    private static JsonObject Hob() => new()
    {
        ["name"] = "Made-up hob", ["kind"] = "appliance", ["model"] = "hobInduction", ["width"] = 590, ["depth"] = 520, ["height"] = 60,
    };

    private static async Task<Guid> Add(HttpClient client, string path, JsonNode body)
    {
        var response = await client.PostAsJsonAsync(path, body, Stop);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (Guid)(await response.Content.ReadFromJsonAsync<JsonNode>(Stop))!["id"]!;
    }

    private static Task<HttpResponseMessage> PutNote(HttpClient client, string name, byte[] content) =>
        client.PutAsync($"notes/{name}?title=Made-up&section=notes", new ByteArrayContent(content), Stop);

    private static async Task<Things> Furnish(Household home, Guid caller)
    {
        var room = await Add(home.Client, "rooms", Sample("room.json"));
        var option = await Add(home.Client, $"rooms/{room}/options", Sample("options.json")[0]!);
        var product = await Add(home.Client, "products", Hob());
        (await PutNote(home.Client, "plan.md", "Ours"u8.ToArray())).EnsureSuccessStatusCode();
        var invitation = await Add(home.Client, "invitations", new JsonObject { ["role"] = "view" });
        return new(home.Group, caller, room, option, product, "plan.md", invitation);
    }

    [Fact]
    public async Task Every_path_says_who_may_use_it()
    {
        string[] open = ["/health", "/sign-in", "/sign-out", "/api/invitations/look"];
        var endpoints = factory.Endpoints.ToList();
        Assert.Contains(endpoints, IsInAGroup);
        Assert.Contains(endpoints, IsForAdmins);
        foreach (var endpoint in endpoints)
        {
            var path = PathOf(endpoint);
            var anyone = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            if (IsForAdmins(endpoint))
                Assert.True(endpoint.Metadata.GetMetadata<AdminOnlyPath>() is not null, $"{path} isn't only for admins. Use {nameof(Access.MapAdminApi)}.");
            if (IsInAGroup(endpoint))
            {
                Assert.True(endpoint.Metadata.GetMetadata<Needed>() is not null, $"{path} doesn't say who may use it.");
                Assert.False(anyone, $"{path} is open to anyone.");
            }
            else if (anyone) Assert.True(open.Contains(path), $"{path} is open to anyone.");
            else
            {
                foreach (var method in MethodsOf(endpoint))
                {
                    var filled = Regex.Replace(path, @"\{[^}]+\}", Guid.NewGuid().ToString());
                    var response = await factory.Nobody().SendAsync(new(new(method), filled), Stop);
                    Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} {path} gave {response.StatusCode} to nobody.");
                }
            }
        }
    }

    public static IEnumerable<TheoryDataRow<string, string, GroupRole>> GroupPaths()
    {
        using var api = new KitchenFactory();
        return (from endpoint in api.Endpoints
                where IsInAGroup(endpoint)
                from method in MethodsOf(endpoint)
                // Without a rule, Every_path_says_who_may_use_it fails and names it.
                let needs = endpoint.Metadata.GetMetadata<Needed>()?.Role ?? GroupRole.Owner
                select new TheoryDataRow<string, string, GroupRole>(method, PathOf(endpoint), needs)).ToList();
    }

    [Theory]
    [MemberData(nameof(GroupPaths), DisableDiscoveryEnumeration = true)]
    public async Task Who_gets_in(string method, string path, GroupRole needs)
    {
        // Each has a household of its own, because some of these delete things. Nothing is sent, so who it is
        // must be settled before what they sent.
        async Task<HttpStatusCode> Try(Func<Household, Guid, Task<HttpClient>> who)
        {
            var (home, caller) = (await factory.NewHousehold(), Guid.NewGuid());
            var things = await Furnish(home, caller);
            var client = await who(home, caller);
            return (await client.SendAsync(new(new(method), Fill(path, things)), Stop)).StatusCode;
        }

        Task<HttpStatusCode> TryMember(GroupRole role) => Try(async (home, caller) =>
        {
            await factory.AddMember(home.Group, caller, role);
            await factory.WithKey(caller, home.Group, GroupRole.View, id: caller);
            return factory.As(caller);
        });

        void GotIn(HttpStatusCode status)
        {
            HttpStatusCode[] refusals = [HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound];
            Assert.DoesNotContain(status, refusals);
            Assert.True((int)status < 500, $"It broke: {status}.");
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await Try((_, _) => Task.FromResult(factory.Nobody())));
        Assert.Equal(HttpStatusCode.Unauthorized, await Try(async (home, _) =>
        {
            await factory.Deactivate(home.Owner);
            return factory.As(home.Owner);
        }));
        Assert.Equal(HttpStatusCode.NotFound, await Try(async (_, _) => factory.As((await factory.NewHousehold()).Owner)));
        Assert.Equal(HttpStatusCode.NotFound, await Try((_, caller) => Task.FromResult(factory.As(caller))));
        Assert.Equal(HttpStatusCode.NotFound, await Try((_, caller) => Task.FromResult(factory.As(caller, admin: true))));

        var viewer = await TryMember(GroupRole.View);
        if (needs == GroupRole.View) GotIn(viewer);
        else Assert.Equal(HttpStatusCode.Forbidden, viewer);

        var editor = await TryMember(GroupRole.Edit);
        if (needs == GroupRole.Owner) Assert.Equal(HttpStatusCode.Forbidden, editor);
        else GotIn(editor);
    }

    [Fact]
    public async Task Only_an_admin_finds_the_admin_paths()
    {
        var home = await factory.NewHousehold();
        var (admin, client) = await factory.NewAdmin();
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'edit')", home.Group, admin);
        foreach (var endpoint in factory.Endpoints.Where(IsForAdmins))
            foreach (var method in MethodsOf(endpoint))
            {
                var path = Regex.Replace(PathOf(endpoint), @"\{[^}]+\}", Guid.NewGuid().ToString());
                foreach (var other in new[] { factory.As(home.Owner), factory.As(Guid.NewGuid()), await factory.WithKey(admin, home.Group, GroupRole.Edit) })
                {
                    // Nothing is sent, so a 400 would show that the path is there.
                    var response = await other.SendAsync(new(new(method), path), Stop);
                    Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{method} {path} gave {response.StatusCode}.");
                }
            }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/invitations", Stop)).StatusCode);
        await factory.Deactivate(admin);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/invitations", Stop)).StatusCode);
    }

    [Fact]
    public async Task People_groups_invitations_and_keys_are_not_for_keys()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var things = await Furnish(home, home.Owner);
        var ours = await factory.WithKey(home.Owner, home.Group, GroupRole.Edit);
        var theirs = await factory.WithKey(other.Owner, other.Group, GroupRole.Edit);
        string[] patterns = [@"^/api/groups/\{group:guid\}$", "/members", "/invitations", "/keys", "^/api/me$"];
        var all = factory.Endpoints.Where(endpoint => !IsForAdmins(endpoint)).ToList();
        Assert.All(patterns, pattern => Assert.Contains(all, endpoint => Regex.IsMatch(PathOf(endpoint), pattern)));
        var paths = all.Where(endpoint => patterns.Any(pattern => Regex.IsMatch(PathOf(endpoint), pattern)));
        foreach (var endpoint in paths)
            foreach (var method in MethodsOf(endpoint))
            {
                var path = Fill(PathOf(endpoint), things);
                Assert.Equal(HttpStatusCode.Forbidden, (await ours.SendAsync(new(new(method), path), Stop)).StatusCode);
                // Which group the key is for is settled first.
                Assert.Equal(IsInAGroup(endpoint) ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden,
                    (await theirs.SendAsync(new(new(method), path), Stop)).StatusCode);
            }
    }

    [Fact]
    public async Task A_deactivated_person_is_signed_out_everywhere()
    {
        var home = await factory.NewHousehold();
        var client = factory.As(home.Owner);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/openapi/v1.json", Stop)).StatusCode);
        await factory.Deactivate(home.Owner);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/openapi/v1.json", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/no-such-path", Stop)).StatusCode);
        Assert.Null(await factory.Services.GetRequiredService<AccountStore>().RoleOf(home.Group, home.Owner));
        // Someone the database doesn't know is signed in, and belongs to nothing.
        Assert.Equal(HttpStatusCode.OK, (await factory.As(Guid.NewGuid()).GetAsync("/openapi/v1.json", Stop)).StatusCode);
    }

    [Fact]
    public async Task Permission_changes_at_the_next_request()
    {
        var (home, person) = (await factory.NewHousehold(), Guid.NewGuid());
        await factory.AddMember(home.Group, person, GroupRole.Edit);
        var client = KitchenFactory.Inside(home.Group, factory.As(person));
        await Add(client, "products", Hob());
        await factory.Run("update members set role = 'view' where person_id = $1", person);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("products", Hob(), Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("products", Stop)).StatusCode);
        await factory.Run("delete from members where person_id = $1", person);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("products", Stop)).StatusCode);
    }

    [Theory]
    [InlineData(GroupRole.Owner, GroupRole.Edit, HttpStatusCode.Created)]
    [InlineData(GroupRole.Edit, GroupRole.View, HttpStatusCode.Forbidden)]
    [InlineData(GroupRole.View, GroupRole.Edit, HttpStatusCode.Forbidden)]
    public async Task A_key_only_ever_lowers_what_its_maker_can_do(GroupRole maker, GroupRole key, HttpStatusCode adding)
    {
        var (home, person) = (await factory.NewHousehold(), Guid.NewGuid());
        if (maker == GroupRole.Owner) person = home.Owner;
        else await factory.AddMember(home.Group, person, maker);
        var client = KitchenFactory.Inside(home.Group, await factory.WithKey(person, home.Group, key));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("products", Stop)).StatusCode);
        Assert.Equal(adding, (await client.PostAsJsonAsync("products", Hob(), Stop)).StatusCode);
    }

    [Fact]
    public async Task A_key_opens_only_its_own_group()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        await factory.Run("insert into members (group_id, person_id, role) values ($1, $2, 'edit')", other.Group, home.Owner);
        var inOther = KitchenFactory.Inside(other.Group, await factory.WithKey(home.Owner, home.Group, GroupRole.Edit));
        Assert.Equal(HttpStatusCode.NotFound, (await inOther.GetAsync("products", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await inOther.PostAsJsonAsync("products", Hob(), Stop)).StatusCode);
        // A key that belongs to someone outside the group opens nothing either.
        var stranger = KitchenFactory.Inside(home.Group, await factory.WithKey(other.Owner, home.Group, GroupRole.Edit));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync("products", Stop)).StatusCode);
    }

    [Fact]
    public async Task Some_paths_are_for_people_and_not_keys()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.Use((http, next) =>
        {
            var claims = new List<Claim> { new(Claims.Sub, Guid.NewGuid().ToString()) };
            if (http.Request.Query.ContainsKey("key"))
                claims.AddRange([new(Claims.KeyGroup, Guid.NewGuid().ToString()), new(Claims.KeyRole, "edit")]);
            http.User = new(new ClaimsIdentity(claims, "test"));
            return next(http);
        });
        // The body is missing, so this also shows that a key is refused before anything else is looked at.
        app.MapPost("/people", (Product product) => product.Name).PeopleOnly();
        await app.StartAsync(Stop);

        Assert.Equal(HttpStatusCode.Forbidden, (await app.GetTestClient().PostAsync("/people?key", null, Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.GetTestClient().PostAsync("/people", null, Stop)).StatusCode);
    }

    [Fact]
    public void A_group_path_that_does_not_say_who_may_use_it_stops_the_start()
    {
        var app = WebApplication.CreateBuilder().Build();
        var group = app.MapGroupApi();
        group.MapGet("/said", () => "hello").Needs(GroupRole.View);
        app.CheckPaths();
        group.MapGet("/unsaid", () => "hello");
        Assert.Contains("unsaid", Assert.Throws<InvalidOperationException>(app.CheckPaths).Message);
    }

    [Fact]
    public async Task One_household_cannot_reach_another_by_id()
    {
        var (a, b) = (await factory.NewHousehold(), await factory.NewHousehold());
        var things = await Furnish(a, a.Owner);
        string[] readable = [$"rooms/{things.Room}", $"rooms/{things.Room}/options", $"options/{things.Option}", "products", "notes", $"notes/{things.Note}"];
        async Task<string[]> Everything() => await Task.WhenAll(readable.Select(path => a.Client.GetStringAsync(path, Stop)));
        var before = await Everything();

        var (room, option) = (Sample("room.json"), Sample("options.json")[0]!);
        room["name"] = "Changed by someone else";
        option["name"] = "Changed by someone else";
        (string Path, JsonNode? Changed)[] theirs =
            [($"rooms/{things.Room}", room), ($"options/{things.Option}", option), ($"products/{things.Product}", Hob()), ($"notes/{things.Note}", null)];
        foreach (var (path, changed) in theirs)
        {
            // Products are only ever read as a list.
            if (!path.StartsWith("products")) await Missing(b.Client.GetAsync(path, Stop));
            if (changed is not null) await Missing(b.Client.PutAsJsonAsync(path, changed, Stop));
            await Missing(b.Client.DeleteAsync(path, Stop));
        }
        await Missing(b.Client.GetAsync($"rooms/{things.Room}/options", Stop));
        await Missing(b.Client.PostAsJsonAsync($"rooms/{things.Room}/options", option, Stop));
        await Missing(b.Client.PostAsJsonAsync($"options/{things.Option}/copy", new JsonObject { ["name"] = "Taken" }, Stop));
        foreach (var list in new[] { "rooms", "products", "notes" })
            Assert.Empty((await b.Client.GetFromJsonAsync<JsonArray>(list, Stop))!);
        // The API looks for the room first, which would hide a list that forgot the group.
        Assert.Empty(await factory.Services.GetRequiredService<Store>().Options(b.Group, things.Room));
        // By name inside A's own address, which is where A's note can be written to.
        await Missing(PutNote(KitchenFactory.Inside(a.Group, factory.As(b.Owner)), things.Note, "Theirs"u8.ToArray()));

        Assert.Equal(before, await Everything());

        static async Task Missing(Task<HttpResponseMessage> asked)
        {
            var response = await asked;
            Assert.True(response.StatusCode == HttpStatusCode.NotFound,
                $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri} gave {response.StatusCode}.");
        }
    }

    [Theory]
    [InlineData("rooms")]
    [InlineData("rooms/{0}/options")]
    [InlineData("options/{1}/copy")]
    [InlineData("products")]
    [InlineData("notes")]
    [InlineData("invitations")]
    [InlineData("keys")]
    public async Task Adding_to_a_group_as_it_is_deleted_finds_nothing(string path)
    {
        var home = await factory.NewHousehold();
        var things = await Furnish(home, home.Owner);
        var asked = await factory.AskDuring($"delete from groups where id = '{home.Group}'", () => path == "notes"
            ? PutNote(home.Client, "new.md", "New"u8.ToArray())
            : home.Client.PostAsJsonAsync(string.Format(path, things.Room, things.Option), path switch
            {
                "rooms" => Sample("room.json"),
                "rooms/{0}/options" => Sample("options.json")[0]!,
                "options/{1}/copy" => new JsonObject { ["name"] = "Copy" },
                "products" => Hob(),
                "keys" => new JsonObject { ["name"] = "Script", ["role"] = "view" },
                _ => new JsonObject { ["role"] = "view" },
            }, Stop));
        Assert.Equal(HttpStatusCode.NotFound, asked.StatusCode);
    }

    [Fact]
    public async Task Two_households_keep_notes_of_the_same_name_apart()
    {
        var (a, b) = (await factory.NewHousehold(), await factory.NewHousehold());
        (await PutNote(a.Client, "plan.md", "A's"u8.ToArray())).EnsureSuccessStatusCode();
        (await PutNote(b.Client, "plan.md", "B's plan"u8.ToArray())).EnsureSuccessStatusCode();
        Assert.Equal("A's", await a.Client.GetStringAsync("notes/plan.md", Stop));
        Assert.Equal("B's plan", await b.Client.GetStringAsync("notes/plan.md", Stop));
        Assert.Equal(3, (int)Assert.Single((await a.Client.GetFromJsonAsync<JsonArray>("notes", Stop))!)!["size"]!);

        Assert.Equal(HttpStatusCode.NoContent, (await b.Client.DeleteAsync("notes/plan.md", Stop)).StatusCode);
        Assert.Equal("A's", await a.Client.GetStringAsync("notes/plan.md", Stop));
    }

    [Fact]
    public async Task Losing_permission_to_edit_is_explained()
    {
        var home = await factory.NewHousehold();
        var things = await Furnish(home, home.Owner);
        var viewer = await factory.Join(home.Group, GroupRole.View);
        var response = await viewer.PutAsJsonAsync($"options/{things.Option}", Sample("options.json")[0], Stop);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = (await response.Content.ReadFromJsonAsync<ProblemDetails>(Stop))!;
        Assert.Equal("You can look at this kitchen, but not change it.", problem.Detail);
    }

    [Fact]
    public async Task A_group_can_keep_200_MB_of_notes()
    {
        await using var small = new KitchenFactory { Settings = { ["Limits:NotesPerGroup"] = "1000" } };
        var (home, other) = (await small.NewHousehold(), await small.NewHousehold());
        Assert.Equal(HttpStatusCode.OK, (await PutNote(home.Client, "a.png", new byte[600])).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutNote(home.Client, "b.png", new byte[300])).StatusCode);

        var refused = await PutNote(home.Client, "c.png", new byte[200]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        Assert.Equal("This group's notes and photos are full. Delete some first.",
            (await refused.Content.ReadFromJsonAsync<ProblemDetails>(Stop))!.Detail);
        Assert.Equal(HttpStatusCode.NotFound, (await home.Client.GetAsync("notes/c.png", Stop)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await PutNote(home.Client, "a.png", new byte[650])).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutNote(other.Client, "c.png", new byte[1000])).StatusCode);
    }

    [Fact]
    public async Task Notes_sent_together_cannot_pass_the_limit()
    {
        await using var small = new KitchenFactory { Settings = { ["Limits:NotesPerGroup"] = "1000" } };
        var home = await small.NewHousehold();
        var sent = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => PutNote(home.Client, $"{i}.png", new byte[400])));
        Assert.Equal(2, sent.Count(response => response.StatusCode == HttpStatusCode.OK));
    }

    [Fact]
    public async Task Product_links_are_limited_to_30_a_minute()
    {
        var home = await factory.NewHousehold();
        var other = await factory.Join(home.Group, GroupRole.Edit);
        static async Task<HttpStatusCode> Read(HttpClient client) =>
            (await client.PostAsJsonAsync("products/read", new JsonObject { ["text"] = "£59" }, Stop)).StatusCode;

        for (var i = 0; i < 30; i++) Assert.Equal(HttpStatusCode.OK, await Read(home.Client));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Read(home.Client));
        Assert.Equal(HttpStatusCode.OK, await Read(other));
    }
}
