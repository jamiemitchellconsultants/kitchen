using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Kitchen.Api.Tests;

/// <summary>Deletes accounts that nobody invited, and no others.</summary>
public class CleanUpTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    /// <summary>A database of its own, because the time here is later, and links that other tests made would have expired.</summary>
    private EmptyDatabase database = null!;

    public async ValueTask InitializeAsync() => database = await EmptyDatabase.Create();

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private KitchenFactory Start(FakeTimeProvider? clock = null) =>
        new() { Clock = clock ?? new FakeTimeProvider(Now), Settings = { ["ConnectionStrings:Kitchen"] = database.Connection } };

    private static CleanUp CleanUpOf(KitchenFactory api) => api.Services.GetServices<IHostedService>().OfType<CleanUp>().Single();

    /// <summary>An account that nobody invited, two days old.</summary>
    private static Guid Stranger(KitchenFactory api)
    {
        var account = new KeycloakAccount(Guid.NewGuid(), Now.AddDays(-2));
        api.KeycloakAdmin.Everyone.Add(account);
        return account.Id;
    }

    private static List<Guid> Deleted(KitchenFactory api) =>
        [.. api.KeycloakAdmin.Asked.Where(asked => asked.What == "delete").Select(asked => asked.Person)];

    [Theory]
    [InlineData(23, false, false)]
    [InlineData(25, false, true)]
    [InlineData(6 * 24 + 23, false, true)]
    [InlineData(7 * 24 + 1, false, false)]
    [InlineData(48, true, false)]
    public void Only_accounts_that_nobody_invited_go(int hoursOld, bool known, bool goes)
    {
        var account = new KeycloakAccount(Guid.NewGuid(), Now.AddHours(-hoursOld));
        Assert.Equal(goes, CleanUp.IsUninvited(account, known ? new HashSet<Guid> { account.Id } : [], Now));
    }

    [Fact]
    public async Task Only_strangers_are_deleted()
    {
        await using var api = Start();
        var (home, stranger) = (await api.NewHousehold(), Stranger(api));
        var (admin, _) = await api.NewAdmin();
        var shutOut = (await api.NewHousehold()).Owner;
        await api.Deactivate(shutOut);
        api.KeycloakAdmin.Everyone.AddRange(new[] { home.Owner, admin, shutOut }.Select(id => new KeycloakAccount(id, Now.AddDays(-2))));
        api.KeycloakAdmin.Everyone.AddRange([new(Guid.NewGuid(), Now.AddHours(-1)), new(Guid.NewGuid(), Now.AddDays(-30))]);

        await CleanUpOf(api).Run(Stop);
        Assert.Equal([stranger], Deleted(api));
        Assert.Contains(api.Logged, line => line.Contains("Deleted 1 "));
        Assert.DoesNotContain(api.Logged, line => line.Contains(stranger.ToString()));
    }

    [Fact]
    public async Task Admins_are_spared()
    {
        await using var api = Start();
        var (admin, stranger) = (Stranger(api), Stranger(api));
        api.KeycloakAdmin.Admins.Add(admin);
        await CleanUpOf(api).Run(Stop);
        Assert.Equal([stranger], Deleted(api));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("is admin")]
    public async Task One_failed_deletion_does_not_stop_the_rest(string fails)
    {
        await using var api = Start();
        var (first, second, third) = (Stranger(api), Stranger(api), Stranger(api));
        api.KeycloakAdmin.Before = (what, person) =>
            what == fails && person == second ? throw new HttpRequestException("Connection refused") : Task.CompletedTask;
        await CleanUpOf(api).Run(Stop);
        // One that may be an admin is left alone.
        Assert.Equal(fails == "delete" ? [first, second, third] : [first, third], Deleted(api));
        Assert.Contains(api.Logged, line => line.Contains("Deleted 2 "));
    }

    [Fact]
    public async Task The_last_failure_is_logged_without_saying_who_or_where()
    {
        await using var api = Start();
        var (first, second) = (Stranger(api), Stranger(api));
        async Task<string> Logs(Exception failure)
        {
            api.Logged.Clear();
            api.KeycloakAdmin.Before = (what, person) => what != "delete" ? Task.CompletedTask
                : throw (person == first ? new InvalidOperationException("The first failure") : failure);
            await CleanUpOf(api).Run(Stop);
            return Assert.Single(api.Logged, line => line.Contains("Could not delete 2 "));
        }

        var where = $"(keycloak.example.test:443) /users/{second} token-1";
        var refused = await Logs(new HttpRequestException(where, null, HttpStatusCode.Forbidden));
        var absent = await Logs(new HttpRequestException(HttpRequestError.ConnectionError, where));
        var late = await Logs(new TaskCanceledException(where));
        Assert.Contains("403", refused);
        Assert.Contains("ConnectionError", absent);
        Assert.Contains("TaskCanceledException", late);
        foreach (var line in new[] { refused, absent, late })
            foreach (var secret in new[] { "keycloak.example.test", second.ToString(), "token-1" }) Assert.DoesNotContain(secret, line);
    }

    [Fact]
    public async Task Someone_who_accepts_while_it_runs_is_spared()
    {
        await using var api = Start();
        var (home, first, second) = (await api.NewHousehold(), Stranger(api), Stranger(api));
        api.KeycloakAdmin.Before = (what, person) =>
            what == "is admin" && person == second ? api.AddMember(home.Group, second, GroupRole.View) : Task.CompletedTask;
        await CleanUpOf(api).Run(Stop);
        Assert.Equal([first], Deleted(api));
    }

    [Fact]
    public async Task The_clean_up_still_knows_someone_deleted()
    {
        await using var api = Start();
        var ((_, admin), person) = (await api.NewAdmin(), Stranger(api));
        await api.AddMember((await api.NewHousehold()).Group, person, GroupRole.Edit);
        (await admin.PostAsync($"/api/admin/people/{person}/deactivate", null, Stop)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/people/{person}", Stop)).StatusCode);

        // Keycloak still lists the account, as from a copy that it read earlier.
        for (var i = 0; i < 2; i++) await CleanUpOf(api).Run(Stop);
        Assert.Equal(["disable", "delete"], api.KeycloakAdmin.AskedAbout(person));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Labels_of_links_that_are_not_open_go(bool keycloakAnswers)
    {
        await using var api = Start();
        var home = await api.NewHousehold();
        // As they were kept before, when a label stayed for good.
        await api.Run($"""
            insert into invitations (id, token_hash, label, group_id, role, created_by, expires_at, accepted_at, accepted_by, cancelled_at)
            select gen_random_uuid(), uuid_send(gen_random_uuid()), label, $1, 'view', $2, '{Now:O}'::timestamptz + expires, used, case when used is not null then $2 end, cancelled
            from (values ('Open', interval '1 second', null::timestamptz, null::timestamptz), ('Expired', interval '0', null, null),
                ('Used', interval '1 day', now(), null), ('Cancelled', interval '1 day', null, now())) old (label, expires, used, cancelled)
            """, home.Group, home.Owner);
        if (!keycloakAnswers) api.KeycloakAdmin.GoAway();
        for (var i = 0; i < 2; i++)
        {
            await CleanUpOf(api).Run(Stop);
            Assert.Equal(["", "", "", "Open"], await api.Read<string>("select label from invitations order by label"));
        }
    }

    [Fact]
    public async Task It_runs_every_hour_and_outlives_an_absent_Keycloak()
    {
        var clock = new FakeTimeProvider(Now);
        await using var api = Start(clock);
        api.Settings["CleanUp:Every"] = "";
        var stranger = Stranger(api);
        static Task Until(Func<bool> done) => KitchenFactory.Until(() => Task.FromResult(done()));

        api.KeycloakAdmin.GoAway();
        Assert.Equal(HttpStatusCode.OK, (await api.Nobody().GetAsync("/health", Stop)).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Empty(api.KeycloakAdmin.Asked);
        clock.Advance(TimeSpan.FromMinutes(1));
        await Until(() => api.Logged.Any(line => line.Contains("Connection refused")));
        Assert.Empty(Deleted(api));
        Assert.Equal(HttpStatusCode.OK, (await api.Nobody().GetAsync("/health", Stop)).StatusCode);

        api.KeycloakAdmin.ComeBack();
        clock.Advance(TimeSpan.FromHours(1));
        await Until(() => Deleted(api).Count > 0);
        Assert.Equal([stranger], Deleted(api));
    }

    [Fact]
    public async Task It_never_runs_in_tests_that_do_not_ask()
    {
        var clock = new FakeTimeProvider(Now);
        await using var api = Start(clock);
        Stranger(api);
        Assert.Equal(HttpStatusCode.OK, (await api.Nobody().GetAsync("/health", Stop)).StatusCode);
        clock.Advance(TimeSpan.FromDays(365));
        await Task.Delay(50, Stop);
        Assert.Empty(api.KeycloakAdmin.Asked);
    }
}
