namespace Kitchen.Api;

/// <summary>What the site says about itself, to anyone. Each part is a setting, and is left out when that is empty.</summary>
/// <param name="Operator">Who runs it.</param>
/// <param name="Contact">Where to write to them, such as an email address.</param>
/// <param name="Backups">How long backups are kept, such as "6 months".</param>
/// <param name="ScannerLink">Where to get the iPhone app.</param>
public record SiteDetails(string? Operator, string? Contact, string? Backups, string? ScannerLink);

public static class Site
{
    /// <summary>How long a browser keeps what the site says: five minutes.</summary>
    public const string Kept = "public, max-age=300";

    public static void MapSite(this WebApplication app)
    {
        string? Setting(string name) => app.Configuration[$"Site:{name}"]?.Trim() is { Length: > 0 } value ? value : null;
        var site = new SiteDetails(Setting("Operator"), Setting("Contact"), Setting("Backups"), Setting("ScannerLink"));
        if (site.ScannerLink is { } link && !(link.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(link, UriKind.Absolute, out _)))
            throw new InvalidOperationException("Site__ScannerLink must start with https://.");
        app.MapGet("/api/site", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = Kept;
            return site;
        }).AllowAnonymous().WithTags("Site");
    }
}
