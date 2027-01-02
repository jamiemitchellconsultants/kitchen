using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace Kitchen.Api.Tests;

/// <summary>What is sent to Keycloak's admin API, against a stand-in for its network.</summary>
public class KeycloakTests
{
    private const string Secret = "made-up-client-secret";
    private const string Users = "https://keycloak.example.test/admin/realms/kitchen/users";
    private const string Tokens = "https://keycloak.example.test/realms/kitchen/protocol/openid-connect/token";

    private readonly KeycloakNetwork network = new();
    private readonly FakeTimeProvider clock = new();
    private readonly Guid person = Guid.NewGuid();

    private Keycloak Connect(params (string Name, string Value)[] more)
    {
        var settings = new Dictionary<string, string?>
        {
            ["SignIn:Authority"] = "https://keycloak.example.test/realms/kitchen", ["SignIn:ClientId"] = "kitchen", ["SignIn:ClientSecret"] = Secret,
        };
        foreach (var (name, value) in more) settings[name] = value;
        return new(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), clock, network);
    }

    [Fact]
    public async Task The_token_request_asks_for_the_admin_scope()
    {
        await Connect().Enable(person);
        var asked = network.Sent.First();
        Assert.Equal($"POST {Tokens}", asked.Line);
        var form = QueryHelpers.ParseQuery(asked.Body);
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal("kc-admin-api", form["scope"]);
        Assert.Equal("kitchen", form["client_id"]);
        Assert.Equal(Secret, form["client_secret"]);
        Assert.Equal("Bearer token-1", network.Sent.Last().Authorization);
    }

    [Fact]
    public async Task A_token_is_kept_until_shortly_before_it_ends()
    {
        var keycloak = Connect();
        async Task<string?> Next()
        {
            await keycloak.Enable(person);
            return network.Sent.Last().Authorization;
        }

        Assert.Equal("Bearer token-1", await Next());
        clock.Advance(TimeSpan.FromSeconds(200));
        Assert.Equal("Bearer token-1", await Next());
        clock.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal("Bearer token-2", await Next());

        // Keycloak may have new keys, and not know the one it gave before.
        network.Answer = _ => new(HttpStatusCode.Unauthorized);
        await Assert.ThrowsAsync<HttpRequestException>(Next);
        network.Answer = null;
        Assert.Equal("Bearer token-3", await Next());
    }

    [Theory]
    [InlineData("http://keycloak.test:8080/admin/realms/kitchen")]
    [InlineData("http://keycloak.test:8080/admin/realms/kitchen/")]
    public async Task The_admin_API_can_have_another_address(string address)
    {
        await Connect(("SignIn:AdminApi", address)).Delete(person);
        Assert.Equal([
            "POST http://keycloak.test:8080/realms/kitchen/protocol/openid-connect/token",
            $"DELETE http://keycloak.test:8080/admin/realms/kitchen/users/{person}",
        ], network.Sent.Select(asked => asked.Line));
    }

    [Fact]
    public void An_address_that_is_not_a_realms_is_refused_and_named() =>
        Assert.Contains("SignIn__AdminApi", Assert.Throws<InvalidOperationException>(() => Connect(("SignIn:AdminApi", "http://keycloak.test:8080"))).Message);

    [Fact]
    public async Task Disabling_sends_enabled_false_then_logs_out()
    {
        await Connect().Disable(person);
        Assert.Equal([("""{"enabled":false}""", $"PUT {Users}/{person}"), ("", $"POST {Users}/{person}/logout")],
            network.Sent.Skip(1).Select(asked => (asked.Body, asked.Line)));
    }

    [Fact]
    public async Task Enabling_logs_out_then_sends_enabled_true()
    {
        await Connect().Enable(person);
        Assert.Equal([("", $"POST {Users}/{person}/logout"), ("""{"enabled":true}""", $"PUT {Users}/{person}")],
            network.Sent.Skip(1).Select(asked => (asked.Body, asked.Line)));
    }

    [Fact]
    public async Task A_temporary_password_must_be_changed_and_ends_sessions_before_and_after()
    {
        await Connect().SetTemporaryPassword(person, "made-up-password");
        Assert.Equal([$"POST {Users}/{person}/logout", $"PUT {Users}/{person}/reset-password", $"POST {Users}/{person}/logout"],
            network.Sent.Skip(1).Select(asked => asked.Line));
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["type"] = "password", ["temporary"] = true, ["value"] = "made-up-password" },
            JsonNode.Parse(network.Sent.ElementAt(2).Body)));
    }

    [Theory]
    [InlineData(250, 3)]
    [InlineData(200, 3)]
    [InlineData(0, 1)]
    public async Task Accounts_reads_every_page(int accounts, int pages)
    {
        var all = Enumerable.Range(0, accounts).Select(i => new KeycloakAccount(Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddSeconds(i))).ToList();
        network.Answer = PageOf(all);
        Assert.Equal(all, await Connect().Accounts());
        Assert.Equal(Enumerable.Range(0, pages).Select(page => $"GET {Users}?first={page * 100}&max=100"), network.Sent.Skip(1).Select(asked => asked.Line));
    }

    [Fact]
    public async Task Accounts_gives_nobody_when_a_page_fails()
    {
        var all = Enumerable.Range(0, 150).Select(_ => new KeycloakAccount(Guid.NewGuid(), DateTimeOffset.UnixEpoch)).ToList();
        network.Answer = request => request.RequestUri!.Query.Contains("first=100") ? new(HttpStatusCode.BadGateway) : PageOf(all)(request);
        await Assert.ThrowsAsync<HttpRequestException>(Connect().Accounts);
    }

    [Theory]
    [InlineData("offline_access,kitchen-admin", true)]
    [InlineData("kitchen-administrator", false)]
    [InlineData("", false)]
    public async Task An_admin_has_the_role(string roles, bool admin)
    {
        network.Answer = _ => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(roles.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(name => new { id = Guid.NewGuid(), name })),
        };
        Assert.Equal(admin, await Connect().IsAdmin(person));
        Assert.Equal($"GET {Users}/{person}/role-mappings/realm", network.Sent.Last().Line);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task An_account_that_is_not_found_does_not_exist(HttpStatusCode status, bool exists)
    {
        network.Answer = _ => new(status);
        Assert.Equal(exists, await Connect().Exists(person));
        Assert.Equal($"GET {Users}/{person}", network.Sent.Last().Line);
    }

    [Fact]
    public async Task An_account_that_is_gone_already_counts_as_deleted()
    {
        network.Answer = _ => new(HttpStatusCode.NotFound);
        await Connect().Delete(person);
        Assert.Equal($"DELETE {Users}/{person}", network.Sent.Last().Line);
    }

    [Fact]
    public async Task A_realm_that_is_not_found_says_nothing_about_the_account()
    {
        network.TokenStatus = HttpStatusCode.NotFound;
        await Assert.ThrowsAsync<HttpRequestException>(() => Connect().Exists(person));
        await Assert.ThrowsAsync<HttpRequestException>(() => Connect().Delete(person));
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Anything_but_success_throws_and_tells_no_secret(HttpStatusCode status)
    {
        network.Answer = _ => new(status) { Content = new StringContent("made-up-password") };
        var keycloak = Connect();
        foreach (var ask in new[] { () => keycloak.Disable(person), () => keycloak.Enable(person), () => keycloak.SetTemporaryPassword(person, "made-up-password"), keycloak.Accounts, () => keycloak.IsAdmin(person) })
        {
            var failure = (await Assert.ThrowsAsync<HttpRequestException>(ask)).ToString();
            foreach (var secret in new[] { Secret, "token-1", "made-up-password" }) Assert.DoesNotContain(secret, failure);
        }
        // These two say something about an account that isn't found.
        foreach (var ask in new[] { () => keycloak.Exists(person), () => keycloak.Delete(person) })
            if (status != HttpStatusCode.NotFound) await Assert.ThrowsAsync<HttpRequestException>(ask);
        // Each stopped at its first failure. So nobody is enabled, or given a password, while a session may be left.
        Assert.Equal(status == HttpStatusCode.NotFound ? 5 : 7, network.Sent.Count(asked => asked.Line != $"POST {Tokens}"));
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> PageOf(List<KeycloakAccount> all) => request =>
    {
        var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
        var page = all.Skip(int.Parse(query["first"]!)).Take(int.Parse(query["max"]!));
        return new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(page.Select(account => new
            {
                id = account.Id, username = "someone@example.test", enabled = true, createdTimestamp = account.CreatedAt.ToUnixTimeMilliseconds(),
            })),
        };
    };
}

/// <summary>Gives out numbered tokens that last five minutes, and answers everything else as asked, or with 204.</summary>
public sealed class KeycloakNetwork : HttpMessageHandler
{
    private int tokens;

    public ConcurrentQueue<(string Line, string Body, string? Authorization)> Sent { get; } = [];
    public Func<HttpRequestMessage, HttpResponseMessage>? Answer { get; set; }
    public HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;

    /// <summary>Goes before each answer but a token's.</summary>
    public Func<HttpRequestMessage, Task> Before { get; set; } = _ => Task.CompletedTask;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancel);
        Sent.Enqueue(($"{request.Method} {request.RequestUri}", body, request.Headers.Authorization?.ToString()));
        if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
            return new(TokenStatus) { Content = JsonContent.Create(new { access_token = $"token-{++tokens}", expires_in = 300, token_type = "Bearer" }) };
        await Before(request);
        return Answer?.Invoke(request) ?? new(HttpStatusCode.NoContent);
    }
}
