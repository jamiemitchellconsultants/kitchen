using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Kitchen.Api.Tests;

/// <summary>A group with someone who owns it. The client is theirs, and its paths start inside the group.</summary>
public record Household(Guid Group, Guid Owner, HttpClient Client);

/// <summary>Runs the real API against the PostgreSQL in ConnectionStrings__Kitchen, with made-up people signed in.</summary>
public class KitchenFactory : WebApplicationFactory<Program>
{
    private static readonly WebApplicationFactoryClientOptions Plain = new() { AllowAutoRedirect = false, HandleCookies = false };

    public Dictionary<string, string> Settings { get; } = [];

    public IEnumerable<RouteEndpoint> Endpoints =>
        Services.GetRequiredService<EndpointDataSource>().Endpoints.Cast<RouteEndpoint>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (name, value) in Settings) builder.UseSetting(name, value);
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

    public HttpClient Nobody() => CreateClient(Plain);

    /// <summary>Someone signed in, who need not be in the database.</summary>
    public HttpClient As(Guid person, bool admin = false) =>
        SignedIn(person, admin ? [new(Claims.Admin, "true")] : []);

    /// <summary>A script with one of the person's access keys.</summary>
    public HttpClient WithKey(Guid person, Guid group, GroupRole role) =>
        SignedIn(person, [new(Claims.KeyGroup, group.ToString()), new(Claims.KeyRole, role.Text())]);

    public static HttpClient Inside(Guid group, HttpClient client)
    {
        client.BaseAddress = new Uri(client.BaseAddress!, $"/api/groups/{group}/");
        return client;
    }

    public async Task AddMember(Guid group, Guid person, GroupRole role)
    {
        await Run("insert into people (id, name, email) values ($1, 'Made-up person', $2)", person, $"{person:n}@example.test");
        await Run("insert into members (group_id, person_id, role) values ($1, $2, $3)", group, person, role.Text());
    }

    public Task Deactivate(Guid person) => Run("update people set deactivated_at = now() where id = $1", person);

    public async Task Run(string sql, params object[] values)
    {
        await using var command = Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new() { Value = value });
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    // The real cookie, sealed the way the API seals it, so that the tests go through the real sign-in check.
    private HttpClient SignedIn(Guid person, Claim[] more)
    {
        const string scheme = "kitchen";
        var cookie = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
        var identity = new ClaimsIdentity(
            [new(Claims.Sub, person.ToString()), new(Claims.Name, "Made-up person"), new(Claims.Email, $"{person:n}@example.test"), .. more], scheme);
        var client = Nobody();
        client.DefaultRequestHeaders.Add("Cookie",
            $"{cookie.Cookie.Name}={cookie.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(identity), scheme))}");
        return client;
    }
}
