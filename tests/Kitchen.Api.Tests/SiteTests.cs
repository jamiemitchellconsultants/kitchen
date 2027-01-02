using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Kitchen.Api.Tests;

/// <summary>What the site says about itself, and the pages that anyone can open.</summary>
public class SiteTests
{
    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;

    private static KitchenFactory With(params (string Name, string Value)[] settings)
    {
        var api = new KitchenFactory();
        foreach (var (name, value) in settings) api.Settings[$"Site:{name}"] = value;
        return api;
    }

    private static async Task Says(KitchenFactory api, JsonObject expected)
    {
        var response = await api.Nobody().GetAsync("/api/site", Stop);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=300", string.Join(", ", response.Headers.NonValidated["Cache-Control"]));
        var said = await response.Content.ReadFromJsonAsync<JsonObject>(Stop);
        Assert.True(JsonNode.DeepEquals(expected, said), said!.ToJsonString());
    }

    [Fact]
    public async Task Anyone_can_read_what_the_site_says_about_itself()
    {
        await using var all = With(("Operator", "Made-up Kitchens Ltd"), ("Contact", "help@example.test"), ("Backups", "6 months"),
            ("ScannerLink", "https://testflight.example.test/join/abc"));
        await Says(all, new()
        {
            ["operator"] = "Made-up Kitchens Ltd", ["contact"] = "help@example.test", ["backups"] = "6 months",
            ["scannerLink"] = "https://testflight.example.test/join/abc",
        });
        await using var some = With(("Operator", " Jo Smith "), ("Contact", ""), ("Backups", "  "), ("ScannerLink", ""));
        await Says(some, new() { ["operator"] = "Jo Smith" });
        await using var none = With();
        await Says(none, []);
    }

    [Theory]
    [InlineData("http://testflight.example.test/join/abc")]
    [InlineData("testflight.example.test/join/abc")]
    [InlineData("javascript:alert(1)//https://")]
    [InlineData("https:testflight.example.test/join/abc")]
    [InlineData("https://")]
    public async Task A_scanner_link_that_is_not_https_stops_the_start_and_is_named(string link)
    {
        await using var api = With(("ScannerLink", link));
        Assert.Contains("Site__ScannerLink", Assert.ThrowsAny<Exception>(() => api.Services).ToString());
    }
}
