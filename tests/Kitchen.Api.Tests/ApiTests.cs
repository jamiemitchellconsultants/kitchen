using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace Kitchen.Api.Tests;

/// <summary>Runs the real API against the PostgreSQL in ConnectionStrings__Kitchen.</summary>
public class ApiTests(KitchenFactory factory) : IClassFixture<KitchenFactory>, IAsyncLifetime
{
    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;
    private HttpClient api = null!;

    public async ValueTask InitializeAsync() => api = (await factory.NewHousehold()).Client;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static JsonNode Sample(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", file)))!;

    private async Task<JsonNode> Post(string url, JsonNode body)
    {
        var response = await api.PostAsJsonAsync(url, body, Stop);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var saved = (await response.Content.ReadFromJsonAsync<JsonNode>(Stop))!;
        Assert.True(JsonNode.DeepEquals(saved, await api.GetFromJsonAsync<JsonNode>(response.Headers.Location, Stop)));
        return saved;
    }

    [Fact]
    public async Task Sample_room_and_options_survive_a_round_trip()
    {
        var room = await Post("rooms", Sample("room.json"));
        Assert.True(JsonNode.DeepEquals(Sample("room.json"), room["room"]));

        foreach (var option in Sample("options.json").AsArray())
        {
            var saved = await Post($"rooms/{room["id"]}/options", option!);
            Assert.True(JsonNode.DeepEquals(option, saved["option"]));
        }

        var options = await api.GetFromJsonAsync<JsonArray>($"rooms/{room["id"]}/options", Stop);
        Assert.Equal(2, options!.Count);
    }

    [Fact]
    public async Task Changing_a_copy_leaves_the_original_alone()
    {
        var room = await Post("rooms", Sample("room.json"));
        var original = await Post($"rooms/{room["id"]}/options", Sample("options.json")[0]!);
        var copy = await Post($"options/{original["id"]}/copy", new JsonObject { ["name"] = "Variation" });
        Assert.Equal("Variation", (string)copy["option"]!["name"]!);
        Assert.True(JsonNode.DeepEquals(original["option"]!["placements"], copy["option"]!["placements"]));

        var changed = copy["option"]!.DeepClone();
        changed["placements"] = new JsonArray();
        (await api.PutAsJsonAsync($"options/{copy["id"]}", changed, Stop)).EnsureSuccessStatusCode();

        var after = await api.GetFromJsonAsync<JsonNode>($"options/{original["id"]}", Stop);
        Assert.True(JsonNode.DeepEquals(original, after));
    }

    [Fact]
    public async Task Rooms_can_be_corrected_and_deleting_one_removes_its_options()
    {
        var room = await Post("rooms", Sample("room.json"));
        var option = await Post($"rooms/{room["id"]}/options", Sample("options.json")[0]!);

        var corrected = Sample("room.json");
        corrected["ceilingHeight"] = 2385;
        (await api.PutAsJsonAsync($"rooms/{room["id"]}", corrected, Stop)).EnsureSuccessStatusCode();
        var after = await api.GetFromJsonAsync<JsonNode>($"rooms/{room["id"]}", Stop);
        Assert.Equal(2385, (int)after!["room"]!["ceilingHeight"]!);

        Assert.Equal(HttpStatusCode.NoContent, (await api.DeleteAsync($"rooms/{room["id"]}", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync($"rooms/{room["id"]}", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync($"options/{option["id"]}", Stop)).StatusCode);
    }

    [Theory]
    [InlineData("\"ceilingHeight\": 2400", "\"ceilingHeight\": 0", "ceilingHeight")]
    [InlineData("\"ceilingHeight\": 2400", "\"ceilingHeight\": 2.4", "ceilingHeight")]
    [InlineData("\"ceilingHeight\": 2400", "\"cielingHeight\": 2400", "cielingHeight")]
    [InlineData("\"kind\": \"window\"", "\"kind\": \"hatch\"", "kind")]
    [InlineData("\"kind\": \"window\"", "\"kind\": \"door, window\"", "kind")]
    [InlineData("\"kind\": \"window\"", "\"kind\": \"1\"", "kind")]
    [InlineData("\"source\": \"sample\"", "\"source\": \"measured, scanned\"", "source")]
    [InlineData("\"services\": [", "\"services\": [ null,", "services")]
    public async Task Bad_rooms_are_refused_naming_the_field(string good, string bad, string field)
    {
        var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "samples", "room.json"), Stop);
        Assert.Contains(good, json);
        var response = await api.PostAsync("rooms",
            new StringContent(json.Replace(good, bad), Encoding.UTF8, "application/json"), Stop);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(field, await response.Content.ReadAsStringAsync(Stop));
    }

    [Fact]
    public async Task The_API_description_lists_the_names_that_can_be_used()
    {
        var schemas = (await api.GetFromJsonAsync<JsonObject>("/openapi/v1.json", Stop))!["components"]!["schemas"]!;
        Assert.Equal("""{"enum":["view","edit","owner"]}""", schemas["GroupRole"]!.ToJsonString());
        Assert.Equal("""{"enum":["left","right","both",null]}""", schemas["Placement"]!["properties"]!["hinge"]!.ToJsonString());
    }

    [Theory]
    [InlineData("left", HttpStatusCode.Created)]
    [InlineData("right", HttpStatusCode.Created)]
    [InlineData("top", HttpStatusCode.BadRequest)]
    public async Task A_room_can_say_which_side_its_door_is_hinged(string hinge, HttpStatusCode expected)
    {
        var room = Sample("room.json");
        room["openings"]![1]!["hinge"] = hinge;
        var response = await api.PostAsJsonAsync("rooms", room, Stop);
        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.Created) return;
        var saved = await response.Content.ReadFromJsonAsync<JsonNode>(Stop);
        Assert.True(JsonNode.DeepEquals(room, saved!["room"]));
    }

    [Fact]
    public async Task Options_saved_before_models_and_finishes_existed_still_work()
    {
        var old = Sample("options.json")[0]!;
        old.AsObject().Remove("finishes");
        foreach (var placement in old["placements"]!.AsArray()) placement!.AsObject().Remove("model");

        var room = await Post("rooms", Sample("room.json"));
        var saved = await Post($"rooms/{room["id"]}/options", old);
        Assert.True(JsonNode.DeepEquals(old, saved["option"]));
    }

    [Theory]
    [InlineData("hobInduction")]
    [InlineData("hobTwoBurner")]
    [InlineData("hobWok")]
    [InlineData("hobMixed")]
    [InlineData("fridgeFreezerSteel")]
    [InlineData("sinkUndermount")]
    [InlineData("boilerOnView")]
    [InlineData("hoodBox")]
    [InlineData("duct")]
    [InlineData("cutOut")]
    [InlineData("panel")]
    public async Task Each_way_to_draw_an_appliance_is_accepted(string model)
    {
        var option = Sample("options.json")[0]!;
        option["placements"]![0]!["model"] = model;
        var room = await Post("rooms", Sample("room.json"));
        var saved = await Post($"rooms/{room["id"]}/options", option);
        Assert.True(JsonNode.DeepEquals(option, saved["option"]));
    }

    [Theory]
    [InlineData(50, HttpStatusCode.Created)]
    [InlineData(0, HttpStatusCode.BadRequest)]
    public async Task A_cut_out_can_have_rounded_corners(int rounding, HttpStatusCode expected)
    {
        var option = Sample("options.json")[0]!;
        option["placements"]![0]!["model"] = "cutOut";
        option["placements"]![0]!["rounding"] = rounding;
        var room = await Post("rooms", Sample("room.json"));
        var response = await api.PostAsJsonAsync($"rooms/{room["id"]}/options", option, Stop);
        Assert.Equal(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Stop);
        Assert.Contains("rounding", body);
    }

    [Theory]
    [InlineData(100, HttpStatusCode.Created)]
    [InlineData(0, HttpStatusCode.BadRequest)]
    public async Task A_worktop_can_have_rounded_front_corners(int radius, HttpStatusCode expected)
    {
        var option = Sample("options.json")[0]!;
        option["placements"]![0]!["frontCorners"] = new JsonObject { ["left"] = radius };
        var room = await Post("rooms", Sample("room.json"));
        var response = await api.PostAsJsonAsync($"rooms/{room["id"]}/options", option, Stop);
        Assert.Equal(expected, response.StatusCode);
        Assert.Contains("frontCorners", await response.Content.ReadAsStringAsync(Stop));
    }

    [Fact]
    public async Task Gloss_fronts_without_handles_in_two_colours_are_accepted()
    {
        var option = Sample("options.json")[0]!;
        option["finishes"]!["wallDoors"] = "#ffffff";
        option["finishes"]!["sheen"] = "gloss";
        option["finishes"]!["handles"] = "none";
        var room = await Post("rooms", Sample("room.json"));
        var saved = await Post($"rooms/{room["id"]}/options", option);
        Assert.True(JsonNode.DeepEquals(option, saved["option"]));
    }

    [Fact]
    public async Task A_metallic_resin_floor_is_accepted()
    {
        var option = Sample("options.json")[0]!;
        option["finishes"]!["floor"] = "metallicResin";
        var room = await Post("rooms", Sample("room.json"));
        var saved = await Post($"rooms/{room["id"]}/options", option);
        Assert.True(JsonNode.DeepEquals(option, saved["option"]));
    }

    [Theory]
    [InlineData("left", HttpStatusCode.Created)]
    [InlineData("right", HttpStatusCode.Created)]
    [InlineData("both", HttpStatusCode.Created)]
    [InlineData("top", HttpStatusCode.BadRequest)]
    public async Task Doors_can_say_which_side_they_are_hinged(string hinge, HttpStatusCode expected)
    {
        var option = Sample("options.json")[0]!;
        option["placements"]![0]!["hinge"] = hinge;
        var room = await Post("rooms", Sample("room.json"));
        var response = await api.PostAsJsonAsync($"rooms/{room["id"]}/options", option, Stop);
        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.Created) return;
        var saved = await response.Content.ReadFromJsonAsync<JsonNode>(Stop);
        Assert.True(JsonNode.DeepEquals(option, saved!["option"]));
    }

    [Fact]
    public async Task A_locked_option_can_only_be_unlocked_or_copied()
    {
        var room = await Post("rooms", Sample("room.json"));
        var option = await Post($"rooms/{room["id"]}/options", Sample("options.json")[0]!);
        var url = $"options/{option["id"]}";
        JsonNode Version(bool locked, bool moved)
        {
            var version = option["option"]!.DeepClone();
            if (locked) version["locked"] = true;
            if (moved) version["placements"]![0]!["x"] = 350;
            return version;
        }

        (await api.PutAsJsonAsync(url, Version(locked: true, moved: false), Stop)).EnsureSuccessStatusCode();

        foreach (var locked in new[] { true, false })
        {
            var refused = await api.PutAsJsonAsync(url, Version(locked, moved: true), Stop);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("is locked", await refused.Content.ReadAsStringAsync(Stop));
        }
        Assert.Equal(HttpStatusCode.Conflict, (await api.DeleteAsync(url, Stop)).StatusCode);
        var after = await api.GetFromJsonAsync<JsonNode>(url, Stop);
        Assert.True(JsonNode.DeepEquals(Version(locked: true, moved: false), after!["option"]));

        var copy = await Post($"{url}/copy", new JsonObject { ["name"] = "Variation" });
        Assert.Null(copy["option"]!["locked"]);

        (await api.PutAsJsonAsync(url, Version(locked: false, moved: false), Stop)).EnsureSuccessStatusCode();
        (await api.PutAsJsonAsync(url, Version(locked: false, moved: true), Stop)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await api.DeleteAsync(url, Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.DeleteAsync(url, Stop)).StatusCode);
    }

    [Fact]
    public async Task An_option_needs_an_existing_room()
    {
        var response = await api.PostAsJsonAsync($"rooms/{Guid.NewGuid()}/options", Sample("options.json")[0], Stop);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Products_can_be_saved_changed_and_deleted()
    {
        var oven = new JsonObject
        {
            ["name"] = "Made-up oven", ["kind"] = "appliance", ["model"] = "oven",
            ["width"] = 594, ["depth"] = 548, ["height"] = 595, ["price"] = 349.99, ["url"] = "https://shop.example/oven",
        };
        var response = await api.PostAsJsonAsync("products", oven, Stop);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (string)(await response.Content.ReadFromJsonAsync<JsonNode>(Stop))!["id"]!;

        oven["price"] = 299;
        (await api.PutAsJsonAsync($"products/{id}", oven, Stop)).EnsureSuccessStatusCode();
        var saved = (await api.GetFromJsonAsync<JsonArray>("products", Stop))!.Single(p => (string)p!["id"]! == id);
        Assert.True(JsonNode.DeepEquals(oven, saved!["product"]));

        oven["url"] = "javascript:alert(1)";
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PutAsJsonAsync($"products/{id}", oven, Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await api.DeleteAsync($"products/{id}", Stop)).StatusCode);
    }

    [Theory]
    [InlineData("http://localhost:5432/", HttpStatusCode.BadGateway)]
    [InlineData("http://127.0.0.1/", HttpStatusCode.BadGateway)]
    [InlineData("file:///etc/passwd", HttpStatusCode.BadRequest)]
    [InlineData("oven", HttpStatusCode.BadRequest)]
    public async Task Only_public_web_pages_are_read(string url, HttpStatusCode expected) =>
        Assert.Equal(expected, (await api.PostAsJsonAsync("products/read", new JsonObject { ["url"] = url }, Stop)).StatusCode);

    [Fact]
    public async Task Copied_text_is_read()
    {
        var response = await api.PostAsJsonAsync("products/read", new JsonObject { ["text"] = "£59\nWidth: 60 cm" }, Stop);
        var found = await response.Content.ReadFromJsonAsync<JsonNode>(Stop);
        Assert.Equal(59, (int)found!["price"]!);
        Assert.Equal(600, (int)found["width"]!);
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/openapi/v1.json")]
    public async Task Supporting_endpoints_respond(string url) =>
        (await api.GetAsync(url, Stop)).EnsureSuccessStatusCode();
}
