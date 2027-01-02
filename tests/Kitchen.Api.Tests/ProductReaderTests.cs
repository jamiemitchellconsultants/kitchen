using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Kitchen.Api.Tests;

/// <summary>The products are made up. The wording and layout follow those of UK kitchen shops.</summary>
public class ProductReaderTests
{
    private static ProductDetails Read(string html) =>
        ProductReader.ReadPage(new MemoryStream(Encoding.UTF8.GetBytes(html)), new Uri("https://shop.example/p/1"));

    private static (int?, int?, int?) Size(string text)
    {
        var p = ProductReader.ReadText(text);
        return (p.Width, p.Depth, p.Height);
    }

    [Theory]
    [InlineData("Dimensions\n(H)59.5 x (W)59.4 x (D)54.8", 594, 548, 595)]
    [InlineData("Dimensions\nH59.50 x W59.40 x D54.80cm", 594, 548, 595)]
    [InlineData("H 870mm x W 600mm x D 570mm", 600, 570, 870)]
    [InlineData("600mm (W) x 870mm (H) x 570mm (D)", 600, 570, 870)]
    [InlineData("595H x 594W x 548D mm", 594, 548, 595)]
    [InlineData("Width60.0 cm\nDepth61.6 cm\nHeight88.0 cm\nFrame, depth60.0 cm\nFrame, height80.0 cm", 600, 616, 880)]
    [InlineData("Frame, depth60.0 cm\nWidth: 60 cm\nDepth: 61.6 cm\nHeight: 88 cm", 600, 616, 880)]
    [InlineData("Length: 860 mm\nDepth: 570 mm\nHeight: 875 mm\nWidth: 600 mm\nCabinet Thickness: 15 mm", 600, 570, 875)]
    [InlineData("Height (mm)\t2,010\nWidth (mm)\t595\nDepth (mm)\t650", 595, 650, 2010)]
    public void Reads_sizes(string text, int width, int depth, int height) =>
        Assert.Equal((width, depth, height), Size(text));

    [Fact]
    public void Ignores_sizes_for_the_box_and_the_hole() =>
        Assert.Equal((594, 548, 595), Size("""
            Aperture needed
            H60 x W56 x D57cm
            Dimensions With Packaging
            (H)67.5 x (W)66 x (D)69 cm
            Dimensions
            H59.50 x W59.40 x D54.80cm
            """));

    [Fact]
    public void Ignores_a_list_of_sizes_under_a_packaging_heading() =>
        Assert.Equal((null, null, null), Size("Packaging\nWidth:\n66 cm\nHeight: 67 cm\nDepth: 69 cm"));

    [Fact]
    public void Does_not_take_a_list_of_widths_on_sale_for_the_width() =>
        Assert.Equal((600, 570, 870), Size("Width (mm)\n1000\n150\n300\n600\nWidth (cm)\n60cm\nHeight (cm)\n87cm\nDepth (cm)\n57cm"));

    [Fact]
    public void Leaves_out_what_it_cannot_tell() =>
        Assert.Equal(new ProductDetails(), ProductReader.ReadText("Base unit 60 x 57 x 87\nIn depth 24 hour support\nWas £90\n£10 off today"));

    [Theory]
    [InlineData("Free delivery over £50\nWas £90.00\n£1,249.99\n", 1249.99)]
    [InlineData("£349 £339 member price", 349)]
    [InlineData("£3,000 off when you spend more\nPrice: £59", 59)]
    public void Reads_the_price(string text, decimal price) => Assert.Equal(price, ProductReader.ReadText(text).Price);

    [Fact]
    public void Prefers_the_data_a_shop_publishes()
    {
        var p = Read("""
            <title>Shop</title>
            <script type="application/ld+json">{ broken </script>
            <script type="application/ld+json">
            {"@context":"https://schema.org","@graph":[{"@type":"BreadcrumbList"},
             {"@type":["Product"],"name":"Made-up &amp; oven","image":["/oven.jpg"],
              "width":{"@type":"QuantitativeValue","value":59.4,"unitCode":"CMT"},"height":"595 mm",
              "additionalProperty":[{"@type":"PropertyValue","name":"Depth","value":"548","unitText":"mm"}],
              "offers":[{"@type":"Offer","priceCurrency":"EUR","price":"999"},{"@type":"Offer","priceCurrency":"GBP","price":"349.00"}]}]}
            </script>
            <body><h1>Other</h1><p>£1</p><p>Width: 10 cm</p></body>
            """);
        Assert.Equal((594, 548, 595), (p.Width, p.Depth, p.Height));
        Assert.Equal(349m, p.Price);
        Assert.Equal("https://shop.example/oven.jpg", p.Image);
        Assert.Equal("https://shop.example/p/1", p.Url);
    }

    [Fact]
    public void Falls_back_to_the_words_on_the_page()
    {
        var p = Read("""
            <h1> Plain white
              base unit - 600mm </h1>
            <div><span>£</span><span>123</span></div>
            <script>var x = "Width: 1 cm"</script>
            <table><tr><td>Height</td><td>875 mm</td></tr><tr><th>Depth:</th><td>570&nbsp;mm</td></tr></table>
            """);
        Assert.Equal(new ProductDetails("Plain white base unit - 600mm", 123m, 600, 570, 875, null, "https://shop.example/p/1"), p);
    }

    private static string Times(string text, int count) => new StringBuilder(text.Length * count).Insert(0, text, count).ToString();

    /// <summary>The reading goes on a thread of its own, so that one that never ends fails the test.</summary>
    private static async Task<ProductDetails> Soon(Func<ProductDetails> read) =>
        await Task.Run(read, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("<div>", 100_000)]
    [InlineData("<span>", 100_000)]
    [InlineData("<b>", 100_000)]
    [InlineData("<table><tr><td>", 100_000)]
    [InlineData("<svg><g>", 100_000)]
    [InlineData("<p>x", 200_000)]
    [InlineData("x<br>", 200_000)]
    [InlineData("<!---->", 400_000)]
    public async Task Gives_up_on_a_page_that_no_shop_would_make(string part, int times)
    {
        var html = Times(part, times);
        var e = await Assert.ThrowsAsync<PageException>(() => Soon(() => Read(html)));
        Assert.Contains("couldn't be read", e.Message);
    }

    [Fact]
    public async Task Reads_a_large_page_with_a_lot_left_open()
    {
        // A browser opens each of these again in every paragraph that follows.
        var open = string.Concat(Enumerable.Range(0, 400).Select(i => $"<font name=a{i}>"));
        var p = await Soon(() => Read($"<p>{open}{Times("<p>x", 10_000)}<p>Width: 60 cm"));
        Assert.Equal(600, p.Width);
    }

    [Fact]
    public async Task Reads_a_page_as_deep_as_a_browser_allows() =>
        Assert.Equal(600, (await Soon(() => Read($"{Times("<div>", 400)}Width: 60 cm"))).Width);

    [Fact]
    public async Task Reads_a_tag_with_a_great_many_attributes()
    {
        var many = string.Concat(Enumerable.Range(0, 100_000).Select(i => $" a{i}"));
        Assert.Equal(600, (await Soon(() => Read($"<div{many}>Width: 60 cm</div>"))).Width);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\n")]
    [InlineData(" \n")]
    [InlineData("\t\u00a0")]
    [InlineData("1")]
    [InlineData(".")]
    [InlineData(",")]
    [InlineData("£")]
    [InlineData("£\n")]
    [InlineData("£1")]
    [InlineData("£1,111")]
    [InlineData("1,")]
    [InlineData("1.")]
    [InlineData("-")]
    [InlineData("•\n")]
    [InlineData("• ")]
    [InlineData("price\n")]
    [InlineData("H1 x ")]
    [InlineData("1H x ")]
    [InlineData("H1xH1xH1 ")]
    [InlineData("width1\n")]
    [InlineData("width(((((((((((((((((((((((((((((((a\nwidth1\n")]
    public async Task Reads_long_runs_of_the_same_thing_quickly(string part)
    {
        var text = Times(part, 500_000 / part.Length);
        await Soon(() => ProductReader.ReadText(text));
        await Soon(() => ProductReader.ReadText($"x{text[1..]}x"));
        // The end is still reached.
        if (string.IsNullOrWhiteSpace(part)) Assert.Equal(600, (await Soon(() => ProductReader.ReadText($"{text}Width:{text}60 cm"))).Width);
    }

    [Theory]
    [InlineData("1.")]
    [InlineData("H1.")]
    [InlineData("£1.")]
    [InlineData("width 1.")]
    public async Task Reads_a_very_long_number_quickly(string start) =>
        await Soon(() => ProductReader.ReadText(start + Times("1", 400_000)));

    [Fact]
    public void Every_pattern_stops_in_time()
    {
        var patterns = typeof(ProductReader).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(m => m.ReturnType == typeof(Regex)).Select(m => (Regex)m.Invoke(null, null)!).ToList();
        Assert.NotEmpty(patterns);
        Assert.All(patterns, p => Assert.InRange(p.MatchTimeout, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void A_pattern_that_runs_out_of_time_says_that_it_could_not_be_read() =>
        Assert.Contains("couldn't be read",
            Assert.Throws<PageException>(() => ProductReader.InTime(() => throw new RegexMatchTimeoutException())).Message);

    [Fact]
    public void Ignores_digits_of_other_alphabets() => Assert.Equal((null, null, null), Size("H\u0661 x W\u0662 x D\u0663"));

    [Fact]
    public void Skips_data_with_broken_letters_in_it()
    {
        var p = Read("""
            <script type="application/ld+json">{"@type":"Product","name":"\ud800"}</script>
            <h1>Oven</h1>
            """);
        Assert.Equal("Oven", p.Name);
    }

    private sealed class Shop(HttpStatusCode status, string type) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("<h1>Oven</h1>", Encoding.UTF8, type), RequestMessage = request,
            });
    }

    [Fact]
    public async Task Fetches_a_page()
    {
        using var pages = new PageFetcher(new Shop(HttpStatusCode.OK, "text/html"));
        var (html, address) = await pages.Fetch(new Uri("https://shop.example/oven"), TestContext.Current.CancellationToken);
        Assert.Equal("Oven", ProductReader.ReadPage(html, address).Name);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "text/html", "403")]
    [InlineData(HttpStatusCode.OK, "application/pdf", "isn't a web page")]
    public async Task Says_why_a_page_cannot_be_read(HttpStatusCode status, string type, string reason)
    {
        using var pages = new PageFetcher(new Shop(status, type));
        var e = await Assert.ThrowsAsync<PageException>(() =>
            pages.Fetch(new Uri("https://shop.example/oven"), TestContext.Current.CancellationToken));
        Assert.Contains(reason, e.Message);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.18.0.2", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("2002:c0a8:0101::1", false)]
    [InlineData("93.184.216.34", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:2800:220:1::1", true)]
    public void Knows_public_addresses(string address, bool isPublic) =>
        Assert.Equal(isPublic, PageFetcher.IsPublic(IPAddress.Parse(address)));
}
