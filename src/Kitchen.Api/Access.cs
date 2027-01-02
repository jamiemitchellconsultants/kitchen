using System.Globalization;
using System.Security.Claims;

namespace Kitchen.Api;

/// <summary>What a sign-in says about someone. It never says what they can do in a group: the database does.</summary>
public static class Claims
{
    /// <summary>The person's id, which is Keycloak's.</summary>
    public const string Sub = "sub";
    public const string Name = "name";
    public const string Email = "email";
    /// <summary>"true" for an admin.</summary>
    public const string Admin = "admin";
    /// <summary>When they signed in to Kitchen. It stays the same for as long as the session lasts.</summary>
    public const string SignedInAt = "signed_in_at";
    /// <summary>An access key has both of these, and a person has neither.</summary>
    public const string KeyRole = "key_role";
    public const string KeyGroup = "key_group";
}

/// <summary>Whoever is signed in, or whose access key this is.</summary>
public record Visitor(
    Guid Person, string Name, string Email, bool Admin, GroupRole? KeyRole, Guid? KeyGroup, DateTime? SignedInAt)
{
    public bool IsKey => KeyRole is not null || KeyGroup is not null;
}

/// <summary>Endpoint metadata: the least that someone must be able to do in the group.</summary>
public record Needed(GroupRole Role);

/// <summary>Endpoint metadata: access keys are refused.</summary>
public record PeopleOnlyPath;

/// <summary>Endpoint metadata: only a signed-in admin gets in.</summary>
public record AdminOnlyPath;

/// <summary>Decides who can reach what.</summary>
public static class Access
{
    /// <summary>Names the limit on how often someone can have a shop's page read for them.</summary>
    public const string ReadingLinks = "reading-links";

    /// <summary>
    /// Everything a group owns goes in here. Each path must say what it <see cref="Needs{TBuilder}"/>. Who is asking
    /// is settled before their request is read, so nothing they send can change the answer.
    /// </summary>
    public static RouteGroupBuilder MapGroupApi(this WebApplication app)
    {
        var group = app.MapGroup("/api/groups/{group:guid}");
        ((IEndpointConventionBuilder)group).Finally(endpoint =>
        {
            var needed = endpoint.Metadata.OfType<Needed>().LastOrDefault()
                ?? throw new InvalidOperationException($"{endpoint.DisplayName} doesn't say who may use it. Add .Needs(...).");
            CheckFirst(endpoint, http => Refusal(http, needed.Role));
        });
        return group;
    }

    /// <summary>
    /// Everything for admins goes in here. To anyone else who is signed in, these paths don't exist, and an admin's
    /// access key is no admin.
    /// </summary>
    public static RouteGroupBuilder MapAdminApi(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin").WithMetadata(new AdminOnlyPath());
        ((IEndpointConventionBuilder)admin).Finally(endpoint => CheckFirst(endpoint, http => Task.FromResult(
            http.Visitor() is { Admin: true, IsKey: false } ? null : Results.NotFound())));
        return admin;
    }

    public static TBuilder Needs<TBuilder>(this TBuilder builder, GroupRole role) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new Needed(role));

    /// <summary>Refuses access keys. In a group, whether the key belongs to the group is checked first.</summary>
    public static TBuilder PeopleOnly<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new PeopleOnlyPath());
        builder.Finally(endpoint => CheckFirst(endpoint, http => Task.FromResult(
            http.IsSignedIn() && http.Visitor().IsKey ? Results.Problem("An access key can't do this. Sign in instead.", statusCode: 403) : null)));
        return builder;
    }

    /// <summary>Makes every path now, so that one that doesn't say who may use it stops the start.</summary>
    public static void CheckPaths(this WebApplication app)
    {
        foreach (var source in ((IEndpointRouteBuilder)app).DataSources) _ = source.Endpoints;
    }

    /// <summary>
    /// Treats someone deactivated, or whose session was ended, as not signed in, whatever they ask for. It goes between
    /// authentication and authorisation. It can't see a sign-in that an endpoint asks for by scheme, so never name one in a policy.
    /// </summary>
    public static void UseDeactivation(this WebApplication app) => app.Use(async (http, next) =>
    {
        if (http.IsSignedIn() && !await http.IsStillSignedIn())
            http.User = new ClaimsPrincipal(new ClaimsIdentity());
        await next(http);
    });

    /// <summary>Only for someone signed in.</summary>
    public static Visitor Visitor(this HttpContext http)
    {
        string? Claim(string type) => http.User.FindFirst(type)?.Value;
        return new(
            Guid.Parse(Claim(Claims.Sub) ?? throw new InvalidOperationException("Nobody is signed in.")),
            Claim(Claims.Name) ?? "", Claim(Claims.Email) ?? "", Claim(Claims.Admin) == "true",
            Claim(Claims.KeyRole) is { } role ? GroupRoles.Read(role) : null,
            Claim(Claims.KeyGroup) is { } group ? Guid.Parse(group) : null,
            Claim(Claims.SignedInAt) is { } time ? DateTime.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null);
    }

    /// <summary>What the visitor can do in the group they asked for. Only for paths in <see cref="MapGroupApi"/>.</summary>
    public static GroupRole Role(this HttpContext http) =>
        http.Items[typeof(GroupRole)] as GroupRole? ?? throw new InvalidOperationException("This path is not in a group.");

    /// <summary>
    /// Why a change was refused when it came to be made, after the visitor was let in. Someone may have changed what
    /// they can do, or deleted the group, in between.
    /// </summary>
    public static async Task<IResult> RefusalNow(this HttpContext http)
    {
        if (!await http.IsStillSignedIn()) return Results.Unauthorized();
        var needed = http.GetEndpoint()?.Metadata.GetMetadata<Needed>();
        return (needed is null ? null : await Refusal(http, needed.Role)) ?? Results.NotFound();
    }

    public static IResult NotTheOwner() => Results.Problem("Only the group's owner can do this.", statusCode: 403);

    public static bool IsSignedIn(this HttpContext http) => http.User.Identity is { IsAuthenticated: true };

    private static Task<bool> IsStillSignedIn(this HttpContext http)
    {
        var visitor = http.Visitor();
        // A key has no session. A session that doesn't say when it started counts as the oldest.
        return http.RequestServices.GetRequiredService<AccountStore>()
            .IsActive(visitor.Person, visitor.IsKey ? null : visitor.SignedInAt ?? DateTime.UnixEpoch);
    }

    private static async Task<IResult?> Refusal(HttpContext http, GroupRole needed)
    {
        if (!http.IsSignedIn()) return Results.Unauthorized();
        var visitor = http.Visitor();
        var group = Guid.Parse((string)http.Request.RouteValues["group"]!);
        if (await http.RequestServices.GetRequiredService<AccountStore>().RoleOf(group, visitor.Person) is not { } role)
            return Results.NotFound();
        if (visitor.IsKey)
        {
            if (visitor.KeyGroup != group || visitor.KeyRole is not { } most) return Results.NotFound();
            if (most < role) role = most;
        }
        if (role < needed)
            return role == GroupRole.View
                ? Results.Problem("You can look at this kitchen, but not change it.", statusCode: 403)
                : NotTheOwner();
        http.Items[typeof(GroupRole)] = role;
        return null;
    }

    // Not an endpoint filter, because those run after the request's body has been read, and a body that can't be
    // read would then answer before this does.
    private static void CheckFirst(EndpointBuilder endpoint, Func<HttpContext, Task<IResult?>> check)
    {
        var handle = endpoint.RequestDelegate!;
        endpoint.RequestDelegate = async http =>
        {
            if (await check(http) is { } refusal) await refusal.ExecuteAsync(http);
            else await handle(http);
        };
    }
}
