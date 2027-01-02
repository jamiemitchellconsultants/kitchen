using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kitchen.Api.Tests;

/// <summary>Runs by itself, so that any reader's process that is left behind is one of these tests'.</summary>
[CollectionDefinition(nameof(PageReaderTests), DisableParallelization = true)]
[Collection(nameof(PageReaderTests))]
public class PageReaderTests : IAsyncDisposable
{
    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;
    private static readonly Uri Address = new("https://shop.example/p/1");
    // Only in the commands of the processes that these tests start.
    private readonly string mark = $"made-up-{Guid.NewGuid():n}";

    private static PageReader Reader => new(NullLogger<PageReader>.Instance);

    private PageReader Script(string script, double seconds = 5) => new(NullLogger<PageReader>.Instance)
    {
        Command = ["/bin/sh", "-c", script, mark], Time = TimeSpan.FromSeconds(seconds),
    };

    private static MemoryStream Html(string html) => new(Encoding.UTF8.GetBytes(html));

    private static string Times(string text, int count) => new StringBuilder(text.Length * count).Insert(0, text, count).ToString();

    private static async Task CannotRead(PageReader reader, string html = "<h1>Oven</h1>") =>
        Assert.Contains("couldn't be read", (await Assert.ThrowsAsync<PageException>(() => reader.Read(Html(html), Address, Stop))).Message);

    /// <summary>Goes after every test.</summary>
    public async ValueTask DisposeAsync()
    {
        using var ps = Process.Start(new ProcessStartInfo("ps", ["-A", "-o", "ppid=,command="]) { RedirectStandardOutput = true })!;
        var left = (await ps.StandardOutput.ReadToEndAsync(Stop)).Split('\n')
            .Where(line => line.Contains(mark) || (line.Contains($" {PageReader.Mode}") && line.TrimStart().StartsWith($"{Environment.ProcessId} ")));
        Assert.Empty(left);
    }

    [Fact]
    public async Task Reads_a_page()
    {
        var html = """
            <title>Shop</title><meta property="og:image" content="/oven.jpg"><h1>Oven, café £1</h1><p>£349.99</p><p>H59.5 x W59.4 x D54.8cm</p>
            """;
        Assert.Equal(new ProductDetails("Oven, café £1", 349.99m, 594, 548, 595, "https://shop.example/oven.jpg", "https://shop.example/p/1"),
            await Reader.Read(Html(html), Address, Stop));
    }

    [Fact]
    public async Task Reads_a_large_page()
    {
        var html = $"<h1>Oven</h1>{Times("<div><p>Words about something else</p></div>", 10_000)}<script>{new string('x', 2_000_000)}</script><p>Width: 60 cm</p>";
        var found = await Reader.Read(Html(html), Address, Stop);
        Assert.Equal(("Oven", 600), (found.Name, found.Width));
    }

    public static TheoryData<string, int, string> Hostile => new()
    {
        { "<p>", 10_000, "</>" },
        { "<p>", 1_000_000, "</>" },
        { "<!--", 10_000, "--!" },
        { "<!--", 1_000_000, "--!" },
        { "", 200_000, "<div>" },
        { "", 200_000, "<span>" },
        { "", 1_000_000, "<svg><g>" },
        { "<p><b><i><u><s><em><tt><big><code><font><small><strike><strong>", 1_000_000, "<p>x" },
    };

    [Theory]
    [MemberData(nameof(Hostile))]
    public async Task A_page_that_breaks_the_parser_only_fails_itself(string start, int times, string part)
    {
        var html = start + Times(part, times);
        try
        {
            await Reader.Read(Html(html), Address, Stop);
        }
        catch (PageException e)
        {
            Assert.Contains("couldn't be read", e.Message);
        }
        Assert.Equal("Oven", (await Reader.Read(Html("<h1>Oven</h1>"), Address, Stop)).Name);
    }

    [Fact]
    public async Task One_that_uses_too_much_memory_is_stopped_at_its_limit()
    {
        // A small page that takes gigabytes, because a browser opens each of these again in every paragraph.
        var html = $"<p>{string.Concat(Enumerable.Range(0, 2000).Select(i => $"<font name=a{i}>"))}{Times("<p>x", 2000)}";
        var most = 0L;
        var reading = CannotRead(Reader, html);
        while (!reading.IsCompleted)
        {
            using var ps = Process.Start(new ProcessStartInfo("ps", ["-A", "-o", "ppid=,rss=,command="]) { RedirectStandardOutput = true })!;
            foreach (var line in (await ps.StandardOutput.ReadToEndAsync(Stop)).Split('\n').Where(line => line.Contains($" {PageReader.Mode}")))
                if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var parent, var kilobytes, ..] && parent == $"{Environment.ProcessId}")
                    most = Math.Max(most, long.Parse(kilobytes) / 1024);
        }
        await reading;
        Assert.InRange(most, 1, 200);
    }

    [Fact]
    public async Task A_price_of_less_than_a_penny_is_left_out_and_the_rest_is_kept()
    {
        var html = """
            <script type="application/ld+json">{"@type":"Product","name":"Oven","width":"594 mm","offers":{"price":"0.001"}}</script>
            """;
        Assert.Equal(new ProductDetails("Oven", Width: 594, Url: "https://shop.example/p/1"), await Reader.Read(Html(html), Address, Stop));
    }

    [Fact]
    public async Task One_that_hangs_is_killed_with_what_it_started()
    {
        var started = Stopwatch.StartNew();
        await CannotRead(Script("sh -c 'sleep 60' $0 & sleep 60; true", seconds: 0.5));
        // It doesn't read what it is sent, either.
        await CannotRead(Script("sleep 60; true", seconds: 0.5), Times("x", 1_000_000));
        Assert.InRange(started.Elapsed.TotalSeconds, 1, 10);
    }

    [Fact]
    public async Task One_that_nothing_stops_ends_by_itself()
    {
        // As when Kitchen has been killed. Its input stays open, so it waits for a page that never comes.
        var command = Reader.Command;
        using var process = Process.Start(new ProcessStartInfo(command[0], command[1..]) { RedirectStandardInput = true })!;
        using var late = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        late.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await process.WaitForExitAsync(late.Token);
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync(CancellationToken.None);
        }
        Assert.Equal(1, process.ExitCode);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("yes >&2")]
    [InlineData("cat; cat /dev/zero")]
    public async Task One_that_writes_too_much_is_killed(string script) => await CannotRead(Script(script, seconds: 1));

    [Theory]
    [InlineData("exit 1")]
    [InlineData("exit 0")]
    [InlineData("kill -9 $$")]
    [InlineData("echo nonsense")]
    [InlineData("echo null")]
    [InlineData("""echo '{"name":"Oven"}'; exit 3""")]
    [InlineData("""echo '{"name":"Oven","more":1}'""")]
    [InlineData("""echo '{"name":""}'""")]
    [InlineData("""echo '{"price":-1}'""")]
    [InlineData("""echo '{"width":10001}'""")]
    [InlineData("""echo '{"image":"javascript:alert(1)"}'""")]
    public async Task An_answer_that_the_reading_could_not_give_is_refused(string script) => await CannotRead(Script(script));

    [Fact]
    public async Task An_answer_is_checked_and_the_address_is_not_taken_from_it()
    {
        var found = await Script("""echo '{"name":"Oven","url":"https://elsewhere.example/"}'""").Read(Html(""), Address, Stop);
        Assert.Equal(new ProductDetails("Oven", Url: "https://shop.example/p/1"), found);
    }

    [Fact]
    public async Task One_that_cannot_start_says_so() =>
        await CannotRead(new(NullLogger<PageReader>.Instance) { Command = ["/made-up/program"] });

    [Fact]
    public async Task It_stops_when_the_browser_leaves()
    {
        using var left = new CancellationTokenSource(TimeSpan.FromSeconds(0.5));
        var started = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Script("sleep 60; true", seconds: 30).Read(Html(""), Address, left.Token));
        Assert.InRange(started.Elapsed.TotalSeconds, 0, 10);
    }

    [Fact]
    public async Task It_is_given_nothing_of_Kitchens()
    {
        Environment.SetEnvironmentVariable("Kitchen__MadeUp", "secret");
        // Each name that isn't .NET's makes the answer wrong. The shell adds these three itself.
        var found = await Script("""env | grep -v '^DOTNET_' | grep -vE '^(PWD|SHLVL|_)=' && exit 1; echo '{"name":"Nothing"}'""").Read(Html(""), Address, Stop);
        Assert.Equal("Nothing", found.Name);
    }

    private sealed class Shop : HttpMessageHandler
    {
        public string Html { get; set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(Html, Encoding.UTF8, "text/html"), RequestMessage = request });
    }

    [Fact]
    public async Task The_API_still_answers_after_a_page_that_breaks_the_parser()
    {
        var shop = new Shop();
        await using var api = new KitchenFactory { Shops = shop };
        var home = (await api.NewHousehold()).Client;
        Task<HttpResponseMessage> Ask() => home.PostAsJsonAsync("products/read", new JsonObject { ["url"] = "https://shop.example/" }, Stop);

        foreach (var html in new[] { $"<p>made-up-words{Times("</>", 1_000_000)}", $"<!--made-up-words{Times("--!", 1_000_000)}" })
        {
            shop.Html = html;
            var refused = await Ask();
            Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
            Assert.Contains("couldn't be read", await refused.Content.ReadAsStringAsync(Stop));
        }
        Assert.Contains(api.Logged, line => line.Contains("A shop's page couldn't be read"));
        Assert.DoesNotContain(api.Logged, line => line.Contains("made-up-words"));

        shop.Html = "<h1>Oven</h1>";
        Assert.Equal("Oven", (string?)(await (await Ask()).Content.ReadFromJsonAsync<JsonNode>(Stop))!["name"]);
    }
}
