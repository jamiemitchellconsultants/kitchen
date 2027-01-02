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

    private static KitchenFactory With(string inHand = "150", string each = "60", string wait = "00:00:30", string time = "00:05:00") => new()
    {
        Settings = { ["Limits:FilesInHand"] = inHand, ["Limits:FilesForEach"] = each, ["Limits:Wait"] = wait, ["Limits:FileTime"] = time },
    };

    [Fact]
    public async Task Everyones_files_share_the_space_and_one_that_waits_too_long_is_told()
    {
        await using var small = With(inHand: "3", each: "3", wait: "00:00:00.5");
        var (home, other) = ((await small.NewHousehold()).Client, (await small.NewHousehold()).Client);
        // This takes 2 MB.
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
    public async Task One_persons_big_files_leave_space_for_everyone_else()
    {
        // As with the real limits, where one person's largest files would come to more than their share.
        await using var small = With(inHand: "5", each: "2");
        var (home, other) = ((await small.NewHousehold()).Client, (await small.NewHousehold()).Client);
        (await home.PutAsync("notes/small.png?title=A&section=photos", new ByteArrayContent([1]), Stop)).EnsureSuccessStatusCode();
        // Each takes 2 MB, so the second waits for the first, and would fit otherwise.
        Slow[] files = [new(1_500_000, 10), new(1_500_000, 10)];
        var sent = files.Select((file, i) => home.PutAsync($"notes/{i}.png?title=A&section=photos", file, Stop)).ToList();
        Task<HttpResponseMessage> reading = null!;
        try
        {
            await KitchenFactory.Until(async () => await Waits(reading = home.GetAsync("notes/small.png", Stop)));
            Assert.Equal(HttpStatusCode.OK, (await other.PutAsync("notes/b.png?title=B&section=photos", new ByteArrayContent(new byte[1_500_000]), Stop)).StatusCode);
        }
        finally
        {
            foreach (var file in files) file.SendTheRest();
        }
        Assert.All(await Task.WhenAll(sent.Append(reading)), response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
    }

    [Fact]
    public async Task A_file_that_grew_while_it_waited_waits_for_the_space_it_needs_now()
    {
        await using var small = With(inHand: "3", each: "3");
        var (home, first, second) = (await small.NewHousehold(), (await small.NewHousehold()).Client, (await small.NewHousehold()).Client);
        (await home.Client.PutAsync("notes/a.png?title=A&section=photos", new ByteArrayContent([1]), Stop)).EnsureSuccessStatusCode();
        // These take 1 MB and 2 MB, which is all there is.
        Slow[] files = [new(1000, 10), new(1_500_000, 10)];
        var sent = new[] { first, second }.Select((person, i) => person.PutAsync("notes/b.png?title=B&section=photos", files[i], Stop)).ToList();
        try
        {
            Task<HttpResponseMessage> reading = null!;
            await KitchenFactory.Until(async () => await Waits(reading = home.Client.GetAsync("notes/a.png", Stop)));
            await small.Run("update notes set content = decode(repeat('ab', 2500000), 'hex') where group_id = $1", home.Group);
            files[0].SendTheRest();
            Assert.Equal(HttpStatusCode.OK, (await sent[0]).StatusCode);
            Assert.True(await Waits(reading));

            files[1].SendTheRest();
            Assert.Equal(2_500_000, (await (await reading).Content.ReadAsByteArrayAsync(Stop)).Length);
        }
        finally
        {
            foreach (var file in files) file.SendTheRest();
        }
        Assert.Equal(HttpStatusCode.OK, (await sent[1]).StatusCode);
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(17 * 1024 * 1024)]
    [InlineData(20 * 1024 * 1024)]
    public async Task A_file_never_takes_up_more_than_is_counted_for_it(int size)
    {
        var body = new MemoryStream(new byte[size]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var receiving = Pieces.Receive(body, size, Stop);
        Assert.True(receiving.IsCompleted);
        var most = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(size, (await receiving).Length);
        Assert.InRange(most, 0, size * 1.05 + 150_000);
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
        var receiving = Pieces.Receive(body, 20 * 1024 * 1024, Stop);
        // Nothing is waited for, so all of it was on this thread.
        Assert.True(receiving.IsCompleted);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, arrives * 1.05 + 150_000);
        Assert.Equal(arrives, (await receiving).Length);
    }

    [Fact]
    public async Task The_space_of_a_file_that_is_done_with_is_used_again()
    {
        const int size = 10_000_000;
        (await Pieces.Receive(new MemoryStream(new byte[size]), size, Stop)).Dispose();
        var body = new MemoryStream(new byte[size]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var receiving = Pieces.Receive(body, size, Stop);
        Assert.True(receiving.IsCompleted);
        // Other tests may have taken a little of it.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, size / 2);
        (await receiving).Dispose();
    }

    [Fact]
    public async Task A_file_in_pieces_reads_like_any_other()
    {
        var content = new byte[200_000];
        new Random(1).NextBytes(content);
        var file = await Pieces.Receive(new MemoryStream(content), content.Length, Stop);
        var copy = new MemoryStream();
        file.CopyTo(copy);
        Assert.Equal(content, copy.ToArray());
        Assert.Equal(-1, file.ReadByte());
        file.Seek(-70_000, SeekOrigin.End);
        var end = new byte[70_000];
        await file.ReadExactlyAsync(end, Stop);
        Assert.Equal(content[^70_000..], end);

        // One more piece at most shows that there is more.
        Assert.InRange((await Pieces.Receive(new MemoryStream(content), 100_000, Stop)).Length, 100_001, 165_536);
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
