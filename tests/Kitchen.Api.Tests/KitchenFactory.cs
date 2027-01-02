using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Kitchen.Api.Tests;

/// <summary>A group with someone who owns it. The client is theirs, and its paths start inside the group.</summary>
public record Household(Guid Group, Guid Owner, HttpClient Client);

/// <summary>Runs the real API against the PostgreSQL in ConnectionStrings__Kitchen, with made-up people signed in.</summary>
public class KitchenFactory : WebApplicationFactory<Program>
{
    public Dictionary<string, string> Settings { get; } = new()
    {
        ["SignIn:Authority"] = KeycloakStandIn.Realm,
        ["SignIn:ClientSecret"] = "made-up-client-secret",
        ["SignIn:AgentAudience"] = KeycloakStandIn.AgentAudience,
        // Never, unless a test asks for it.
        ["CleanUp:Every"] = Timeout.InfiniteTimeSpan.ToString(),
        // Every test shares the admins' list, and what earlier runs left on it.
        ["Limits:Invitations"] = int.MaxValue.ToString(),
    };

    public KeycloakStandIn Keycloak { get; } = new();

    public KeycloakAdminStandIn KeycloakAdmin { get; } = new();

    /// <summary>Used in place of the stand-in above. Set before the first request.</summary>
    public IKeycloak? OtherKeycloakAdmin { get; init; }

    /// <summary>
    /// Answers when the API asks for the keys that agents' tokens are signed with. Set before the first request. Without
    /// it, the API is given the stand-in's.
    /// </summary>
    public HttpMessageHandler? AgentKeys { get; init; }

    /// <summary>Answers in place of every shop's site. Set before the first request.</summary>
    public HttpMessageHandler? Shops { get; init; }

    /// <summary>Nobody can sign in, because Keycloak doesn't answer the API. Set before the first request.</summary>
    public bool KeycloakIsAway { get; init; }

    /// <summary>Set before the first request, to move the time. Agents' tokens go by the real time.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>Everything the API has logged, at the levels its own settings allow.</summary>
    public ConcurrentQueue<string> Logged { get; } = [];

    public IEnumerable<RouteEndpoint> Endpoints =>
        Services.GetRequiredService<EndpointDataSource>().Endpoints.Cast<RouteEndpoint>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (name, value) in Settings) builder.UseSetting(name, value);
        builder.ConfigureLogging(logging => logging.AddProvider(new Listener(Logged)));
        builder.ConfigureTestServices(services =>
        {
            if (Clock is not null) services.AddSingleton(Clock);
            if (Shops is not null) services.AddSingleton(new PageFetcher(Shops));
            services.AddSingleton(OtherKeycloakAdmin ?? KeycloakAdmin);
            services.Configure<OpenIdConnectOptions>(SignIn.Keycloak, options =>
            {
                if (!KeycloakIsAway) options.Configuration = Keycloak.Metadata;
                options.BackchannelHttpHandler = KeycloakIsAway ? new Away() : Keycloak;
            });
            services.Configure<JwtBearerOptions>(SignIn.Agent, options =>
            {
                if (AgentKeys is null) options.Configuration = Keycloak.Metadata;
                else options.BackchannelHttpHandler = AgentKeys;
            });
        });
    }

    public async Task<Household> NewHousehold()
    {
        var (group, owner) = (Guid.NewGuid(), Guid.NewGuid());
        await Run("insert into groups (id, name) values ($1, 'Made-up family')", group);
        await AddMember(group, owner, GroupRole.Owner);
        return new(group, owner, Inside(group, As(owner)));
    }

    /// <summary>Someone new in the group. The client's paths start inside it.</summary>
    public async Task<HttpClient> Join(Guid group, GroupRole role)
    {
        var person = Guid.NewGuid();
        await AddMember(group, person, role);
        return Inside(group, As(person));
    }

    public HttpClient Nobody() => CreateClient(Options(handleCookies: false));

    /// <summary>A browser that keeps its cookies, on a page of this site. Nobody is signed in yet.</summary>
    public HttpClient Browser() => OnThisSite(CreateClient(Options(handleCookies: true)));

    /// <summary>Signs in through the stand-in for Keycloak. Gives what the API answers when the browser comes back.</summary>
    public async Task<HttpResponseMessage> SignInAs(HttpClient browser, Guid person, string name = "Made-up person",
        string email = "made-up@example.test", string[]? roles = null, string returnUrl = "/")
    {
        var stop = TestContext.Current.CancellationToken;
        var sent = await browser.GetAsync($"/sign-in?returnUrl={Uri.EscapeDataString(returnUrl)}", stop);
        Assert.Equal(HttpStatusCode.Redirect, sent.StatusCode);
        return await browser.GetAsync(Keycloak.Accept(sent.Headers.Location!, new()
        {
            ["sub"] = person.ToString(), ["name"] = name, ["email"] = email, ["roles"] = roles ?? [],
        }), stop);
    }

    /// <summary>Someone signed in, who need not be in the database.</summary>
    public HttpClient As(Guid person, bool admin = false, AuthenticationProperties? properties = null) =>
        SignedIn(person, admin ? [new(Claims.Admin, "true")] : [], properties);

    /// <summary>An admin, whom the database knows because they have signed in. They are in no group.</summary>
    public async Task<(Guid Id, HttpClient Client)> NewAdmin()
    {
        var admin = Guid.NewGuid();
        await AddPerson(admin);
        return (admin, As(admin, admin: true));
    }

    /// <summary>A script or AI agent that someone signed in, such as with the scope "kitchen:edit".</summary>
    public HttpClient Agent(Guid person, string scope) => WithToken(Keycloak.AccessToken(person, scope));

    /// <summary>Sends the token, and nothing that a browser would.</summary>
    public HttpClient WithToken(string token)
    {
        var client = Nobody();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {token}");
        return client;
    }

    public static HttpClient Inside(Guid group, HttpClient client)
    {
        client.BaseAddress = new Uri(client.BaseAddress!, $"/api/groups/{group}/");
        return client;
    }

    public async Task AddMember(Guid group, Guid person, GroupRole role)
    {
        await AddPerson(person);
        await Run("insert into members (group_id, person_id, role) values ($1, $2, $3)", group, person, role.Text());
    }

    private Task AddPerson(Guid person) =>
        Run("insert into people (id, name, email) values ($1, 'Made-up person', $2)", person, $"{person:n}@example.test");

    public Task Deactivate(Guid person) => Run("update people set deactivated_at = now() where id = $1", person);

    /// <summary>The first column of every row.</summary>
    public async Task<List<T>> Read<T>(string sql, params object[] values)
    {
        var stop = TestContext.Current.CancellationToken;
        await using var command = Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new() { Value = value });
        await using var reader = await command.ExecuteReaderAsync(stop);
        var rows = new List<T>();
        while (await reader.ReadAsync(stop)) rows.Add(reader.GetFieldValue<T>(0));
        return rows;
    }

    public async Task Run(string sql, params object[] values)
    {
        await using var command = Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new() { Value = value });
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Makes a change and saves it only once the request is waiting for it, or has answered. That is how things go when
    /// the request starts first and the change is saved first. What comes next, if anything, is done just before saving.
    /// </summary>
    public async Task<T> AskDuring<T>(string change, Func<Task<T>> ask, string? next = null)
    {
        var stop = TestContext.Current.CancellationToken;
        await using var connection = await Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(stop);
        await using var transaction = await connection.BeginTransactionAsync(stop);
        await using (var command = new NpgsqlCommand(change, connection)) await command.ExecuteNonQueryAsync(stop);
        var asked = ask();
        while (!asked.IsCompleted
            && !(await Read<bool>("select exists (select from pg_stat_activity where $1 = any(pg_blocking_pids(pid)))", connection.ProcessID)).Single())
            await Task.Delay(5, stop);
        if (next is not null)
            await using (var command = new NpgsqlCommand(next, connection)) await command.ExecuteNonQueryAsync(stop);
        await transaction.CommitAsync(stop);
        return await asked;
    }

    /// <summary>Waits for something that happens by itself, and fails if it takes more than 10 seconds.</summary>
    public static async Task Until(Func<Task<bool>> done)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        late.CancelAfter(TimeSpan.FromSeconds(10));
        while (!await done()) await Task.Delay(5, late.Token);
    }

    // On the real web server, the address is known only once it has started.
    private WebApplicationFactoryClientOptions Options(bool handleCookies) =>
        new() { AllowAutoRedirect = false, HandleCookies = handleCookies, BaseAddress = ClientOptions.BaseAddress };

    private static HttpClient OnThisSite(HttpClient client)
    {
        client.DefaultRequestHeaders.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        return client;
    }

    // The real cookie, sealed the way the API seals it, so that the tests go through the real sign-in check.
    private HttpClient SignedIn(Guid person, Claim[] more, AuthenticationProperties? properties = null)
    {
        const string scheme = SignIn.Session;
        var cookie = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
        var now = Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var identity = new ClaimsIdentity(
            [new(Claims.Sub, person.ToString()), new(Claims.Name, "Made-up person"), new(Claims.Email, $"{person:n}@example.test"),
                new(Claims.SignedInAt, now.ToString("O")), .. more], scheme);
        var client = OnThisSite(Nobody());
        client.DefaultRequestHeaders.Add("Cookie",
            $"{cookie.Cookie.Name}={cookie.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(identity), properties, scheme))}");
        return client;
    }

    private sealed class Away : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            throw new HttpRequestException("Connection refused");
    }

    private sealed class Listener(ConcurrentQueue<string> logged) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> text) =>
            logged.Enqueue($"{text(state, exception)} {exception}");
        public void Dispose() { }
    }
}

/// <summary>Answers as Keycloak does when a code is exchanged for a token.</summary>
public sealed class KeycloakStandIn : HttpMessageHandler
{
    public const string Realm = "https://keycloak.example.test/realms/kitchen";

    /// <summary>The address that agents' tokens are made for.</summary>
    public const string AgentAudience = "https://kitchen.example.test/mcp";

    private readonly RsaSecurityKey key = NewKey();
    private readonly ConcurrentDictionary<string, (Dictionary<string, object> Person, string Challenge)> waiting = [];

    public KeycloakStandIn()
    {
        Metadata = new()
        {
            Issuer = Realm,
            AuthorizationEndpoint = $"{Realm}/protocol/openid-connect/auth",
            TokenEndpoint = $"{Realm}/protocol/openid-connect/token",
            // Keycloak offers this, and the API must still use the plain sign-in address.
            PushedAuthorizationRequestEndpoint = $"{Realm}/protocol/openid-connect/ext/par/request",
        };
        Metadata.SigningKeys.Add(key);
    }

    public OpenIdConnectConfiguration Metadata { get; }

    /// <summary>What happens once Keycloak has given out the tokens, and before the API has them.</summary>
    public Func<Task>? Meanwhile { get; set; }

    /// <summary>Every code and token given out, none of which should be seen again.</summary>
    public ConcurrentQueue<string> Secrets { get; } = [];

    /// <summary>The ID token given out last.</summary>
    public string? IdToken { get; private set; }

    public static RsaSecurityKey NewKey() => new(RSA.Create(2048)) { KeyId = Guid.NewGuid().ToString("n") };

    /// <summary>
    /// The token that Keycloak gives an agent, with what a real one holds. The last two change what is in it, and who
    /// signed it.
    /// </summary>
    public string AccessToken(Guid person, string scope, Action<JsonObject>? change = null, SecurityKey? signedBy = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var token = new JsonObject
        {
            ["exp"] = now + 300, ["iat"] = now, ["jti"] = Guid.NewGuid().ToString(), ["iss"] = Realm, ["aud"] = AgentAudience,
            ["sub"] = person.ToString(), ["typ"] = "Bearer", ["azp"] = "kitchen-agent", ["sid"] = Guid.NewGuid().ToString(), ["scope"] = scope,
        };
        change?.Invoke(token);
        return new JsonWebTokenHandler().CreateToken(token.ToJsonString(), new SigningCredentials(signedBy ?? key, SecurityAlgorithms.RsaSha256));
    }

    /// <summary>Someone signs in at the address the API sent them to. Gives where Keycloak sends them next.</summary>
    public string Accept(Uri asked, Dictionary<string, object> person)
    {
        var query = QueryHelpers.ParseQuery(asked.Query);
        var code = Guid.NewGuid().ToString("n");
        Secrets.Enqueue(code);
        waiting[code] = (new(person) { ["nonce"] = query["nonce"].ToString() }, query["code_challenge"].ToString());
        return QueryHelpers.AddQueryString(query["redirect_uri"].ToString(),
            new Dictionary<string, string?> { ["code"] = code, ["state"] = query["state"] });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        Assert.Equal(Metadata.TokenEndpoint, request.RequestUri!.ToString());
        var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancel));
        var verifier = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
        if (!waiting.TryRemove(form["code"].ToString(), out var grant) || grant.Challenge != verifier)
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "invalid_grant" }) };

        IdToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Realm, Audience = form["client_id"], Claims = grant.Person,
            SigningCredentials = new(key, SecurityAlgorithms.RsaSha256),
        });
        var (access, refresh) = ($"access-{Guid.NewGuid():n}", $"refresh-{Guid.NewGuid():n}");
        foreach (var secret in new[] { IdToken, access, refresh }) Secrets.Enqueue(secret);
        if (Meanwhile is { } meanwhile) await meanwhile();
        return new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { id_token = IdToken, access_token = access, refresh_token = refresh, token_type = "Bearer", expires_in = 300 }),
        };
    }
}

/// <summary>Does what Keycloak's admin API would, and keeps what it was asked for.</summary>
public sealed class KeycloakAdminStandIn : IKeycloak
{
    /// <summary>Each request in order, such as "disable" and the person's id.</summary>
    public ConcurrentQueue<(string What, Guid Person)> Asked { get; } = [];

    /// <summary>Goes before each answer. It can wait, or throw as an absent Keycloak would.</summary>
    public Func<string, Guid, Task> Before { get; set; } = (_, _) => Task.CompletedTask;

    public List<KeycloakAccount> Everyone { get; } = [];
    public HashSet<Guid> Admins { get; } = [];

    /// <summary>Those whose accounts have been deleted.</summary>
    public HashSet<Guid> Gone { get; } = [];

    public ConcurrentDictionary<Guid, string> Passwords { get; } = [];

    public IEnumerable<string> AskedAbout(Guid person) => Asked.Where(asked => asked.Person == person).Select(asked => asked.What);

    public void GoAway() => Before = (_, _) => throw new HttpRequestException("Connection refused");

    public void ComeBack() => Before = (_, _) => Task.CompletedTask;

    public Task Disable(Guid person) => Ask("disable", person);
    public Task Enable(Guid person) => Ask("enable", person);
    public Task Delete(Guid person) => Ask("delete", person);

    public async Task SetTemporaryPassword(Guid person, string password)
    {
        await Ask("password", person);
        Passwords[person] = password;
    }

    public async Task<List<KeycloakAccount>> Accounts()
    {
        await Ask("accounts", Guid.Empty);
        return [.. Everyone];
    }

    public async Task<bool> IsAdmin(Guid person)
    {
        await Ask("is admin", person);
        return Admins.Contains(person);
    }

    public async Task<bool> Exists(Guid person)
    {
        await Ask("exists", person);
        return !Gone.Contains(person);
    }

    private Task Ask(string what, Guid person)
    {
        Asked.Enqueue((what, person));
        return Before(what, person);
    }
}
