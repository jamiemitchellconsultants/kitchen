using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using static Kitchen.Api.Tests.AccessTests;

namespace Kitchen.Api.Tests;

/// <summary>Adding a room from a scan, and updating it from a corrected one. What was added in Kitchen stays.</summary>
public class ScanTests(KitchenFactory factory) : IClassFixture<KitchenFactory>
{
    private const string Taken = "This id is taken.";
    private const string Full = "This group has 50 rooms, and can't have more. Delete a room first.";

    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;

    private static Opening Door(int wall, int offset, int width, DoorHinge? hinge = null) =>
        new(OpeningKind.Door, wall, offset, width, 1981, 0, hinge);

    private static Room Kept(params Opening[] openings) =>
        new("Kitchen", RoomSource.Measured, 2400, [new(0, 0), new(4200, 0), new(4200, 3000), new(0, 3000)], openings,
            [new(ServiceKind.Water, 2100, 0, 400), new(ServiceKind.Gas, 4200, 1500, 300)]);

    private static ScannedRoom Scanned(params Opening[] openings) =>
        new("Corrected", 2385, [new(0, 0), new(4250, 0), new(4250, 3010), new(0, 3010)], openings);

    private static DoorHinge?[] Hinges(Room kept, ScannedRoom scan) => [.. Scans.Merge(kept, scan).Openings.Select(opening => opening.Hinge)];

    [Fact]
    public void Services_and_source_stay_and_the_rest_comes_from_the_scan()
    {
        var (kept, scan) = (Kept(Door(2, 300, 800)), Scanned(new Opening(OpeningKind.Window, 0, 1500, 1210, 1050, 1040), Door(1, 100, 838)));
        var merged = Scans.Merge(kept, scan);
        Assert.Equal((kept.Source, scan.Name, scan.CeilingHeight), (merged.Source, merged.Name, merged.CeilingHeight));
        Assert.Equal(kept.Services, merged.Services);
        Assert.Equal(scan.Corners, merged.Corners);
        Assert.Equal(scan.Openings, merged.Openings);
    }

    [Theory]
    [InlineData(350, 800)]
    [InlineData(1099, 800)]
    [InlineData(0, 301)]
    [InlineData(500, 100)]
    public void A_door_keeps_its_hinge_if_it_still_overlaps_on_its_wall(int offset, int width)
    {
        var merged = Scans.Merge(Kept(Door(2, 300, 800, DoorHinge.Left)), Scanned(Door(2, offset, width)));
        Assert.Equal(Door(2, offset, width, DoorHinge.Left), Assert.Single(merged.Openings));
    }

    [Theory]
    [InlineData(2, 1100)]
    [InlineData(2, 2000)]
    [InlineData(1, 300)]
    [InlineData(3, 350)]
    public void A_door_that_moved_away_or_to_another_wall_has_no_hinge(int wall, int offset) =>
        Assert.Equal([null], Hinges(Kept(Door(2, 300, 800, DoorHinge.Left)), Scanned(Door(wall, offset, 800))));

    [Fact]
    public void Of_two_doors_on_a_wall_each_keeps_its_own_hinge()
    {
        var kept = Kept(Door(2, 300, 800, DoorHinge.Left), Door(2, 1200, 800, DoorHinge.Right));
        // Each new door reaches into where the other was, and they needn't be listed in the same order.
        Assert.Equal([DoorHinge.Left, DoorHinge.Right], Hinges(kept, Scanned(Door(2, 450, 800), Door(2, 1260, 800))));
        Assert.Equal([DoorHinge.Right, DoorHinge.Left], Hinges(kept, Scanned(Door(2, 1050, 800), Door(2, 240, 800))));
        // Two where there was one: the hinge goes to the one that is more in its place.
        Assert.Equal([null, DoorHinge.Left], Hinges(Kept(Door(2, 300, 800, DoorHinge.Left)), Scanned(Door(2, 0, 500), Door(2, 510, 800))));
        // One where there were two.
        Assert.Equal([DoorHinge.Right], Hinges(kept, Scanned(Door(2, 900, 800))));
    }

    [Fact]
    public void A_door_does_not_get_the_hinge_of_one_that_it_is_less_in_place_of()
    {
        // It is the first door, which has no hinge. The second is gone.
        var kept = Kept(Door(2, 300, 800), Door(2, 1200, 800, DoorHinge.Right));
        Assert.Equal([null], Hinges(kept, Scanned(Door(2, 450, 800))));
    }

    [Fact]
    public void Only_a_door_gets_a_hinge_and_only_from_a_door()
    {
        var window = new Opening(OpeningKind.Window, 2, 300, 800, 400, 2000, DoorHinge.Right);
        Assert.Equal([null], Hinges(Kept(Door(2, 300, 800, DoorHinge.Left)), Scanned(Door(2, 300, 800) with { Kind = OpeningKind.Opening })));
        Assert.Equal([null], Hinges(Kept(window), Scanned(Door(2, 300, 800))));
        Assert.Equal([null, DoorHinge.Left],
            Hinges(Kept(window, Door(2, 300, 800, DoorHinge.Left)), Scanned(window with { Hinge = null }, Door(2, 320, 800))));
    }

    [Fact]
    public void Kitchens_hinge_wins_over_the_phones_also_when_it_has_none()
    {
        var kept = Kept(Door(2, 300, 800, DoorHinge.Left), Door(1, 300, 800));
        // The last door is new to Kitchen.
        Assert.Equal([DoorHinge.Left, null, DoorHinge.Right], Hinges(kept,
            Scanned(Door(2, 300, 800, DoorHinge.Right), Door(1, 300, 800, DoorHinge.Right), Door(0, 300, 800, DoorHinge.Right))));
    }

    /// <summary>The sample room after correcting: wider and lower, with its door moved by 50 mm. A scan has no hinges.</summary>
    private static JsonNode Scan(JsonNode? seen)
    {
        var room = Sample("room.json");
        var scan = new JsonObject
        {
            ["name"] = "Corrected", ["ceilingHeight"] = 2385, ["corners"] = room["corners"]!.DeepClone(), ["openings"] = room["openings"]!.DeepClone(),
        };
        foreach (var corner in new[] { 1, 2 }) scan["corners"]![corner]!["x"] = 4250;
        scan["openings"]![1]!["offset"] = 2550;
        scan["openings"]![1]!.AsObject().Remove("hinge");
        if (seen is not null) scan["seen"] = seen.DeepClone();
        return scan;
    }

    /// <summary>What the sample room becomes when that scan is taken in.</summary>
    private static JsonNode Updated()
    {
        var (room, scan) = (Sample("room.json"), Scan(null));
        foreach (var name in new[] { "name", "ceilingHeight", "corners", "openings" }) room[name] = scan[name]!.DeepClone();
        room["openings"]![1]!["hinge"] = "left";
        return room;
    }

    private HttpClient Scanner(Household home) => KitchenFactory.Inside(home.Group, factory.Agent(home.Owner, "kitchen:rooms"));

    private static Task<HttpResponseMessage> Update(HttpClient client, Guid room, JsonNode? seen) =>
        client.PutAsJsonAsync($"rooms/{room}/scan", Scan(seen), Stop);

    private static Task<HttpResponseMessage> AddAs(HttpClient client, Guid id, JsonNode? room = null) =>
        client.PostAsJsonAsync($"rooms?id={id}", room ?? Sample("room.json"), Stop);

    private static async Task<JsonNode> Room(HttpClient client, Guid id) => (await client.GetFromJsonAsync<JsonNode>($"rooms/{id}", Stop))!;

    private static async Task<JsonNode> Saved(HttpStatusCode expected, Task<HttpResponseMessage> asked)
    {
        var response = await asked;
        Assert.True(expected == response.StatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(Stop)}");
        return (await response.Content.ReadFromJsonAsync<JsonNode>(Stop))!;
    }

    private static void Same(JsonNode expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"Expected {expected.ToJsonString()}\nbut got {actual.ToJsonString()}");

    /// <summary>Says when the room was changed, exactly as the room itself does, and leaves it as it was.</summary>
    private static async Task Asks(HttpClient client, Guid id, Func<Task<HttpResponseMessage>> ask)
    {
        var before = await Room(client, id);
        var answer = await Saved(HttpStatusCode.Conflict, ask());
        Assert.Equal(("changed", (string?)before["updatedAt"]), ((string?)answer["code"], (string?)answer["changedAt"]));
        Assert.NotNull((string?)answer["detail"]);
        Same(before, await Room(client, id));
    }

    [Fact]
    public async Task Updating_keeps_services_hinges_and_designs()
    {
        var home = await factory.NewHousehold();
        var (things, others) = (await Furnish(home, home.Owner), await Furnish(home, home.Owner));
        await Add(home.Client, $"rooms/{things.Room}/options", Sample("options.json")[1]!);
        Task<List<string>> Rows(string table, string where, Guid id) =>
            factory.Read<string>($"select concat_ws(' ', id, updated_at, document) from {table} where {where} = $1 order by id", id);
        var (designs, asSent) = (await Rows("options", "room_id", things.Room), await home.Client.GetStringAsync($"rooms/{things.Room}/options", Stop));
        var other = await Rows("rooms", "id", others.Room);
        Assert.Equal(2, designs.Count);

        var before = await Room(home.Client, things.Room);
        var saved = await Saved(HttpStatusCode.OK, Update(Scanner(home), things.Room, before["updatedAt"]));
        Same(Updated(), saved["room"]!);
        Assert.Equal(things.Room, (Guid)saved["id"]!);
        Assert.NotEqual((string?)before["updatedAt"], (string?)saved["updatedAt"]);
        Same(saved, await Room(home.Client, things.Room));

        Assert.Equal(designs, await Rows("options", "room_id", things.Room));
        Assert.Equal(asSent, await home.Client.GetStringAsync($"rooms/{things.Room}/options", Stop));
        Assert.Equal(other, await Rows("rooms", "id", others.Room));
    }

    /// <summary>All of it as the phone, the planner and the others in the group do it, each with a token of their own.</summary>
    [Fact]
    public async Task From_the_phone_to_the_planner_and_back()
    {
        var (home, strangers) = (await factory.NewHousehold(), await factory.NewHousehold());
        var viewer = Guid.NewGuid();
        await factory.AddMember(home.Group, viewer, GroupRole.View);
        HttpClient With(Guid person, string scope) => KitchenFactory.Inside(home.Group, factory.Agent(person, scope));
        var (phone, planner) = (Scanner(home), With(home.Owner, "kitchen:all"));

        // The phone finds the group, and sends the room twice, because the first answer was lost.
        var groups = (await factory.Agent(home.Owner, "kitchen:rooms").GetFromJsonAsync<JsonNode>("/api/me", Stop))!["groups"]!.AsArray();
        Assert.Equal((home.Group, "owner"), ((Guid)Assert.Single(groups)!["id"]!, (string?)groups[0]!["role"]));
        var id = Guid.NewGuid();
        await Saved(HttpStatusCode.Created, AddAs(phone, id));
        var sent = await Saved(HttpStatusCode.OK, AddAs(phone, id));

        // The group sees it. Nobody else does, and no other agent can add one.
        Same(sent, await Room(With(viewer, "kitchen:view"), id));
        Assert.Equal(HttpStatusCode.NotFound, (await With(strangers.Owner, "kitchen:all").GetAsync($"rooms/{id}", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AddAs(With(home.Owner, "kitchen:edit"), Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AddAs(With(viewer, "kitchen:rooms"), Guid.NewGuid())).StatusCode);

        // Someone works on it in the planner.
        await Saved(HttpStatusCode.Created, planner.PostAsJsonAsync($"rooms/{id}/options", Sample("options.json")[0]!, Stop));
        var designs = await planner.GetStringAsync($"rooms/{id}/options", Stop);
        var changed = sent["room"]!.DeepClone();
        changed["services"]!.AsArray().Add(new JsonObject { ["kind"] = "gas", ["x"] = 0, ["y"] = 900, ["height"] = 200 });
        changed["openings"]![1]!["hinge"] = "right";
        await Saved(HttpStatusCode.OK, planner.PutAsJsonAsync($"rooms/{id}", changed, Stop));

        // The phone sends a correction, is asked, and updates.
        await Asks(planner, id, () => Update(phone, id, sent["updatedAt"]));
        var saved = await Saved(HttpStatusCode.OK, Update(phone, id, (await Room(phone, id))["updatedAt"]));
        var expected = Updated();
        expected["services"] = changed["services"]!.DeepClone();
        expected["openings"]![1]!["hinge"] = "right";
        Same(expected, saved["room"]!);
        Same(saved, await Room(planner, id));
        Assert.Equal(designs, await planner.GetStringAsync($"rooms/{id}/options", Stop));
        Assert.Single((await planner.GetFromJsonAsync<JsonArray>("rooms", Stop))!);
    }

    [Fact]
    public async Task A_room_changed_since_is_not_replaced()
    {
        var home = await factory.NewHousehold();
        var (scanner, id) = (Scanner(home), Guid.NewGuid());
        var seen = (await Saved(HttpStatusCode.Created, AddAs(scanner, id)))["updatedAt"]!;
        var changed = Sample("room.json");
        changed["services"]!.AsArray().Add(new JsonObject { ["kind"] = "gas", ["x"] = 0, ["y"] = 900, ["height"] = 200 });
        changed["openings"]![1]!["hinge"] = "right";
        await Saved(HttpStatusCode.OK, home.Client.PutAsJsonAsync($"rooms/{id}", changed, Stop));

        await Asks(home.Client, id, () => Update(scanner, id, seen));
        var told = (await Saved(HttpStatusCode.Conflict, Update(scanner, id, seen)))["changedAt"];
        var saved = await Saved(HttpStatusCode.OK, Update(scanner, id, told));
        // What was added in between stays too.
        Same(changed["services"]!, saved["room"]!["services"]!);
        Assert.Equal("right", (string?)saved["room"]!["openings"]![1]!["hinge"]);
        // The answer's own time is the one to send next.
        await Saved(HttpStatusCode.OK, Update(scanner, id, saved["updatedAt"]));
    }

    [Fact]
    public async Task Without_the_time_it_was_seen_it_asks()
    {
        var home = await factory.NewHousehold();
        var id = await Add(home.Client, "rooms", Sample("room.json"));
        await Asks(home.Client, id, () => Update(Scanner(home), id, null));
        var scan = Scan(null);
        scan["seen"] = null;
        await Asks(home.Client, id, () => Scanner(home).PutAsJsonAsync($"rooms/{id}/scan", scan, Stop));
    }

    [Theory]
    [InlineData("2027-01-02 10:00:00.123456+00", "2027-01-02T10:00:00.123457Z", "2027-01-02T10:00:00.123Z")]
    [InlineData("2027-01-02 10:00:00.1+00", "2027-01-02T10:00:00.100001Z", "2027-01-02T10:00:00Z")]
    [InlineData("2027-07-02 10:00:00+00", "2027-07-02T09:59:59.999999Z", "2027-07-02T10:00:00+01:00")]
    public async Task The_time_it_was_seen_is_compared_to_the_last_digit(string changed, params string[] near)
    {
        var home = await factory.NewHousehold();
        var id = await Add(home.Client, "rooms", Sample("room.json"));
        await factory.Run($"update rooms set updated_at = '{changed}' where id = $1", id);
        foreach (var other in near) await Asks(home.Client, id, () => Update(Scanner(home), id, other));
        await Saved(HttpStatusCode.OK, Update(Scanner(home), id, (await Room(home.Client, id))["updatedAt"]));
    }

    [Fact]
    public async Task A_room_that_would_not_be_valid_with_what_it_keeps_is_not_saved()
    {
        var home = await factory.NewHousehold();
        var id = await Add(home.Client, "rooms", Sample("room.json"));
        // As if the rules had been looser when it was saved.
        await factory.Run("update rooms set document = jsonb_set(document, '{services,0,height}', '-1') where id = $1", id);
        var before = await Room(home.Client, id);
        foreach (var seen in new[] { before["updatedAt"], null })
            Assert.Contains("services[0].height", (await Saved(HttpStatusCode.BadRequest, Update(Scanner(home), id, seen))).ToJsonString());
        Same(before, await Room(home.Client, id));
    }

    [Fact]
    public async Task Of_two_updates_at_once_one_is_told()
    {
        var home = await factory.NewHousehold();
        var id = await Add(home.Client, "rooms", Sample("room.json"));
        var (scanner, seen) = (Scanner(home), (await Room(home.Client, id))["updatedAt"]!);
        var lower = Scan(seen);
        lower["ceilingHeight"] = 2380;
        var answers = await Task.WhenAll(Update(scanner, id, seen), home.Client.PutAsJsonAsync($"rooms/{id}/scan", lower, Stop));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(answer => answer.StatusCode).Order());
        Assert.Equal((string?)(await Room(home.Client, id))["updatedAt"],
            (string?)(await Saved(HttpStatusCode.Conflict, Task.FromResult(answers.Single(answer => !answer.IsSuccessStatusCode))))["changedAt"]);
    }

    [Fact]
    public async Task An_update_sent_again_changes_nothing_more()
    {
        var home = await factory.NewHousehold();
        var (scanner, id) = (Scanner(home), (await Furnish(home, home.Owner)).Room);
        Task<List<string>> Everything() => factory.Read<string>("""
            select concat_ws(' ', id, updated_at, xmin, document) from rooms where id = $1
            union all select concat_ws(' ', id, updated_at, xmin, document) from options where room_id = $1
            """, id);
        var seen = (await Room(home.Client, id))["updatedAt"]!;
        var saved = await Saved(HttpStatusCode.OK, Update(scanner, id, seen));
        var before = await Everything();
        Assert.Equal(2, before.Count);

        // The first answer was lost, so the phone still has the old time, or none.
        foreach (var time in new[] { seen, null, saved["updatedAt"] }) Same(saved, await Saved(HttpStatusCode.OK, Update(scanner, id, time)));
        foreach (var answer in await Task.WhenAll(Update(scanner, id, seen), Update(home.Client, id, seen)))
            Same(saved, await Saved(HttpStatusCode.OK, Task.FromResult(answer)));
        Assert.Equal(before, await Everything());
    }

    [Fact]
    public async Task An_update_sent_again_after_a_change_asks_only_if_it_would_undo_something()
    {
        var home = await factory.NewHousehold();
        var (scanner, id) = (Scanner(home), await Add(home.Client, "rooms", Sample("room.json")));
        var seen = (await Room(home.Client, id))["updatedAt"]!;
        var theirs = (await Saved(HttpStatusCode.OK, Update(scanner, id, seen)))["room"]!.DeepClone();
        theirs["services"]!.AsArray().Add(new JsonObject { ["kind"] = "gas", ["x"] = 0, ["y"] = 900, ["height"] = 200 });
        theirs["openings"]![1]!["hinge"] = "right";
        var changed = await Saved(HttpStatusCode.OK, home.Client.PutAsJsonAsync($"rooms/{id}", theirs, Stop));
        Same(changed, await Saved(HttpStatusCode.OK, Update(scanner, id, seen)));
        Same(changed, await Room(home.Client, id));

        foreach (var corner in new[] { 1, 2 }) theirs["corners"]![corner]!["x"] = 4300;
        await Saved(HttpStatusCode.OK, home.Client.PutAsJsonAsync($"rooms/{id}", theirs, Stop));
        await Asks(home.Client, id, () => Update(scanner, id, seen));
    }

    [Fact]
    public async Task The_same_update_saved_while_one_waits_is_not_saved_twice()
    {
        var home = await factory.NewHousehold();
        var id = await Add(home.Client, "rooms", Sample("room.json"));
        var seen = (await Room(home.Client, id))["updatedAt"];
        var answer = await Saved(HttpStatusCode.OK, factory.AskDuring(
            $"update rooms set document = '{Updated().ToJsonString()}', updated_at = now() where id = '{id}'", () => Update(Scanner(home), id, seen)));
        Assert.NotEqual((string?)seen, (string?)answer["updatedAt"]);
        Same(await Room(home.Client, id), answer);
    }

    [Fact]
    public async Task A_change_saved_while_an_update_waits_is_not_replaced()
    {
        var home = await factory.NewHousehold();
        var id = await Add(home.Client, "rooms", Sample("room.json"));
        var seen = (await Room(home.Client, id))["updatedAt"];
        var answer = await Saved(HttpStatusCode.Conflict, factory.AskDuring(
            $$"""update rooms set document = document || '{"name": "Theirs"}', updated_at = now() where id = '{{id}}'""",
            () => Update(Scanner(home), id, seen)));
        var now = await Room(home.Client, id);
        Assert.Equal(("Theirs", (string?)now["updatedAt"]), ((string?)now["room"]!["name"], (string?)answer["changedAt"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Each_change_has_a_later_time_even_if_the_clock_was_put_back(bool fromAScan)
    {
        var home = await factory.NewHousehold();
        var id = await Add(home.Client, "rooms", Sample("room.json"));
        await factory.Run("update rooms set updated_at = now() + interval '1 hour' where id = $1", id);
        var before = (await Room(home.Client, id))["updatedAt"]!;
        var saved = await Saved(HttpStatusCode.OK, fromAScan ? Update(Scanner(home), id, before)
            : home.Client.PutAsJsonAsync($"rooms/{id}", Sample("room.json"), Stop));
        Assert.True((DateTime)saved["updatedAt"]! > (DateTime)before, $"{saved["updatedAt"]} is not after {before}.");
    }

    [Fact]
    public async Task Sending_a_new_room_again_gives_the_same_one()
    {
        var home = await factory.NewHousehold();
        var (scanner, id) = (Scanner(home), Guid.NewGuid());
        var first = await AddAs(scanner, id);
        var saved = await Saved(HttpStatusCode.Created, Task.FromResult(first));
        Assert.Equal((id, $"/api/groups/{home.Group}/rooms/{id}"), ((Guid)saved["id"]!, first.Headers.Location!.ToString()));
        Same(Sample("room.json"), saved["room"]!);
        Same(saved, await Saved(HttpStatusCode.OK, AddAs(scanner, id)));
        // The same content, written another way.
        var reordered = new JsonObject(Sample("room.json").AsObject().Reverse().Select(field => KeyValuePair.Create(field.Key, field.Value?.DeepClone())));
        reordered["openings"]![0]!["hinge"] = null;
        Same(saved, await Saved(HttpStatusCode.OK, AddAs(scanner, id, reordered)));
        Assert.Single((await home.Client.GetFromJsonAsync<JsonArray>("rooms", Stop))!);

        // With anything else in it, it is another room.
        var other = Sample("room.json");
        other["ceilingHeight"] = 2401;
        Assert.Equal(Taken, (string?)(await Saved(HttpStatusCode.Conflict, AddAs(scanner, id, other)))["detail"]);
        Same(saved, await Room(home.Client, id));

        var together = Guid.NewGuid();
        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => AddAs(scanner, together)));
        Assert.Equal((1, 9), (answers.Count(answer => answer.StatusCode == HttpStatusCode.Created), answers.Count(answer => answer.StatusCode == HttpStatusCode.OK)));
        var room = await Room(home.Client, together);
        foreach (var answer in answers) Same(room, (await answer.Content.ReadFromJsonAsync<JsonNode>(Stop))!);
        Assert.Equal(2, (await home.Client.GetFromJsonAsync<JsonArray>("rooms", Stop))!.Count);
    }

    /// <summary>Copies a room until the group has this many.</summary>
    private Task FillUp(Household home, Guid room, int rooms) => factory.Run("""
        insert into rooms (id, group_id, document) select gen_random_uuid(), group_id, document
        from rooms, generate_series(1, $2 - (select count(*)::int from rooms where group_id = $3)) where id = $1
        """, room, rooms, home.Group);

    [Fact]
    public async Task A_group_can_have_50_rooms_whoever_chose_their_ids()
    {
        var home = await factory.NewHousehold();
        var (scanner, id) = (Scanner(home), Guid.NewGuid());
        await Saved(HttpStatusCode.Created, AddAs(scanner, id));
        await FillUp(home, id, 48);
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => i % 2 == 0
            ? AddAs(scanner, Guid.NewGuid()) : home.Client.PostAsJsonAsync("rooms", Sample("room.json"), Stop)));
        Assert.Equal(2, answers.Count(answer => answer.StatusCode == HttpStatusCode.Created));
        foreach (var answer in answers.Where(answer => !answer.IsSuccessStatusCode))
            Assert.Equal(Full, (string?)(await Saved(HttpStatusCode.Conflict, Task.FromResult(answer)))["detail"]);

        var refused = Guid.NewGuid();
        Assert.Equal(Full, (string?)(await Saved(HttpStatusCode.Conflict, AddAs(scanner, refused)))["detail"]);
        Assert.Equal(HttpStatusCode.NotFound, (await scanner.GetAsync($"rooms/{refused}", Stop)).StatusCode);
        // One that is there already is no more than there was.
        Same(await Room(home.Client, id), await Saved(HttpStatusCode.OK, AddAs(scanner, id)));
        Assert.Equal(50, (await home.Client.GetFromJsonAsync<JsonArray>("rooms", Stop))!.Count);
        // The 50th itself may have an id of its own.
        (await home.Client.DeleteAsync($"rooms/{id}", Stop)).EnsureSuccessStatusCode();
        await Saved(HttpStatusCode.Created, AddAs(scanner, refused));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_id_in_use_elsewhere_tells_nothing(bool full)
    {
        var (home, other) = (await factory.NewHousehold(), await factory.NewHousehold());
        var (theirs, ours) = (await Add(other.Client, "rooms", Sample("room.json")), await Add(home.Client, "rooms", Named("Ours")));
        if (full) await FillUp(home, ours, 50);
        var before = await Room(other.Client, theirs);
        static JsonNode But(JsonNode answer)
        {
            // It differs for every request.
            answer.AsObject().Remove("traceId");
            return answer;
        }
        var taken = But(await Saved(HttpStatusCode.Conflict, AddAs(Scanner(home), ours)));
        Assert.Equal(Taken, (string?)taken["detail"]);
        // The same as what is there, and not.
        foreach (var room in new[] { Sample("room.json"), Named("Mine now") })
            Same(taken, But(await Saved(HttpStatusCode.Conflict, AddAs(Scanner(home), theirs, room))));
        Assert.Equal(HttpStatusCode.NotFound, (await Update(Scanner(home), theirs, before["updatedAt"])).StatusCode);

        Same(before, await Room(other.Client, theirs));
        Assert.DoesNotContain(await factory.Read<Guid>("select id from rooms where group_id = $1", home.Group), id => id == theirs);

        static JsonNode Named(string name)
        {
            var room = Sample("room.json");
            room["name"] = name;
            return room;
        }
    }

    [Fact]
    public async Task An_id_that_another_group_is_just_using_is_taken()
    {
        var (home, other, id) = (await factory.NewHousehold(), await factory.NewHousehold(), Guid.NewGuid());
        var answer = await Saved(HttpStatusCode.Conflict, factory.AskDuring(
            $"insert into rooms (id, group_id, document) values ('{id}', '{other.Group}', '{Sample("room.json").ToJsonString()}')",
            () => AddAs(Scanner(home), id)));
        Assert.Equal(Taken, (string?)answer["detail"]);
    }

    [Fact]
    public async Task A_deleted_room_does_not_come_back()
    {
        var home = await factory.NewHousehold();
        var (deleted, going) = (await Add(home.Client, "rooms", Sample("room.json")), await Add(home.Client, "rooms", Sample("room.json")));
        var (seen, seenToo) = ((await Room(home.Client, deleted))["updatedAt"], (await Room(home.Client, going))["updatedAt"]);
        (await home.Client.DeleteAsync($"rooms/{deleted}", Stop)).EnsureSuccessStatusCode();
        foreach (var time in new[] { seen, null }) Assert.Equal(HttpStatusCode.NotFound, (await Update(Scanner(home), deleted, time)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.AskDuring($"delete from rooms where id = '{going}'",
            () => Update(Scanner(home), going, seenToo))).StatusCode);
        Assert.Empty((await home.Client.GetFromJsonAsync<JsonArray>("rooms", Stop))!);
    }

    [Theory]
    [InlineData("name", "\"a\\u0000b\"", null)]
    [InlineData("name", "\"\"", "name")]
    [InlineData("name", null, "name")]
    [InlineData("openings", "[null]", "openings")]
    [InlineData("openings", """[{ "kind": "door", "wall": 2, "offset": 4000, "width": 838, "height": 1981, "sill": 0 }]""", "openings[0].width")]
    [InlineData("corners", "[null, null, null]", "corners")]
    [InlineData("corners", """[{ "x": 0, "y": 0 }, { "x": 1, "y": 0 }]""", "corners")]
    [InlineData("seen", "\"yesterday\"", "seen")]
    [InlineData("services", "[]", "services")]
    [InlineData("source", "\"sample\"", "source")]
    public async Task A_bad_scan_changes_nothing_and_is_told_why(string field, string? value, string? named)
    {
        var home = await factory.NewHousehold();
        var id = await Add(home.Client, "rooms", Sample("room.json"));
        var before = await Room(home.Client, id);
        var scan = Scan(before["updatedAt"]);
        if (value is null) scan.AsObject().Remove(field);
        else scan[field] = JsonNode.Parse(value);
        var answer = await Saved(HttpStatusCode.BadRequest, Scanner(home).PutAsJsonAsync($"rooms/{id}/scan", scan, Stop));
        if (named is not null) Assert.Contains(named, answer.ToJsonString());
        Same(before, await Room(home.Client, id));
    }
}
