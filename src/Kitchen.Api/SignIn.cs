using System.Security.Claims;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Npgsql;

namespace Kitchen.Api;

/// <summary>Whoever is signed in, or whose agent this is, and the groups they belong to. An agent is no admin.</summary>
public record Me(Guid Id, string Name, string Email, bool Admin, IReadOnlyList<Membership> Groups);

/// <summary>Where the page goes next, to sign out of Keycloak too.</summary>
public record SignedOut(string Url);

/// <summary>Signs people in with Keycloak, and keeps them signed in with a cookie that the page can't read.</summary>
public static class SignIn
{
    /// <summary>The names of the ways to sign in. The first is also the cookie's name.</summary>
    public const string Session = "kitchen";
    public const string Keycloak = "keycloak";
    public const string Agent = "agent";

    private const string SessionOrAgent = "session-or-agent";
    private const string IdToken = "id_token";
    internal const string AdminRole = "kitchen-admin";

    public static void AddSignIn(this WebApplicationBuilder builder)
    {
        string Needed(string name) => builder.Configuration[$"SignIn:{name}"] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Set SignIn__{name}.");
        var (authority, client, secret) = (Needed("Authority"), Needed("ClientId"), Needed("ClientSecret"));
        var metadata = builder.Configuration["SignIn:MetadataAddress"];

        // One default for both, because UseDeactivation only sees whoever the default signs in. A request that says who is
        // asking is never the cookie's, even if what it says is no good.
        var signIn = builder.Services.AddAuthentication(SessionOrAgent).AddPolicyScheme(SessionOrAgent, null, options =>
            options.ForwardDefaultSelector = http => http.Request.Headers.ContainsKey("Authorization") ? Agent : Session);
        signIn.AddAgents(authority, metadata, builder.Configuration["SignIn:AgentAudience"]);
        signIn.AddCookie(Session, options =>
        {
            options.Cookie.Name = Session;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.ExpireTimeSpan = TimeSpan.FromDays(14);
            options.SlidingExpiration = true;
            // By default only a visit in the second week would count.
            options.Events.OnCheckSlidingExpiration = context =>
            {
                context.ShouldRenew = context.ElapsedTime > TimeSpan.FromDays(1);
                return Task.CompletedTask;
            };
            // The page decides what to show someone who isn't signed in, so say so instead of sending them elsewhere.
            options.Events.OnRedirectToLogin = context => Answer(context.Response, 401);
            options.Events.OnRedirectToAccessDenied = context => Answer(context.Response, 403);

            static Task Answer(HttpResponse response, int status)
            {
                response.StatusCode = status;
                return Task.CompletedTask;
            }
        }).AddOpenIdConnect(Keycloak, options =>
        {
            options.SignInScheme = Session;
            options.Authority = authority;
            if (!string.IsNullOrEmpty(metadata)) options.MetadataAddress = metadata;
            // The settings decide: http is for a Keycloak on the same machine.
            options.RequireHttpsMetadata = false;
            options.ClientId = client;
            options.ClientSecret = secret;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.ResponseMode = OpenIdConnectResponseMode.Query;
            options.UsePkce = true;
            // Someone is waiting, and the default is a minute.
            options.BackchannelTimeout = TimeSpan.FromSeconds(20);
            options.Scope.Add("email");
            options.MapInboundClaims = false;
            // Asking for registration is known to work at the plain sign-in address.
            options.PushedAuthorizationBehavior = PushedAuthorizationBehavior.Disable;
            // Otherwise any site could sign someone out with a link.
            options.RemoteSignOutPath = default;
            // The defaults need https. These work on localhost too, because Keycloak comes back with a plain link.
            foreach (var cookie in new[] { options.NonceCookie, options.CorrelationCookie })
            {
                cookie.SameSite = SameSiteMode.Lax;
                cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            }
            options.Events.OnAuthorizationCodeReceived = KeepTime;
            options.Events.OnTokenValidated = KeepIdToken;
            options.Events.OnTicketReceived = Recognise;
            options.Events.OnRemoteFailure = GoBack;
        });

        // It logs what the address says went wrong. GoBack logs a reason of its own.
        builder.Logging.AddFilter(typeof(OpenIdConnectHandler).FullName, LogLevel.None);

        builder.Services.AddDataProtection().SetApplicationName("kitchen");
        builder.Services.AddOptions<KeyManagementOptions>()
            .Configure<NpgsqlDataSource>((options, db) => options.XmlRepository = new SessionKeys(db));
    }

    public static void MapSignIn(this WebApplication app)
    {
        app.MapGet("/sign-in", async Task<Results<EmptyHttpResult, RedirectHttpResult, ProblemHttpResult>> (
            string? returnUrl, bool? create, HttpContext http) =>
        {
            returnUrl ??= "/";
            if (!RedirectHttpResult.IsLocalUrl(returnUrl))
                return TypedResults.Problem("The address to come back to must be on this site.", statusCode: 400);
            var asked = new OpenIdConnectChallengeProperties { RedirectUri = returnUrl };
            if (create == true) asked.Prompt = "create";
            try
            {
                await http.ChallengeAsync(Keycloak, asked);
                return TypedResults.Empty;
            }
            // The first sign-in since the start asks Keycloak for its addresses.
            catch (Exception e) when (!http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested)
            {
                Log(http).LogWarning("Keycloak couldn't be asked to sign someone in: {Why}", e.Message);
                return TypedResults.LocalRedirect(Failed(returnUrl));
            }
        }).AllowAnonymous().WithTags("Signing in");

        app.MapPost("/sign-out", async (HttpContext http, IConfiguration settings) =>
        {
            var query = new Dictionary<string, string?>
            {
                ["client_id"] = settings["SignIn:ClientId"],
                ["post_logout_redirect_uri"] = $"{http.Request.Site()}/",
            };
            // Without it, Keycloak asks whether they meant it.
            if (await http.GetTokenAsync(Session, IdToken) is { } token) query["id_token_hint"] = token;
            await http.SignOutAsync(Session);
            var realm = settings["SignIn:Authority"]!.TrimEnd('/');
            return new SignedOut(QueryHelpers.AddQueryString($"{realm}/protocol/openid-connect/logout", query));
        }).AllowAnonymous().WithTags("Signing in");

        app.MapGet("/api/me", async (HttpContext http, AccountStore accounts) =>
        {
            var visitor = http.Visitor();
            await accounts.Seen(visitor.Person);
            var (name, email) = (visitor.Name, visitor.Email);
            if (visitor.IsAgent && await accounts.Person(visitor.Person) is { } person) (name, email) = (person.Name, person.Email);
            return new Me(visitor.Person, name, email, visitor.Admin, await accounts.GroupsOf(visitor.Person));
        }).WithTags("Signing in");
    }

    /// <summary>
    /// Refuses a change that someone's browser was made to send by another site. A browser never sends an agent's token by
    /// itself, so agents can do without this. It goes after authentication.
    /// </summary>
    public static void UseSameOrigin(this WebApplication app) => app.Use(async (http, next) =>
    {
        // UseDeactivation has signed out whoever is deactivated, so they get 401 and not 403.
        if (!http.IsSignedIn() || http.Visitor().IsAgent || IsSafe(http.Request.Method) || IsFromHere(http.Request)) await next(http);
        else await Results.Problem("This change didn't come from Kitchen's own page.", statusCode: 403).ExecuteAsync(http);

        static bool IsSafe(string method) => HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

        static bool IsFromHere(HttpRequest request) => request.Headers.TryGetValue("Origin", out var origin)
            ? string.Equals(origin, request.Site(), StringComparison.OrdinalIgnoreCase)
            : request.Headers["Sec-Fetch-Site"] == "same-origin";
    });

    /// <summary>
    /// Refuses a request from a page that someone else has open, because this browser has signed in as another person since.
    /// Only the server knows that when the request arrives. The page says who it is for in X-Kitchen-Person. It goes after
    /// UseDeactivation, so that someone whose session has ended is told that instead.
    /// </summary>
    public static void UseSamePerson(this WebApplication app) => app.Use(async (http, next) =>
    {
        if (!http.IsSignedIn() || http.Visitor() is not { IsAgent: false } visitor
            || !http.Request.Headers.TryGetValue("X-Kitchen-Person", out var meant)
            || (Guid.TryParse(meant.ToString(), out var person) && person == visitor.Person)) await next(http);
        else await Results.Problem("Someone else is signed in with this browser now.", statusCode: 401,
            extensions: new Dictionary<string, object?> { ["code"] = "someoneElse" }).ExecuteAsync(http);
    });

    /// <summary>Goes first, so that every answer carries these, the error pages included.</summary>
    public static void UseSecurityHeaders(this WebApplication app) => app.Use((http, next) =>
    {
        var isApi = http.Request.Path.StartsWithSegments("/api");
        // Left until the answer starts, because an error clears the headers set before it.
        http.Response.OnStarting(() =>
        {
            var headers = http.Response.Headers;
            headers.ContentSecurityPolicy =
                "default-src 'self'; img-src 'self' https: data: blob:; style-src 'self' 'unsafe-inline'; connect-src 'self' data: blob:; " +
                "object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'self'";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "same-origin";
            if (isApi && headers.CacheControl != Notes.Kept && headers.CacheControl != Api.Site.Kept) headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
        return next(http);
    });

    /// <summary>The address the browser used. Behind a proxy, ASPNETCORE_FORWARDEDHEADERS_ENABLED must be true.</summary>
    private static string Site(this HttpRequest request) => $"{request.Scheme}://{request.Host}";

    // The session counts from before Keycloak is asked for anything, so that ending someone's sessions while they sign in
    // ends this one too.
    private static Task KeepTime(AuthorizationCodeReceivedContext context)
    {
        var clock = context.HttpContext.RequestServices.GetRequiredService<TimeProvider>();
        context.HttpContext.Items[Claims.SignedInAt] = clock.GetUtcNow().UtcDateTime.ToString("O");
        return Task.CompletedTask;
    }

    private static Task KeepIdToken(TokenValidatedContext context)
    {
        context.Properties!.StoreTokens([new() { Name = IdToken, Value = context.TokenEndpointResponse!.IdToken }]);
        return Task.CompletedTask;
    }

    // Runs once everything Keycloak sent has been checked.
    private static async Task Recognise(TicketReceivedContext context)
    {
        string Claim(string type) => context.Principal!.FindFirstValue(type) ?? "";
        if (!Guid.TryParse(Claim(Claims.Sub), out var person))
        {
            Refuse("the account's id is not a UUID");
            return;
        }
        var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountStore>();
        if (!await accounts.IsActive(person))
        {
            Refuse("the person is deactivated");
            return;
        }
        var (name, email, admin) = (Claim(Claims.Name), Claim(Claims.Email), context.Principal!.HasClaim("roles", AdminRole));
        await accounts.SignedIn(person, name, email, admin);

        List<Claim> claims = [new(Claims.Sub, person.ToString()), new(Claims.Name, name), new(Claims.Email, email),
            new(Claims.SignedInAt, (string)context.HttpContext.Items[Claims.SignedInAt]!)];
        if (admin) claims.Add(new(Claims.Admin, "true"));
        context.Principal = new(new ClaimsIdentity(claims, Session));
        context.Properties!.IsPersistent = true;

        void Refuse(string why)
        {
            Log(context.HttpContext).LogWarning("A sign-in was refused: {Why}.", why);
            context.Response.Redirect(Failed(context.ReturnUri));
            context.HandleResponse();
        }
    }

    private static Task GoBack(RemoteFailureContext context)
    {
        // Always words from here, because anyone can write what is in the address.
        var why = context switch
        {
            _ when context.Request.Query.ContainsKey("error") => "Keycloak sent them back without signing them in",
            { Failure: OpenIdConnectProtocolException e } => e.Data["error"] switch
            {
                "invalid_grant" => "Keycloak didn't accept the code, which was used before or is too old",
                "invalid_client" or "unauthorized_client" => "Keycloak didn't accept Kitchen's client secret",
                _ => "what Keycloak answered can't be used",
            },
            { Failure: HttpRequestException or OperationCanceledException } => "Keycloak didn't answer",
            _ => "Keycloak's page was open too long, or the sign-in didn't start in this browser",
        };
        Log(context.HttpContext).LogWarning("A sign-in failed: {Why}.", why);
        context.Response.Redirect(Failed(context.Properties?.RedirectUri));
        context.HandleResponse();
        return Task.CompletedTask;
    }

    /// <summary>
    /// The page they came from, which offers to try again. It is told only that it failed, whatever the reason, so that
    /// it can't say that someone is deactivated.
    /// </summary>
    private static string Failed(string? returnUrl) => QueryHelpers.AddQueryString(returnUrl ?? "/", "signIn", "failed");

    private static ILogger Log(HttpContext http) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SignIn).FullName!);

    /// <summary>Keeps the keys that seal the cookies in the database, so that an update signs nobody out.</summary>
    private sealed class SessionKeys(NpgsqlDataSource db) : IXmlRepository
    {
        public IReadOnlyCollection<XElement> GetAllElements()
        {
            using var command = db.CreateCommand("select xml from session_keys");
            using var reader = command.ExecuteReader();
            var keys = new List<XElement>();
            while (reader.Read()) keys.Add(XElement.Parse(reader.GetString(0)));
            return keys;
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            using var command = db.CreateCommand("insert into session_keys (name, xml) values ($1, $2)");
            command.Parameters.Add(new() { Value = friendlyName });
            command.Parameters.Add(new() { Value = element.ToString(SaveOptions.DisableFormatting) });
            command.ExecuteNonQuery();
        }
    }
}
