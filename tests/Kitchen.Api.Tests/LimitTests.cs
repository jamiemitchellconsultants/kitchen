using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using static Kitchen.Api.Tests.AccessTests;

namespace Kitchen.Api.Tests;

/// <summary>How much can be sent at once, and kept. Runs the real API on the web server that it has when it is live.</summary>
public class LimitTests : IAsyncLifetime
{
    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;
    private readonly KitchenFactory factory = new();

    public ValueTask InitializeAsync()
    {
        // The test server doesn't limit what it is sent.
        factory.UseKestrel(0);
        factory.StartServer();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => factory.DisposeAsync();

    private static async Task<string?> Why(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Stop))!.Detail;

    private static async Task Full(string why, Task<HttpResponseMessage> asked)
    {
        var response = await asked;
        Assert.Equal((HttpStatusCode.Conflict, why), (response.StatusCode, await Why(response)));
    }

    /// <summary>Sends something of this size. Without its length, only reading it tells how long it is.</summary>
    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string field, int size, bool saysLength)
    {
        var request = new HttpRequestMessage(method, path)
        {
            Content = new ByteArrayContent(Encoding.ASCII.GetBytes($"{{\"{field}\":\"{new string('x', size - field.Length - 7)}\"}}")),
        };
        request.Content.Headers.ContentType = new("application/json");
        // So that the answer is read even if the server stops reading first.
        request.Headers.ExpectContinue = true;
        if (!saysLength) request.Headers.TransferEncodingChunked = true;
        return await client.SendAsync(request, Stop);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task What_is_sent_has_a_limit(bool saysLength, bool tooBig)
    {
        var home = await factory.NewHousehold();
        (HttpClient Client, HttpMethod Method, string Path, string Field, int Limit, string Words)[] all =
        [
            (factory.Nobody(), HttpMethod.Post, "/api/invitations/look", "token", 8 * 1024, "8 KB"),
            (factory.As(home.Owner), HttpMethod.Post, "/api/invitations/accept", "token", 8 * 1024, "8 KB"),
            (home.Client, HttpMethod.Post, "rooms", "name", 2 * 1024 * 1024, "2 MB"),
            (home.Client, HttpMethod.Put, "notes/plan.json?title=Plan&section=notes", "name", 20 * 1024 * 1024, "20 MB"),
        ];
        foreach (var (client, method, path, field, limit, words) in all)
        {
            // Without a length, what the web server counts includes how long each part is.
            var response = await Send(client, method, path, field, tooBig ? limit + 1 : saysLength ? limit : limit * 9 / 10, saysLength);
            if (!tooBig) Assert.NotEqual((path, HttpStatusCode.RequestEntityTooLarge), (path, response.StatusCode));
            else
            {
                Assert.Equal((path, HttpStatusCode.RequestEntityTooLarge), (path, response.StatusCode));
                Assert.Equal($"That's too big to send. The most is {words}.", await Why(response));
            }
        }
    }

    /// <summary>Asks 8 times at once when there is room for 2 more.</summary>
    private static async Task OnlyTwo(string why, Func<Task<HttpResponseMessage>> add)
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => add()));
        Assert.Equal(2, answers.Count(answer => answer.IsSuccessStatusCode));
        Assert.All(answers.Where(answer => !answer.IsSuccessStatusCode), answer => Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode));
        await Full(why, add());
    }

    [Fact]
    public async Task A_group_can_have_50_rooms()
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var first = (await Furnish(home, home.Owner)).Room;
        await factory.Run("insert into rooms (id, group_id, document) select gen_random_uuid(), $1, document from rooms, generate_series(1, 47) where id = $2",
            home.Group, first);
        await OnlyTwo("This group has 50 rooms, and can't have more. Delete a room first.",
            () => home.Client.PostAsJsonAsync("rooms", Sample("room.json"), Stop));
        Assert.Equal(HttpStatusCode.Created, (await other.Client.PostAsJsonAsync("rooms", Sample("room.json"), Stop)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_room_can_have_200_designs_copies_included(bool copies)
    {
        var home = await factory.NewHousehold();
        var (things, others) = (await Furnish(home, home.Owner), await Furnish(home, await NewEditor(home)));
        await factory.Run("insert into options (id, room_id, document) select gen_random_uuid(), room_id, document from options, generate_series(1, 197) where id = $1",
            things.Option);
        await OnlyTwo("This room has 200 designs, and can't have more. Delete a design first.", () => copies
            ? home.Client.PostAsJsonAsync($"options/{things.Option}/copy", new JsonObject { ["name"] = "Copy" }, Stop)
            : home.Client.PostAsJsonAsync($"rooms/{things.Room}/options", Sample("options.json")[0], Stop));
        Assert.Equal(200, (await home.Client.GetFromJsonAsync<JsonArray>($"rooms/{things.Room}/options", Stop))!.Count);
        Assert.Equal(HttpStatusCode.Created,
            (await home.Client.PostAsJsonAsync($"rooms/{others.Room}/options", Sample("options.json")[0], Stop)).StatusCode);
    }

    private async Task<Guid> NewEditor(Household home)
    {
        var person = Guid.NewGuid();
        await factory.AddMember(home.Group, person, GroupRole.Edit);
        return person;
    }

    [Fact]
    public async Task A_group_can_have_1000_products()
    {
        var home = await factory.NewHousehold();
        var oven = JsonNode.Parse("""{"name":"Oven","kind":"appliance","model":"oven","width":594,"depth":548,"height":595}""");
        (await home.Client.PostAsJsonAsync("products", oven, Stop)).EnsureSuccessStatusCode();
        await factory.Run("insert into products (id, group_id, document) select gen_random_uuid(), $1, document from products, generate_series(1, 997) where group_id = $1",
            home.Group);
        await OnlyTwo("This group has 1,000 products, and can't have more. Delete a product first.",
            () => home.Client.PostAsJsonAsync("products", oven, Stop));
    }

    [Fact]
    public async Task A_group_can_have_1000_notes_and_change_them_all()
    {
        var home = await factory.NewHousehold();
        await factory.Run("""
            insert into notes (group_id, name, title, section, out_of_date, content)
            select $1, 'n' || i || '.md', 'Note', 'Notes', false, '\x01' from generate_series(1, 998) i
            """, home.Group);
        Task<HttpResponseMessage> Put(string name) =>
            home.Client.PutAsync($"notes/{name}.md?title=Note&section=notes", new ByteArrayContent([1]), Stop);
        await OnlyTwo("This group has 1,000 notes and photos, and can't have more. Delete one first.", () => Put($"{Guid.NewGuid():n}"));
        Assert.Equal(HttpStatusCode.OK, (await Put("n1")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_list_can_have_100_open_invitations(bool forAdmins)
    {
        // Its own database, because every other test shares the admins' list.
        await using var database = await EmptyDatabase.Create();
        await using var api = new KitchenFactory { Settings = { ["ConnectionStrings:Kitchen"] = database.Connection } };
        api.Settings.Remove("Limits:Invitations");
        var home = await api.NewHousehold();
        var (admin, adminClient) = await api.NewAdmin();
        // 98 that are open, and then some that have expired or been cancelled.
        await api.Run($"""
            insert into invitations (id, token_hash, label, group_id, role, created_by, expires_at, cancelled_at)
            select gen_random_uuid(), uuid_send(gen_random_uuid()), '', {(forAdmins ? "null, null" : $"'{home.Group}', 'view'")}, $1,
                now() + case when i between 99 and 110 then interval '-1 day' else interval '1 day' end, case when i > 110 then now() end
            from generate_series(1, 120) i
            """, forAdmins ? admin : home.Owner);
        var (client, list, body) = forAdmins ? (adminClient, "/api/admin/invitations", new JsonObject())
            : (home.Client, "invitations", new JsonObject { ["role"] = "view" });
        Task<HttpResponseMessage> Invite() => client.PostAsJsonAsync(list, body, Stop);

        await OnlyTwo("There are 100 invitations waiting, and there can't be more. Cancel one first.", Invite);
        var waiting = (await client.GetFromJsonAsync<JsonObject>(list, Stop))!["items"]!.AsArray();
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{list}/{waiting[0]!["id"]}", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Invite()).StatusCode);
        // The two lists are counted apart.
        if (forAdmins) Assert.Equal(HttpStatusCode.Created, (await home.Client.PostAsJsonAsync("invitations", new JsonObject { ["role"] = "view" }, Stop)).StatusCode);
    }

    /// <summary>A shop whose pages come only when the test says so.</summary>
    private sealed class SlowShop : HttpMessageHandler
    {
        public TaskCompletionSource Opens { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Asked;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Interlocked.Increment(ref Asked);
            await Opens.Task.WaitAsync(cancel);
            return new() { Content = new StringContent("<h1>Oven</h1>", Encoding.UTF8, "text/html"), RequestMessage = request };
        }
    }

    [Fact]
    public async Task Two_pages_are_read_at_once_and_one_for_each_person()
    {
        var shop = new SlowShop();
        await using var api = new KitchenFactory { Shops = shop };
        var people = new List<HttpClient>();
        for (var i = 0; i < 3; i++) people.Add((await api.NewHousehold()).Client);
        Task<HttpResponseMessage> Ask(HttpClient person) =>
            person.PostAsJsonAsync("products/read", new JsonObject { ["url"] = "https://shop.example/" }, Stop);
        async Task Fetching(int pages)
        {
            await KitchenFactory.Until(() => Task.FromResult(shop.Asked >= pages));
            await Task.Delay(300, Stop);
            Assert.Equal(pages, shop.Asked);
        }

        List<Task<HttpResponseMessage>> asked = [Ask(people[0]), Ask(people[0])];
        await Fetching(1);
        asked.AddRange([Ask(people[1]), Ask(people[2])]);
        await Fetching(2);
        shop.Opens.SetResult();
        Assert.All(await Task.WhenAll(asked), answer => Assert.Equal(HttpStatusCode.OK, answer.StatusCode));
    }

    private sealed class QuickShop : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent("<h1>Oven</h1>", Encoding.UTF8, "text/html"), RequestMessage = request });
    }

    [Fact]
    public async Task Links_sent_together_are_all_read_up_to_the_limit_for_a_minute()
    {
        await using var api = new KitchenFactory { Shops = new QuickShop() };
        var home = (await api.NewHousehold()).Client;
        var answers = await Task.WhenAll(Enumerable.Range(0, 31).Select(_ =>
            home.PostAsJsonAsync("products/read", new JsonObject { ["url"] = "https://shop.example/" }, Stop)));
        Assert.Equal(30, answers.Count(answer => answer.StatusCode == HttpStatusCode.OK));
        Assert.Single(answers, answer => answer.StatusCode == HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_character_that_cannot_be_kept_is_refused_wherever_it_is()
    {
        var home = await factory.NewHousehold();
        var things = await Furnish(home, home.Owner);
        var (_, admin) = await factory.NewAdmin();
        async Task Refused(HttpClient client, HttpMethod method, string path, JsonNode body, params string[] field)
        {
            var at = body;
            foreach (var name in field[..^1]) at = at is JsonArray list ? list[int.Parse(name)]! : at[name]!;
            at[field[^1]] = "a\0b";
            var answer = await client.SendAsync(new(method, path) { Content = JsonContent.Create(body) }, Stop);
            Assert.Equal((path, string.Join('.', field), HttpStatusCode.BadRequest), (path, string.Join('.', field), answer.StatusCode));
            Assert.NotNull(await Why(answer));
        }

        static JsonNode Room() => Sample("room.json");
        static JsonNode Design() => Sample("options.json")[0]!;
        static JsonNode Oven() => JsonNode.Parse("""{"name":"Oven","kind":"appliance","model":"oven","width":594,"depth":548,"height":595}""")!;
        static JsonNode Nothing() => new JsonObject();
        await Refused(home.Client, HttpMethod.Post, "rooms", Room(), "name");
        await Refused(home.Client, HttpMethod.Put, $"rooms/{things.Room}", Room(), "name");
        await Refused(home.Client, HttpMethod.Post, $"rooms/{things.Room}/options", Design(), "notes");
        await Refused(home.Client, HttpMethod.Put, $"options/{things.Option}", Design(), "name");
        await Refused(home.Client, HttpMethod.Put, $"options/{things.Option}", Design(), "placements", "0", "label");
        await Refused(home.Client, HttpMethod.Post, $"options/{things.Option}/copy", Nothing(), "name");
        await Refused(home.Client, HttpMethod.Post, "products", Oven(), "name");
        await Refused(home.Client, HttpMethod.Put, "", Nothing(), "name");
        await Refused(home.Client, HttpMethod.Post, "invitations", new JsonObject { ["role"] = "view" }, "label");
        await Refused(admin, HttpMethod.Post, "/api/admin/invitations", Nothing(), "label");
        var note = await home.Client.PutAsync("notes/a.md?title=a%00b&section=notes", new ByteArrayContent([1]), Stop);
        Assert.Equal(HttpStatusCode.BadRequest, note.StatusCode);
    }
}
