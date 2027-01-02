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

    /// <summary>A file that comes a little at a time, and only when the test says so.</summary>
    private sealed class Slow(int says, int first) : HttpContent
    {
        private readonly TaskCompletionSource rest = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void SendTheRest() => rest.TrySetResult();

        protected override async Task SerializeToStreamAsync(Stream to, TransportContext? context)
        {
            await to.WriteAsync(new byte[first]);
            await to.FlushAsync();
            await rest.Task;
            await to.WriteAsync(new byte[says - first]);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = says;
            return true;
        }
    }

    private static async Task<bool> Waits(Task asked)
    {
        await Task.WhenAny(asked, Task.Delay(300, Stop));
        return !asked.IsCompleted;
    }

    [Fact]
    public async Task Someone_can_send_2_files_at_once_and_more_wait()
    {
        Slow[] files = [new(2000, 10), new(2000, 10)];
        var sent = files.Select(file => api.PutAsync($"notes/{Name("png")}?title=A&section=photos", file, Stop)).ToList();
        try
        {
            Task<HttpResponseMessage> third = null!;
            await KitchenFactory.Until(async () => await Waits(third = Put(Name(), [1])));
            // Someone else isn't held up.
            var other = (await factory.NewHousehold()).Client;
            Assert.Equal(HttpStatusCode.OK, (await other.PutAsync($"notes/{Name()}?title=A&section=notes", new ByteArrayContent([1]), Stop)).StatusCode);

            files[0].SendTheRest();
            Assert.Equal(HttpStatusCode.OK, (await third).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await sent[0]).StatusCode);
        }
        finally
        {
            foreach (var file in files) file.SendTheRest();
        }
        Assert.Equal(HttpStatusCode.OK, (await sent[1]).StatusCode);
    }

    [Fact]
    public async Task Someone_can_open_4_files_at_once_and_more_wait()
    {
        var name = Name("png");
        // Too big for the test server to take all of it before someone reads it.
        await Put(name, new byte[2_000_000]);
        Task<HttpResponseMessage> Open() => api.GetAsync($"notes/{name}", HttpCompletionOption.ResponseHeadersRead, Stop);
        var open = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Open()));
        Assert.All(open, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        var more = Enumerable.Range(0, 8).Select(_ => Open()).ToList();
        Assert.All(await Task.WhenAll(more.Select(Waits)), Assert.True);

        // All of them together, because those that wait don't get their turns in this order.
        await Task.WhenAll(more.Concat(open.Select(Task.FromResult)).Select(async asked =>
            Assert.Equal(2_000_000, (await (await asked).Content.ReadAsByteArrayAsync(Stop)).Length)));
    }

    private static KitchenFactory With(string inHand = "180", string wait = "00:00:30", string time = "00:05:00") => new()
    {
        Settings = { ["Limits:FilesInHand"] = inHand, ["Limits:Wait"] = wait, ["Limits:FileTime"] = time },
    };

    [Fact]
    public async Task Everyones_files_share_the_space_and_one_that_waits_too_long_is_told()
    {
        await using var small = With(inHand: "3", wait: "00:00:00.5");
        var (home, other) = ((await small.NewHousehold()).Client, (await small.NewHousehold()).Client);
        // Sending 1.5 MB takes 2 MB.
        var file = new Slow(1_500_000, 10);
        var sent = home.PutAsync("notes/a.png?title=A&section=photos", file, Stop);
        try
        {
            await KitchenFactory.Until(async () => await PutSmall(3_000_000) is HttpStatusCode.ServiceUnavailable);
            // What fits doesn't wait.
            Assert.Equal(HttpStatusCode.OK, await PutSmall(1000));
        }
        finally
        {
            file.SendTheRest();
        }
        Assert.Equal(HttpStatusCode.OK, (await sent).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await PutSmall(3_000_000));

        async Task<HttpStatusCode> PutSmall(int size) =>
            (await other.PutAsync("notes/b.png?title=B&section=photos", new ByteArrayContent(new byte[size]), Stop)).StatusCode;
    }

    [Fact]
    public async Task A_file_that_comes_too_slowly_is_given_up()
    {
        await using var quick = With(time: "00:00:00.5");
        var home = (await quick.NewHousehold()).Client;
        var file = new Slow(1000, 10);
        var sent = home.PutAsync("notes/a.png?title=A&section=photos", file, Stop);
        await Task.WhenAny(sent, Task.Delay(TimeSpan.FromSeconds(5), Stop));
        file.SendTheRest();
        var response = await sent;
        Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
        Assert.Contains("took too long", await response.Content.ReadAsStringAsync(Stop));
        Assert.Equal(HttpStatusCode.NotFound, (await home.GetAsync("notes/a.png", Stop)).StatusCode);
    }

    [Fact]
    public async Task A_file_that_is_read_too_slowly_is_cut_off()
    {
        await using var quick = With(time: "00:00:00.5");
        var home = (await quick.NewHousehold()).Client;
        (await home.PutAsync("notes/a.png?title=A&section=photos", new ByteArrayContent(new byte[2_000_000]), Stop)).EnsureSuccessStatusCode();
        using var open = await home.GetAsync("notes/a.png", HttpCompletionOption.ResponseHeadersRead, Stop);
        await Task.Delay(1000, Stop);
        await Assert.ThrowsAnyAsync<Exception>(() => open.Content.ReadAsByteArrayAsync(Stop));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(100_000)]
    [InlineData(5_000_000)]
    public async Task A_file_takes_up_memory_only_as_it_arrives(int arrives)
    {
        var body = new MemoryStream(new byte[arrives]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var receiving = Notes.Receive(body, 20 * 1024 * 1024, Stop);
        // Nothing is waited for, so all of it was on this thread.
        Assert.True(receiving.IsCompleted);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, arrives * 6L + 100_000);
        Assert.Equal(arrives, (await receiving).Length);
    }

    [Fact]
    public async Task A_file_can_come_without_its_length()
    {
        var content = Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray();
        var request = new HttpRequestMessage(HttpMethod.Put, "notes/a.png?title=A&section=photos") { Content = new ByteArrayContent(content) };
        request.Headers.TransferEncodingChunked = true;
        Assert.Equal(HttpStatusCode.OK, (await api.SendAsync(request, Stop)).StatusCode);
        Assert.Equal(content, await api.GetByteArrayAsync("notes/a.png", Stop));
    }
}
