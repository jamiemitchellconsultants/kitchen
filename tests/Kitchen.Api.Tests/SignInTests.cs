using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Kitchen.Api.Tests;

/// <summary>Signs in through a stand-in for Keycloak, and checks what a session is and isn't good for.</summary>
public class SignInTests(KitchenFactory factory) : IClassFixture<KitchenFactory>
{
    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;

    private static JsonObject Hob() => new()
    {
        ["name"] = "Made-up hob", ["kind"] = "appliance", ["model"] = "hobInduction", ["width"] = 590, ["depth"] = 520, ["height"] = 60,
    };

    private static async Task<Dictionary<string, StringValues>> AskedOfKeycloak(HttpClient client, string path)
    {
        var response = await client.GetAsync(path, Stop);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith($"{KeycloakStandIn.Realm}/protocol/openid-connect/auth?", response.Headers.Location!.ToString());
        return QueryHelpers.ParseQuery(response.Headers.Location.Query);
    }

    private static async Task<JsonObject> Me(HttpClient client) => (await client.GetFromJsonAsync<JsonObject>("/api/me", Stop))!;

    private static async Task<object?> One(KitchenFactory api, string sql, params object[] values)
    {
        await using var command = api.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new() { Value = value });
        return await command.ExecuteScalarAsync(Stop);
    }

    private static Task<object?> Rows(KitchenFactory api, Guid person) => One(api, "select count(*) from people where id = $1", person);

    private static IEnumerable<string> CookiesSet(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [];

    private static string? SessionSet(HttpResponseMessage response) =>
        CookiesSet(response).SingleOrDefault(cookie => cookie.StartsWith($"{SignIn.Session}=", StringComparison.Ordinal));

    private AuthenticationTicket Unseal(string cookie) => Unseal(factory, cookie);

    private static AuthenticationTicket Unseal(KitchenFactory api, string cookie) =>
        api.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(SignIn.Session)
            .TicketDataFormat.Unprotect(cookie.Split('=', 2)[1].Split(';')[0])!;

    [Fact]
    public async Task Sign_in_goes_to_Keycloak()
    {
        var asked = await AskedOfKeycloak(factory.Nobody(), "/sign-in");
        Assert.Equal("code", asked["response_type"]);
        Assert.Equal("S256", asked["code_challenge_method"]);
        Assert.NotEmpty(asked["code_challenge"].ToString());
        Assert.Equal("kitchen", asked["client_id"]);
        Assert.Equal("openid profile email", asked["scope"]);
        Assert.Equal("http://localhost/signin-oidc", asked["redirect_uri"]);
        Assert.DoesNotContain("prompt", asked.Keys);
    }

    [Fact]
    public async Task Creating_an_account_asks_for_registration()
    {
        Assert.Equal("create", (await AskedOfKeycloak(factory.Nobody(), "/sign-in?create=true&returnUrl=/invite"))["prompt"]);
        Assert.DoesNotContain("prompt", (await AskedOfKeycloak(factory.Nobody(), "/sign-in?create=false")).Keys);
    }

    [Theory]
    [InlineData("https://evil.example.test")]
    [InlineData("//evil.example.test")]
    [InlineData("/\\evil.example.test")]
    [InlineData("/\t/evil.example.test")]
    [InlineData("evil")]
    public async Task Only_this_site_can_be_returned_to(string to) => Assert.Equal(HttpStatusCode.BadRequest,
        (await factory.Nobody().GetAsync($"/sign-in?returnUrl={Uri.EscapeDataString(to)}", Stop)).StatusCode);

    [Fact]
    public async Task Signing_in_comes_back_to_the_same_page()
    {
        var (home, browser) = (await factory.NewHousehold(), factory.Browser());
        var back = await factory.SignInAs(browser, home.Owner, "Jo Smith", "jo@example.test", returnUrl: "/invite?from=post");
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.Equal("/invite?from=post", back.Headers.Location!.ToString());
        Assert.True(JsonNode.DeepEquals(new JsonObject
        {
            ["id"] = home.Owner.ToString(), ["name"] = "Jo Smith", ["email"] = "jo@example.test", ["admin"] = false,
            ["groups"] = new JsonArray(new JsonObject { ["id"] = home.Group.ToString(), ["name"] = "Made-up family", ["role"] = "owner" }),
        }, await Me(browser)));
        // What the database knew before was made up by the factory.
        Assert.Equal("Jo Smith jo@example.test", await One(factory, "select name || ' ' || email from people where id = $1", home.Owner));
    }

    [Fact]
    public async Task A_session_keeps_only_the_ID_token_and_lasts_14_days()
    {
        var back = await factory.SignInAs(factory.Browser(), Guid.NewGuid());
        var cookie = SessionSet(back)!;
        foreach (var part in new[] { "httponly", "samesite=lax", "expires=" }) Assert.Contains(part, cookie);
        Assert.DoesNotContain("; secure", cookie);

        var session = Unseal(cookie);
        Assert.Equal("id_token", Assert.Single(session.Properties.GetTokens()).Name);
        Assert.Equal(TimeSpan.FromDays(14), session.Properties.ExpiresUtc - session.Properties.IssuedUtc);
        Assert.Equal([Claims.Email, Claims.Name, Claims.SignedInAt, Claims.Sub], session.Principal.Claims.Select(claim => claim.Type).Order());
    }

    [Fact]
    public async Task A_visit_keeps_a_session_going()
    {
        async Task<string?> Renewed(TimeSpan ago)
        {
            var issued = DateTimeOffset.UtcNow - ago;
            var client = factory.As(Guid.NewGuid(), properties: new() { IssuedUtc = issued, ExpiresUtc = issued.AddDays(14), IsPersistent = true });
            return SessionSet(await client.GetAsync("/api/me", Stop));
        }

        Assert.Null(await Renewed(TimeSpan.FromHours(1)));
        var renewed = Unseal((await Renewed(TimeSpan.FromDays(2)))!);
        Assert.InRange(renewed.Properties.ExpiresUtc!.Value, DateTimeOffset.UtcNow.AddDays(13.9), DateTimeOffset.UtcNow.AddDays(14.1));
    }

    [Fact]
    public async Task Renewing_a_session_keeps_when_they_signed_in()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var api = new KitchenFactory { Clock = clock };
        var browser = api.Browser();
        string SignedInAt(HttpResponseMessage response) => Unseal(api, SessionSet(response)!).Principal.FindFirst(Claims.SignedInAt)!.Value;

        var first = SignedInAt(await api.SignInAs(browser, Guid.NewGuid()));
        Assert.Equal(clock.GetUtcNow().UtcDateTime.ToString("O"), first);
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(first, SignedInAt(await browser.GetAsync("/api/me", Stop)));
    }

    [Fact]
    public async Task Opening_the_page_counts_as_a_visit_at_most_once_an_hour()
    {
        var home = await factory.NewHousehold();
        async Task<TimeSpan> Since(string ago)
        {
            await factory.Run($"update people set last_seen_at = now() - interval '{ago}' where id = $1", home.Owner);
            Assert.Equal(HttpStatusCode.OK, (await home.Client.GetAsync("/api/me", Stop)).StatusCode);
            return Assert.Single(await factory.Read<TimeSpan>("select now() - last_seen_at from people where id = $1", home.Owner));
        }

        Assert.InRange(await Since("59 minutes"), TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(60));
        Assert.InRange(await Since("61 minutes"), TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task The_first_admin_owns_the_kitchen_that_was_here_before()
    {
        await using var database = await EmptyDatabase.Create();
        await using var api = new KitchenFactory { Settings = { ["ConnectionStrings:Kitchen"] = database.Connection } };
        await api.Run("insert into groups (id, name) values ($1, 'My kitchen')", Guid.NewGuid());

        // Someone who was never invited, and an admin who is shut out, don't get it.
        await api.SignInAs(api.Browser(), Guid.NewGuid());
        var shutOut = Guid.NewGuid();
        await api.Run("insert into people (id, name, email, deactivated_at) values ($1, 'Shut out', 'out@example.test', now())", shutOut);
        await api.SignInAs(api.Browser(), shutOut, roles: ["kitchen-admin"]);
        await api.Services.GetRequiredService<AccountStore>().SignedIn(shutOut, "Back again", "out@example.test", admin: true);
        Assert.Equal(0L, await One(api, "select count(*) from members"));

        var (first, second) = (api.Browser(), api.Browser());
        await api.SignInAs(first, Guid.NewGuid(), roles: ["offline_access", "kitchen-admin"]);
        await api.SignInAs(second, Guid.NewGuid(), roles: ["kitchen-admin"]);
        var mine = Assert.Single((await Me(first))["groups"]!.AsArray())!;
        Assert.Equal("My kitchen", (string?)mine["name"]);
        Assert.Equal("owner", (string?)mine["role"]);
        Assert.True((bool)(await Me(first))["admin"]!);
        Assert.Empty((await Me(second))["groups"]!.AsArray());
        Assert.True((bool)(await Me(second))["admin"]!);

        // Signing in again changes nothing.
        await api.SignInAs(first, (Guid)(await Me(first))["id"]!, roles: ["kitchen-admin"]);
        Assert.Equal(1L, await One(api, "select count(*) from members"));
    }

    [Fact]
    public async Task Admins_who_sign_in_together_get_one_owner()
    {
        await using var database = await EmptyDatabase.Create();
        await using var api = new KitchenFactory { Settings = { ["ConnectionStrings:Kitchen"] = database.Connection } };
        await api.Run("insert into groups (id, name) values ($1, 'My kitchen')", Guid.NewGuid());
        var accounts = api.Services.GetRequiredService<AccountStore>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => accounts.SignedIn(Guid.NewGuid(), $"Admin {i}", $"{i}@example.test", admin: true)));
        Assert.Equal(1L, await One(api, "select count(*) from members"));
        Assert.Equal(8L, await One(api, "select count(*) from people"));
    }

    [Fact]
    public async Task An_admin_has_no_way_into_other_groups()
    {
        await using var database = await EmptyDatabase.Create();
        await using var api = new KitchenFactory { Settings = { ["ConnectionStrings:Kitchen"] = database.Connection } };
        var (home, browser) = (await api.NewHousehold(), api.Browser());
        await api.SignInAs(browser, Guid.NewGuid(), roles: ["kitchen-admin"]);
        Assert.True((bool)(await Me(browser))["admin"]!);
        Assert.Empty((await Me(browser))["groups"]!.AsArray());
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/api/groups/{home.Group}/rooms", Stop)).StatusCode);
    }

    [Fact]
    public async Task Signing_in_without_an_invitation_gives_nothing()
    {
        var (person, browser) = (Guid.NewGuid(), factory.Browser());
        await factory.SignInAs(browser, person, roles: ["kitchen-administrator"]);
        var me = await Me(browser);
        Assert.Equal(person, (Guid)me["id"]!);
        Assert.False((bool)me["admin"]!);
        Assert.Empty(me["groups"]!.AsArray());
        Assert.Equal(0L, await Rows(factory, person));
    }

    [Fact]
    public async Task Someone_deactivated_cannot_sign_in_again()
    {
        var (home, browser) = (await factory.NewHousehold(), factory.Browser());
        await factory.Deactivate(home.Owner);
        var back = await factory.SignInAs(browser, home.Owner, "New name", roles: ["kitchen-admin"]);
        // The same as for any other failure, so it doesn't say why.
        Assert.Equal("/?signIn=failed", back.Headers.Location!.ToString());
        Assert.Null(SessionSet(back));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me", Stop)).StatusCode);
        Assert.Equal("Made-up person", await One(factory, "select name from people where id = $1", home.Owner));
    }

    [Fact]
    public async Task An_account_without_a_usable_id_is_refused()
    {
        var browser = factory.Browser();
        var sent = await browser.GetAsync("/sign-in?returnUrl=/invite", Stop);
        var back = await browser.GetAsync(factory.Keycloak.Accept(sent.Headers.Location!, new() { ["sub"] = "someone" }), Stop);
        Assert.Equal("/invite?signIn=failed", back.Headers.Location!.ToString());
        Assert.Null(SessionSet(back));
    }

    [Theory]
    [InlineData("access_denied")]
    [InlineData("temporarily_unavailable")]
    [InlineData("made-up-words")]
    public async Task A_sign_in_that_Keycloak_refuses_comes_back_and_says_so(string error)
    {
        await using var api = new KitchenFactory();
        var browser = api.Browser();
        var asked = await AskedOfKeycloak(browser, "/sign-in?returnUrl=/invite%3Ffrom%3Dpost");
        var back = await browser.GetAsync(
            $"/signin-oidc?error={error}&error_description=Not+for+the+page&state={Uri.EscapeDataString(asked["state"].ToString())}", Stop);
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.Equal("/invite?from=post&signIn=failed", back.Headers.Location!.ToString());
        Assert.Null(SessionSet(back));
        // Anyone can write what is in the address, so none of it goes in the log.
        Assert.Contains(api.Logged, line => line.Contains("A sign-in failed: Keycloak sent them back without signing them in"));
        Assert.All(api.Logged, line => Assert.DoesNotContain(new[] { error, "Not for the page" }, line.Contains));
    }

    [Fact]
    public async Task When_Keycloak_is_away_signing_in_comes_back_and_says_so()
    {
        await using var api = new KitchenFactory { KeycloakIsAway = true };
        foreach (var (asked, back) in new[] { ("/sign-in", "/?signIn=failed"), ("/sign-in?create=true&returnUrl=/invite", "/invite?signIn=failed") })
        {
            var response = await api.Browser().GetAsync(asked, Stop);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal(back, response.Headers.Location!.ToString());
        }
        Assert.Contains(api.Logged, line => line.Contains("Keycloak couldn't be asked to sign someone in"));
        Assert.Equal(HttpStatusCode.BadRequest, (await api.Browser().GetAsync("/sign-in?returnUrl=//evil.example.test", Stop)).StatusCode);
    }

    [Fact]
    public async Task When_Keycloak_goes_away_during_a_sign_in_it_comes_back_and_says_so()
    {
        await using var api = new KitchenFactory();
        api.Keycloak.Meanwhile = () => throw new HttpRequestException("Connection refused");
        var back = await api.SignInAs(api.Browser(), Guid.NewGuid(), returnUrl: "/invite");
        Assert.Equal("/invite?signIn=failed", back.Headers.Location!.ToString());
        Assert.Null(SessionSet(back));
        Assert.Contains(api.Logged, line => line.Contains("A sign-in failed: Keycloak didn't answer."));
    }

    [Fact]
    public async Task A_sign_in_started_elsewhere_is_refused()
    {
        var browser = factory.Browser();
        var sent = await factory.Nobody().GetAsync("/sign-in", Stop);
        var back = await browser.GetAsync(factory.Keycloak.Accept(sent.Headers.Location!, new() { ["sub"] = Guid.NewGuid().ToString() }), Stop);
        Assert.Equal("/?signIn=failed", back.Headers.Location!.ToString());
        Assert.Null(SessionSet(back));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me", Stop)).StatusCode);
    }

    [Fact]
    public async Task Signing_out_ends_the_session_and_then_Keycloaks()
    {
        var browser = factory.Browser();
        await factory.SignInAs(browser, Guid.NewGuid());
        var token = factory.Keycloak.IdToken;
        var response = await browser.PostAsync("/sign-out", null, Stop);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var url = new Uri((string)(await response.Content.ReadFromJsonAsync<JsonObject>(Stop))!["url"]!);
        Assert.Equal($"{KeycloakStandIn.Realm}/protocol/openid-connect/logout", url.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal("kitchen", query["client_id"]);
        Assert.Equal("http://localhost/", query["post_logout_redirect_uri"]);
        Assert.Equal(token, query["id_token_hint"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me", Stop)).StatusCode);

        // Kitchen's own session may have ended first.
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/sign-out", null, Stop)).StatusCode);
    }

    [Fact]
    public async Task Another_site_cannot_sign_someone_out()
    {
        var browser = factory.Browser();
        await factory.SignInAs(browser, Guid.NewGuid());
        var request = new HttpRequestMessage(HttpMethod.Post, "/sign-out") { Headers = { { "Origin", "https://evil.example.test" } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync(request, Stop)).StatusCode);
        Assert.Null(SessionSet(await browser.GetAsync("/signout-oidc", Stop)));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/me", Stop)).StatusCode);
    }

    [Fact]
    public async Task A_change_from_another_site_is_refused()
    {
        var home = await factory.NewHousehold();
        async Task<HttpStatusCode> Ask(HttpMethod method, string? origin, string? fetchSite = null)
        {
            var request = new HttpRequestMessage(method, "products") { Content = method == HttpMethod.Post ? JsonContent.Create(Hob()) : null };
            home.Client.DefaultRequestHeaders.Remove("Origin");
            if (origin is not null) request.Headers.Add("Origin", origin);
            if (fetchSite is not null) request.Headers.Add("Sec-Fetch-Site", fetchSite);
            return (await home.Client.SendAsync(request, Stop)).StatusCode;
        }

        foreach (var other in new[] { "https://evil.example.test", "null", "https://localhost", "http://localhost:8080", "http://localhost.example.test", "" })
            Assert.Equal(HttpStatusCode.Forbidden, await Ask(HttpMethod.Post, other));
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(HttpMethod.Post, null));
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(HttpMethod.Post, null, "cross-site"));
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(HttpMethod.Post, null, "same-site"));
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(HttpMethod.Post, "https://evil.example.test", "same-origin"));
        Assert.Empty((await home.Client.GetFromJsonAsync<JsonArray>("products", Stop))!);

        Assert.Equal(HttpStatusCode.Created, await Ask(HttpMethod.Post, "http://localhost"));
        Assert.Equal(HttpStatusCode.Created, await Ask(HttpMethod.Post, null, "same-origin"));
        Assert.Equal(HttpStatusCode.OK, await Ask(HttpMethod.Get, null));
        Assert.Equal(HttpStatusCode.OK, await Ask(HttpMethod.Get, "https://evil.example.test", "cross-site"));
    }

    [Fact]
    public async Task A_session_is_refused_from_another_site_whatever_else_is_sent()
    {
        var (home, browser) = (await factory.NewHousehold(), factory.Browser());
        await factory.SignInAs(browser, home.Owner);
        browser.DefaultRequestHeaders.Remove("Origin");
        async Task<HttpStatusCode> Add(string origin, string? authorization)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/groups/{home.Group}/products") { Content = JsonContent.Create(Hob()) };
            request.Headers.Add("Origin", origin);
            if (authorization is not null) Assert.True(request.Headers.TryAddWithoutValidation("Authorization", authorization));
            return (await browser.SendAsync(request, Stop)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await Add("https://evil.example.test", null));
        Assert.Equal(HttpStatusCode.Created, await Add("http://localhost", null));
        // With any of these it is no longer the session's request, so it is nobody's.
        foreach (var authorization in new[] { "Basic bm9ib2R5", "Bearer something-else" })
            foreach (var origin in new[] { "https://evil.example.test", "http://localhost" })
                Assert.Equal(HttpStatusCode.Unauthorized, await Add(origin, authorization));
    }

    [Fact]
    public async Task A_request_meant_for_someone_else_is_refused_before_it_does_anything()
    {
        var home = await factory.NewHousehold();
        var other = await factory.NewHousehold();
        async Task<HttpResponseMessage> Ask(HttpMethod method, string path, params string[] person)
        {
            var request = new HttpRequestMessage(method, path) { Content = method == HttpMethod.Post ? JsonContent.Create(Hob()) : null };
            if (person.Length > 0) Assert.True(request.Headers.TryAddWithoutValidation("X-Kitchen-Person", person));
            return await home.Client.SendAsync(request, Stop);
        }

        foreach (var wrong in new[] { [other.Owner.ToString()], [Guid.Empty.ToString()], ["someone"], new[] { home.Owner.ToString(), other.Owner.ToString() } })
            foreach (var (method, path) in new[] { (HttpMethod.Post, "products"), (HttpMethod.Get, "products"), (HttpMethod.Get, "/api/me"), (HttpMethod.Post, "/sign-out"), (HttpMethod.Get, "/api/nothing") })
            {
                var refused = await Ask(method, path, wrong);
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
                Assert.Equal("someoneElse", (string?)(await refused.Content.ReadFromJsonAsync<JsonObject>(Stop))!["code"]);
                Assert.Null(SessionSet(refused));
            }
        Assert.Empty((await home.Client.GetFromJsonAsync<JsonArray>("products", Stop))!);

        Assert.Equal(HttpStatusCode.Created, (await Ask(HttpMethod.Post, "products", home.Owner.ToString())).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Ask(HttpMethod.Post, "products", home.Owner.ToString().ToUpperInvariant())).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Ask(HttpMethod.Post, "products")).StatusCode);
    }

    [Fact]
    public async Task Who_a_request_is_meant_for_changes_nothing_for_agents_or_when_signed_out()
    {
        var home = await factory.NewHousehold();
        var agent = factory.Agent(home.Owner, "kitchen:view");
        agent.DefaultRequestHeaders.Add("X-Kitchen-Person", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync($"/api/groups/{home.Group}/products", Stop)).StatusCode);

        // Nobody, and someone whose session has ended, are told that they are signed out.
        await factory.Deactivate(home.Owner);
        foreach (var client in new[] { factory.Nobody(), home.Client })
        {
            client.DefaultRequestHeaders.Add("X-Kitchen-Person", Guid.NewGuid().ToString());
            var refused = await client.GetAsync("/api/me", Stop);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.DoesNotContain("someoneElse", await refused.Content.ReadAsStringAsync(Stop));
        }
    }

    [Fact]
    public async Task Behind_a_proxy_the_address_is_the_one_the_browser_used()
    {
        await using var api = new KitchenFactory { Settings = { ["ForwardedHeaders_Enabled"] = "true", ["AllowedHosts"] = "kitchen.example.test" } };
        var client = api.Nobody();
        client.BaseAddress = new("http://kitchen.example.test");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        var sent = await client.GetAsync("/sign-in", Stop);
        Assert.Equal("https://kitchen.example.test/signin-oidc", QueryHelpers.ParseQuery(sent.Headers.Location!.Query)["redirect_uri"]);
        Assert.All(CookiesSet(sent), cookie => Assert.Contains("; secure; samesite=lax", cookie));

        var owner = api.As((await api.NewHousehold()).Owner);
        owner.BaseAddress = client.BaseAddress;
        owner.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        async Task<HttpStatusCode> SignOut(string origin)
        {
            owner.DefaultRequestHeaders.Remove("Origin");
            owner.DefaultRequestHeaders.Add("Origin", origin);
            return (await owner.PostAsync("/sign-out", null, Stop)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.Forbidden, await SignOut("http://kitchen.example.test"));
        Assert.Equal(HttpStatusCode.OK, await SignOut("https://kitchen.example.test"));
    }

    [Fact]
    public async Task Without_a_proxy_nobody_can_say_what_address_they_used()
    {
        var client = factory.Nobody();
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.Add("X-Forwarded-Host", "evil.example.test");
        Assert.Equal("http://localhost/signin-oidc", (await AskedOfKeycloak(client, "/sign-in"))["redirect_uri"]);
    }

    [Fact]
    public async Task Sessions_survive_a_restart()
    {
        await using var database = await EmptyDatabase.Create();
        KitchenFactory Start() => new() { Settings = { ["ConnectionStrings:Kitchen"] = database.Connection } };
        string cookie;
        await using (var before = Start())
            cookie = SessionSet(await before.SignInAs(before.Browser(), Guid.NewGuid()))!.Split(';')[0];

        async Task<HttpStatusCode> Use(KitchenFactory api)
        {
            var client = api.Nobody();
            client.DefaultRequestHeaders.Add("Cookie", cookie);
            return (await client.GetAsync("/api/me", Stop)).StatusCode;
        }
        await using (var after = Start())
        {
            Assert.Equal(HttpStatusCode.OK, await Use(after));
            // The keys are in the database and nowhere else, such as a folder that goes with the container.
            await after.Run("delete from session_keys");
        }
        await using var without = Start();
        Assert.Equal(HttpStatusCode.Unauthorized, await Use(without));
    }

    [Fact]
    public async Task Pages_carry_security_headers()
    {
        var home = await factory.NewHousehold();
        (await home.Client.PutAsync("notes/a.png?title=A&section=photos", new ByteArrayContent([1]), Stop)).EnsureSuccessStatusCode();
        // Found, not signed in, not found, refused, and sent elsewhere.
        foreach (var (client, path) in new (HttpClient, string)[]
            { (factory.Nobody(), "/health"), (factory.Nobody(), "/api/me"), (home.Client, "notes/a.png"), (home.Client, "/nothing"), (factory.Nobody(), "/sign-in?returnUrl=x"), (factory.Nobody(), "/sign-in") })
        {
            var response = await client.GetAsync(path, Stop);
            string Header(string name) => Assert.Single(response.Headers.GetValues(name));
            Assert.Equal("default-src 'self'; img-src 'self' https: data: blob:; style-src 'self' 'unsafe-inline'; connect-src 'self' data: blob:; " +
                "object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'self'", Header("Content-Security-Policy"));
            Assert.Equal("nosniff", Header("X-Content-Type-Options"));
            Assert.Equal("same-origin", Header("Referrer-Policy"));
        }
    }

    [Fact]
    public async Task Only_notes_are_kept_by_the_browser_which_asks_before_using_them()
    {
        var home = await factory.NewHousehold();
        (await home.Client.PutAsync("notes/a.png?title=A&section=photos", new ByteArrayContent([1]), Stop)).EnsureSuccessStatusCode();
        static string Kept(HttpResponseMessage response) => string.Join(", ", response.Headers.NonValidated["Cache-Control"]);

        var note = await home.Client.GetAsync("notes/a.png", Stop);
        Assert.Equal("private, no-cache", Kept(note));
        var again = new HttpRequestMessage(HttpMethod.Get, "notes/a.png") { Headers = { IfNoneMatch = { note.Headers.ETag! } } };
        var unchanged = await home.Client.SendAsync(again, Stop);
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        Assert.Equal("private, no-cache", Kept(unchanged));

        foreach (var path in new[] { "notes", "notes/none.png", "products", "/api/me", "/api/nothing" })
            Assert.Equal("no-store", Kept(await home.Client.GetAsync(path, Stop)));
        Assert.Equal("no-store", Kept(await factory.Nobody().GetAsync("/api/me", Stop)));
        // An answer that the error page writes.
        Assert.Equal("no-store", Kept(await home.Client.PostAsync("products", new StringContent("{", null, "application/json"), Stop)));
    }

    [Fact]
    public async Task The_invitation_and_privacy_pages_are_the_planner()
    {
        var folder = Directory.CreateTempSubdirectory("kitchen-page-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "index.html"), "<title>Kitchen planner</title>", Stop);
            await using var api = new KitchenFactory { Settings = { ["webroot"] = folder.FullName } };
            foreach (var path in new[] { "/", "/invite", "/invite?from=post", "/privacy", "/privacy/", "/Privacy" })
            {
                var response = await api.Nobody().GetAsync(path, Stop);
                Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
                Assert.Equal("<title>Kitchen planner</title>", await response.Content.ReadAsStringAsync(Stop));
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_room_in_the_address_is_still_there_after_signing_in()
    {
        var room = $"/#room/{Guid.NewGuid()}/{Guid.NewGuid()}";
        var back = await factory.SignInAs(factory.Browser(), Guid.NewGuid(), returnUrl: room);
        Assert.Equal(room, back.Headers.Location!.ToString());
        await using var api = new KitchenFactory { KeycloakIsAway = true };
        var failed = await api.Browser().GetAsync($"/sign-in?returnUrl={Uri.EscapeDataString(room)}", Stop);
        Assert.Equal($"/?signIn=failed{room[1..]}", failed.Headers.Location!.ToString());
    }

    [Theory]
    [InlineData("SignIn:Authority", "SignIn__Authority")]
    [InlineData("SignIn:ClientId", "SignIn__ClientId")]
    [InlineData("SignIn:ClientSecret", "SignIn__ClientSecret")]
    public async Task A_missing_setting_stops_the_start_and_is_named(string setting, string named)
    {
        await using var api = new KitchenFactory { Settings = { [setting] = "" } };
        Assert.Contains(named, Assert.ThrowsAny<Exception>(() => api.Services).ToString());
    }

    [Fact]
    public async Task Nothing_secret_is_logged()
    {
        await using var api = new KitchenFactory();
        var browser = api.Browser();
        var back = await api.SignInAs(browser, Guid.NewGuid());
        await browser.GetAsync("/api/me", Stop);

        // One that Keycloak refuses, because the code was used before.
        var used = back.RequestMessage!.RequestUri!.Query;
        var sent = await browser.GetAsync("/sign-in", Stop);
        var state = QueryHelpers.ParseQuery(sent.Headers.Location!.Query)["state"].ToString();
        var refused = await browser.GetAsync($"/signin-oidc?code={QueryHelpers.ParseQuery(used)["code"]}&state={Uri.EscapeDataString(state)}", Stop);
        Assert.Equal("/?signIn=failed", refused.Headers.Location!.ToString());
        Assert.Contains(api.Logged, line => line.Contains("A sign-in failed: Keycloak didn't accept the code"));
        await browser.PostAsync("/sign-out", null, Stop);

        var secrets = api.Keycloak.Secrets.Append("made-up-client-secret").Append(state).Append(SessionSet(back)!.Split('=', 2)[1].Split(';')[0]).ToList();
        Assert.Equal(7, secrets.Count);
        Assert.All(api.Logged, line => Assert.DoesNotContain(secrets, line.Contains));
    }
}
