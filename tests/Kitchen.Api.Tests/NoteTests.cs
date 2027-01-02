using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Kitchen.Api.Tests;

/// <summary>Runs the real API against the PostgreSQL in ConnectionStrings__Kitchen.</summary>
public class NoteTests(KitchenFactory factory) : IClassFixture<KitchenFactory>, IAsyncLifetime
{
    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;
    private HttpClient api = null!;

    public async ValueTask InitializeAsync() => api = (await factory.NewHousehold()).Client;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Name(string end = "md") => $"test-{Guid.NewGuid():n}.{end}";

    private Task<HttpResponseMessage> Put(string name, byte[] content, string query = "title=Hobs&section=notes") =>
        api.PutAsync($"notes/{name}?{query}", new ByteArrayContent(content), Stop);

    private async Task<JsonNode?> Listed(string name) =>
        (await api.GetFromJsonAsync<JsonArray>("notes", Stop))!.SingleOrDefault(n => (string?)n!["name"] == name);

    [Theory]
    [InlineData("md", "text/markdown")]
    [InlineData("png", "image/png")]
    [InlineData("jpg", "image/jpeg")]
    [InlineData("pdf", "application/pdf")]
    [InlineData("json", "application/json")]
    public async Task A_file_comes_back_exactly_as_it_was_sent(string end, string type)
    {
        var (name, content) = (Name(end), Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray());
        Assert.Equal(HttpStatusCode.OK, (await Put(name, content)).StatusCode);

        var response = await api.GetAsync($"notes/{name}", Stop);
        Assert.Equal(content, await response.Content.ReadAsByteArrayAsync(Stop));
        Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
        // So that a browser never runs one as a page.
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    [Fact]
    public async Task The_list_says_what_each_one_is_without_its_content()
    {
        var name = Name("png");
        await Put(name, [1, 2, 3], "title=The%20hood&section=photos&outOfDate=true");
        var listed = await Listed(name);
        Assert.NotNull(listed);
        Assert.Equal(["name", "updatedAt", "title", "section", "outOfDate", "size"], listed.AsObject().Select(p => p.Key));
        Assert.Equal(("The hood", "photos", true, 3), ((string)listed["title"]!, (string)listed["section"]!, (bool)listed["outOfDate"]!, (int)listed["size"]!));
    }

    [Fact]
    public async Task Sending_one_again_replaces_it()
    {
        var name = Name();
        await Put(name, "old"u8.ToArray());
        await Put(name, "new"u8.ToArray(), "title=Hoods&section=notes");
        Assert.Equal("new", await api.GetStringAsync($"notes/{name}", Stop));
        Assert.Equal("Hoods", (string?)(await Listed(name))!["title"]);
    }

    [Fact]
    public async Task A_browser_only_fetches_it_again_when_it_has_changed()
    {
        var name = Name();
        await Put(name, "old"u8.ToArray());
        var tag = (await api.GetAsync($"notes/{name}", Stop)).Headers.ETag;
        Assert.NotNull(tag);

        async Task<HttpStatusCode> Again()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"notes/{name}");
            request.Headers.IfNoneMatch.Add(tag);
            return (await api.SendAsync(request, Stop)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.NotModified, await Again());
        await Put(name, "new"u8.ToArray());
        Assert.Equal(HttpStatusCode.OK, await Again());
    }

    [Fact]
    public async Task A_deleted_one_is_gone()
    {
        var name = Name();
        await Put(name, "old"u8.ToArray());
        Assert.Equal(HttpStatusCode.NoContent, (await api.DeleteAsync($"notes/{name}", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync($"notes/{name}", Stop)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.DeleteAsync($"notes/{name}", Stop)).StatusCode);
        Assert.Null(await Listed(name));
    }

    [Theory]
    [InlineData("page.html", "title=A&section=notes", 3, "name")]
    [InlineData("drawing.svg", "title=A&section=notes", 3, "name")]
    [InlineData("Hobs.md", "title=A&section=notes", 3, "name")]
    [InlineData("..%2Fhobs.md", "title=A&section=notes", 3, "name")]
    [InlineData("hobs.md", "title=%20&section=notes", 3, "title")]
    [InlineData("hobs.md", "section=notes", 3, "title")]
    [InlineData("hobs.md", "title=A&section=elsewhere", 3, "section")]
    [InlineData("hobs.md", "title=A&section=notes", 0, "empty")]
    public async Task Bad_ones_are_refused_saying_why(string name, string query, int size, string why)
    {
        var response = await Put(name, new byte[size], query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(why, await response.Content.ReadAsStringAsync(Stop));
    }

    [Fact]
    public async Task A_file_that_is_too_big_is_refused()
    {
        var response = await Put(Name("png"), new byte[20 * 1024 * 1024 + 1]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }
}
