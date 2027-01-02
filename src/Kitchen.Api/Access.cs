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
    /// <summary>
    /// When they signed in to Kitchen. It stays the same for as long as the session lasts. For an agent, when its token
    /// was made.
    /// </summary>
    public const string SignedInAt = "signed_in_at";
    /// <summary>What an agent may do, by Keycloak's name for it. A person has none.</summary>
    public const string AgentScope = "agent_scope";
}

/// <summary>
/// Whoever is signed in, or whose agent this is. An agent has no name or email here. The scanner is an agent without an
/// <see cref="AgentScope"/>, so ask <see cref="IsAgent"/> whether this is a person.
/// </summary>
public record Visitor(Guid Person, string Name, string Email, bool Admin, AgentScope? AgentScope, bool IsScanner, DateTime? SignedInAt)
{
    public bool IsAgent => IsScanner || AgentScope is not null;

    /// <summary>Locking a design keeps it as it is, so an agent needs leave to do anything before it can change that.</summary>
    public bool MayLock => !IsAgent || AgentScope is Api.AgentScope.All;

    /// <summary>A note that is replaced can't be had back, so an agent with less than leave to do anything only adds them.</summary>
    public bool MayReplaceNotes => !IsAgent || AgentScope is Api.AgentScope.All;
}

/// <summary>Endpoint metadata: the least that someone must be able to do in the group.</summary>
public record Needed(GroupRole Role);

/// <summary>Endpoint metadata: the least that an agent must be allowed to do.</summary>
public record NeededOfAgents(AgentScope Scope);

/// <summary>Endpoint metadata: the scanner is let in.</summary>
public record ScannerPath;

/// <summary>Endpoint metadata: agents are refused.</summary>
public record PeopleOnlyPath;

/// <summary>Endpoint metadata: only a signed-in admin gets in.</summary>
public record AdminOnlyPath;

/// <summary>Decides who can reach what.</summary>
public static class Access
{
    /// <summary>Names the limit on how often someone can have a shop's page read for them.</summary>
    public const string ReadingLinks = "reading-links";

    /// <summary>
    /// Everything a group owns goes in here. Each path must say what it <see cref="Needs{TBuilder}"/>. Whether they may use it
    /// is settled before what they send is read, so nothing in that can change the answer. Only the limit on how often
    /// (<see cref="ReadingLinks"/>) comes first, and it counts by who is signed in, whatever group they ask for.
    /// </summary>
    public static RouteGroupBuilder MapGroupApi(this WebApplication app)
    {
        var group = app.MapGroup("/api/groups/{group:guid}");
        ((IEndpointConventionBuilder)group).Finally(endpoint =>
        {
            var rule = Rule.Of(endpoint.Metadata)
                ?? throw new InvalidOperationException($"{endpoint.DisplayName} doesn't say who may use it. Add .Needs(...).");
            CheckFirst(endpoint, http => Refusal(http, rule));
        });
        return group;
    }

    /// <summary>
    /// Everything for admins goes in here. To anyone else who is signed in, these paths don't exist, and an admin's agent
    /// is no admin.
    /// </summary>
    public static RouteGroupBuilder MapAdminApi(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin").WithMetadata(new AdminOnlyPath());
        ((IEndpointConventionBuilder)admin).Finally(endpoint => CheckFirst(endpoint, http => Task.FromResult(
            http.Visitor() is { Admin: true, IsAgent: false } ? null : Results.NotFound())));
        return admin;
    }

    public static TBuilder Needs<TBuilder>(this TBuilder builder, GroupRole role) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new Needed(role));

    /// <summary>
    /// Lets in agents with less than <see cref="AgentScope.All"/>, which a path in a group needs if it doesn't say. It does
    /// nothing outside a group.
    /// </summary>
    public static TBuilder Agents<TBuilder>(this TBuilder builder, AgentScope scope) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new NeededOfAgents(scope));

    /// <summary>
    /// Lets in the iPhone scanner, which a path in a group refuses if it doesn't say. What other agents need stays as it
    /// was. It does nothing outside a group.
    /// </summary>
    public static TBuilder Scanner<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new ScannerPath());

    /// <summary>Refuses agents. In a group, whether their person is in it is checked first.</summary>
    public static TBuilder PeopleOnly<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new PeopleOnlyPath());
        builder.Finally(endpoint =>
        {
            if (endpoint.Metadata.Any(said => said is NeededOfAgents or ScannerPath))
                throw new InvalidOperationException($"{endpoint.DisplayName} is for people only, and lets agents in. Remove one of them.");
            CheckFirst(endpoint, http => Task.FromResult(http.IsSignedIn() && http.Visitor().IsAgent ? NotForAgents() : null));
        });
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
        var scope = Claim(Claims.AgentScope);
        var isScanner = scope == AgentScopes.Rooms;
        return new(
            Guid.Parse(Claim(Claims.Sub) ?? throw new InvalidOperationException("Nobody is signed in.")),
            Claim(Claims.Name) ?? "", Claim(Claims.Email) ?? "", Claim(Claims.Admin) == "true",
            scope is null || isScanner ? null : AgentScopes.Named[scope], isScanner,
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
        var rule = Rule.Of(http.GetEndpoint()?.Metadata ?? []);
        return (rule is null ? null : await Refusal(http, rule)) ?? Results.NotFound();
    }

    private static IResult NotForAgents() => Results.Problem("An agent can't do this. Sign in on Kitchen's page instead.", statusCode: 403);

    public static IResult NotTheOwner() => Results.Problem("Only the group's owner can do this.", statusCode: 403);

    public static bool IsSignedIn(this HttpContext http) => http.User.Identity is { IsAuthenticated: true };

    private static Task<bool> IsStillSignedIn(this HttpContext http)
    {
        var visitor = http.Visitor();
        // A session that doesn't say when it started counts as the oldest.
        return http.RequestServices.GetRequiredService<AccountStore>().IsActive(visitor.Person, visitor.SignedInAt ?? DateTime.UnixEpoch);
    }

    /// <summary>What a path in a group asks for. Without a scope, no agent gets in but the scanner, which has a word of its own.</summary>
    private sealed record Rule(GroupRole Role, AgentScope? Agents, bool Scanner)
    {
        /// <summary>Returns null when the path doesn't say who may use it.</summary>
        public static Rule? Of(IEnumerable<object> metadata)
        {
            if (metadata.OfType<Needed>().LastOrDefault() is not { } needed) return null;
            if (metadata.OfType<PeopleOnlyPath>().Any()) return new(needed.Role, null, false);
            return new(needed.Role, metadata.OfType<NeededOfAgents>().LastOrDefault()?.Scope ?? AgentScope.All,
                metadata.OfType<ScannerPath>().Any());
        }
    }

    private static async Task<IResult?> Refusal(HttpContext http, Rule needed)
    {
        if (!http.IsSignedIn()) return Results.Unauthorized();
        var visitor = http.Visitor();
        var group = Guid.Parse((string)http.Request.RouteValues["group"]!);
        if (await http.RequestServices.GetRequiredService<AccountStore>().RoleOf(group, visitor.Person) is not { } role)
            return Results.NotFound();
        if (visitor.IsAgent && !(visitor.IsScanner ? needed.Scanner : visitor.AgentScope >= needed.Agents)) return NotForAgents();
        if (role < needed.Role)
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
