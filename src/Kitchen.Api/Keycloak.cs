using System.Net;
using System.Text.Json.Serialization;

namespace Kitchen.Api;

public record KeycloakAccount(Guid Id, DateTimeOffset CreatedAt);

/// <summary>What Kitchen asks of Keycloak's admin API. Each throws when Keycloak doesn't confirm all of it.</summary>
public interface IKeycloak
{
    /// <summary>Disables the account, then ends its sessions.</summary>
    Task Disable(Guid person);
    /// <summary>
    /// Ends the account's sessions, then enables it. Disabling may not have ended them, and a browser that is still signed
    /// in to Keycloak comes back without a password.
    /// </summary>
    Task Enable(Guid person);
    /// <summary>
    /// Sets a password that must be changed at the next sign-in. It ends the account's sessions before and after, because
    /// a browser that is still signed in to Keycloak would be asked to choose the new password.
    /// </summary>
    Task SetTemporaryPassword(Guid person, string password);
    Task<List<KeycloakAccount>> Accounts();
    Task<bool> IsAdmin(Guid person);
    /// <summary>False once the account has been deleted.</summary>
    Task<bool> Exists(Guid person);
    /// <summary>An account that is gone already counts as deleted.</summary>
    Task Delete(Guid person);
}

/// <summary>Asks as Kitchen's own client, whose service account may manage the people in its realm.</summary>
public sealed class Keycloak : IKeycloak, IDisposable
{
    private const int PageSize = 100;
    private const string Realms = "/realms/";
    private const string AdminRealms = "/admin/realms/";

    private readonly HttpClient http;
    private readonly TimeProvider clock;
    private readonly string users;
    private readonly string tokens;
    private readonly Dictionary<string, string?> asking;
    private KeptToken? kept;

    // Following a redirect would turn a change into a page that was read, which looks like success.
    public Keycloak(IConfiguration settings, TimeProvider clock)
        : this(settings, clock, new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
    }

    /// <summary>For tests, which answer without a network.</summary>
    internal Keycloak(IConfiguration settings, TimeProvider clock, HttpMessageHandler handler)
    {
        this.clock = clock;
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var api = settings["SignIn:AdminApi"] is { Length: > 0 } set ? set : settings["SignIn:Authority"]!.Replace(Realms, AdminRealms);
        api = api.TrimEnd('/');
        if (!api.Contains(AdminRealms)) throw new InvalidOperationException($"Set SignIn__AdminApi to an address with {AdminRealms} in it.");
        users = $"{api}/users";
        // Asked for where it is used, because Keycloak can be known by more than one name.
        tokens = $"{api.Replace(AdminRealms, Realms)}/protocol/openid-connect/token";
        asking = new()
        {
            ["grant_type"] = "client_credentials",
            // Without it, the admin API refuses the token.
            ["scope"] = "kc-admin-api",
            ["client_id"] = settings["SignIn:ClientId"],
            ["client_secret"] = settings["SignIn:ClientSecret"],
        };
    }

    public async Task Disable(Guid person)
    {
        await Change(HttpMethod.Put, $"/{person}", new { enabled = false });
        await EndSessions(person);
    }

    public async Task Enable(Guid person)
    {
        await EndSessions(person);
        await Change(HttpMethod.Put, $"/{person}", new { enabled = true });
    }

    public async Task SetTemporaryPassword(Guid person, string password)
    {
        await EndSessions(person);
        await Change(HttpMethod.Put, $"/{person}/reset-password", new { type = "password", temporary = true, value = password });
        await EndSessions(person);
    }

    public async Task<List<KeycloakAccount>> Accounts()
    {
        var accounts = new List<KeycloakAccount>();
        for (var first = 0; ; first += PageSize)
        {
            var page = await Read<List<Account>>($"?first={first}&max={PageSize}");
            accounts.AddRange(page.Select(account => new KeycloakAccount(account.Id, DateTimeOffset.FromUnixTimeMilliseconds(account.CreatedTimestamp))));
            if (page.Count < PageSize) return accounts;
        }
    }

    public async Task<bool> IsAdmin(Guid person) =>
        (await Read<List<RealmRole>>($"/{person}/role-mappings/realm")).Any(role => role.Name == SignIn.AdminRole);

    public async Task<bool> Exists(Guid person)
    {
        using var response = await Ask(HttpMethod.Get, $"/{person}");
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task Delete(Guid person)
    {
        using var response = await Ask(HttpMethod.Delete, $"/{person}");
        if (response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
    }

    public void Dispose() => http.Dispose();

    private Task EndSessions(Guid person) => Change(HttpMethod.Post, $"/{person}/logout");

    private async Task Change(HttpMethod method, string path, object? body = null) => (await Send(method, path, body)).Dispose();

    private async Task<T> Read<T>(string path)
    {
        using var response = await Send(HttpMethod.Get, path);
        return await ReadBody<T>(response);
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null) =>
        (await Ask(method, path, body)).EnsureSuccessStatusCode();

    private async Task<HttpResponseMessage> Ask(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, users + path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new("Bearer", await Token());
        var response = await http.SendAsync(request);
        // Keycloak may have been given new keys since, so the next request asks for another.
        if (response.StatusCode == HttpStatusCode.Unauthorized) kept = null;
        return response;
    }

    private async Task<string> Token()
    {
        var now = clock.GetUtcNow();
        if (kept is { } token && now < token.Until) return token.Value;
        using var response = await http.PostAsync(tokens, new FormUrlEncodedContent(asking));
        var given = await ReadBody<GivenToken>(response.EnsureSuccessStatusCode());
        // Half a minute is for clocks that differ, and for the request to get there.
        kept = new(given.Value, now.AddSeconds(given.Seconds - 30));
        return given.Value;
    }

    private static async Task<T> ReadBody<T>(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<T>() ?? throw new HttpRequestException("Keycloak's answer was empty.");

    private record KeptToken(string Value, DateTimeOffset Until);

    private record GivenToken(
        [property: JsonPropertyName("access_token")] string Value, [property: JsonPropertyName("expires_in")] int Seconds);

    private record Account(Guid Id, long CreatedTimestamp);

    private record RealmRole(string Name);
}
