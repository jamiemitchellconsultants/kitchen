using System.Net;
using System.Text;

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
