namespace Kitchen.Api;

/// <summary>
/// Deletes the Keycloak accounts of people who registered without an invitation. Anyone in Kitchen's database accepted
/// one, or is an admin, and is never deleted. It also empties the labels of links that have expired.
/// </summary>
public sealed class CleanUp(
    IKeycloak keycloak, AccountStore accounts, InvitationStore invitations, TimeProvider clock, IConfiguration settings, ILogger<CleanUp> log) : BackgroundService
{
    private readonly PeriodicTimer timer = new(settings.GetValue<TimeSpan?>("CleanUp:Every") ?? TimeSpan.FromHours(1), clock);

    /// <summary>
    /// A new account has a day to accept an invitation. One over a week old should have gone already, so the database may
    /// be an old copy that doesn't know who was invited.
    /// </summary>
    public static bool IsUninvited(KeycloakAccount account, IReadOnlySet<Guid> known, DateTimeOffset now) =>
        !known.Contains(account.Id) && now - account.CreatedAt >= TimeSpan.FromDays(1) && now - account.CreatedAt <= TimeSpan.FromDays(7);

    public override void Dispose()
    {
        timer.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (await timer.WaitForNextTickAsync(stop)) await Run(stop);
    }

    internal async Task Run(CancellationToken stop)
    {
        // First, because it needs nothing of Keycloak.
        try
        {
            await invitations.ForgetLabels();
        }
        catch (Exception e)
        {
            log.LogWarning("The labels of links that don't work any more could not be emptied: {Why}", e.Message);
        }

        List<KeycloakAccount> uninvited;
        try
        {
            // All of them are read before any is deleted, because deleting moves the rest up a page.
            var all = await keycloak.Accounts();
            var known = await accounts.Known();
            uninvited = [.. all.Where(account => IsUninvited(account, known, clock.GetUtcNow()))];
        }
        catch (Exception e)
        {
            log.LogWarning("The clean-up deleted nobody, because the accounts could not be read: {Why}", e.Message);
            return;
        }

        var (deleted, failed, why) = (0, 0, "");
        foreach (var account in uninvited)
        {
            if (stop.IsCancellationRequested) break;
            try
            {
                if (await keycloak.IsAdmin(account.Id)) continue;
                // Last, because they may have accepted an invitation since.
                if (await accounts.IsKnown(account.Id)) continue;
                await keycloak.Delete(account.Id);
                deleted++;
            }
            catch (Exception e)
            {
                failed++;
                why = Reason(e);
            }
        }
        if (deleted > 0) log.LogInformation("Deleted {Count} accounts that nobody invited.", deleted);
        if (failed > 0) log.LogWarning("Could not delete {Count} accounts that nobody invited. The last failure: {Why}", failed, why);
    }

    // Not the exception's own message, which can hold an address.
    private static string Reason(Exception e) => e switch
    {
        HttpRequestException { StatusCode: { } status } => $"Keycloak answered {(int)status}",
        HttpRequestException http => $"Keycloak could not be reached ({http.HttpRequestError})",
        _ => e.GetType().Name,
    };
}
