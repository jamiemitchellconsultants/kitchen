using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Kitchen.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Npgsql;

// Before anything else, because reading a page needs none of it.
if (args is [PageReader.Mode]) return PageReader.Run();

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    var json = options.SerializerOptions;
    json.Converters.Add(new EnumNames());
    json.NumberHandling = JsonNumberHandling.Strict;
    // A misspelt or missing field is an error, not a silent zero in someone's kitchen.
    json.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    json.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    json.RespectRequiredConstructorParameters = true;
    json.RespectNullableAnnotations = true;
});
builder.Services.AddOpenApi(EnumNames.Describe);
// Say which field of a request could not be read, in every environment.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    if (context.ProblemDetails.Status == 413) context.ProblemDetails.Detail ??= Limits.TooBig(context.HttpContext);
    else if (context.Exception is BadHttpRequestException bad)
        context.ProblemDetails.Detail = bad.InnerException?.Message ?? bad.Message;
    else if (Limits.IsBadText(context.Exception))
        context.ProblemDetails.Detail = "There is a character in the text that can't be kept. Type it again, or paste it as plain text.";
});
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = Limits.Body);
builder.Services.AddSingleton(services =>
{
    var connection = services.GetRequiredService<IConfiguration>().GetConnectionString("Kitchen")
        ?? throw new InvalidOperationException("Set ConnectionStrings__Kitchen.");
    return NpgsqlDataSource.Create(connection);
});
builder.Services.AddSingleton(services => new Store(
    services.GetRequiredService<NpgsqlDataSource>(),
    services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AccountStore>();
builder.Services.AddSingleton<InvitationStore>();
builder.Services.AddSingleton<IKeycloak, Keycloak>();
builder.Services.AddHostedService<CleanUp>();

builder.Services.AddSingleton<PageFetcher>();
builder.Services.AddSingleton<PageReader>();
builder.Services.AddSingleton<InHand>();

builder.AddSignIn();
// A path that says nothing about who can use it needs sign-in.
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy(Access.ReadingLinks, http => RateLimitPartition.GetFixedWindowLimiter(http.Visitor().Person,
        _ => new FixedWindowRateLimiterOptions { PermitLimit = InHand.MostLinks, Window = TimeSpan.FromMinutes(1) }));
    options.RejectionStatusCode = 429;
    options.OnRejected = async (context, _) => await Results
        .Problem("You've read a lot of products in the last minute. Wait a minute and try again.", statusCode: 429)
        .ExecuteAsync(context.HttpContext);
});

var app = builder.Build();
app.UseSecurityHeaders();
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = exception => exception is BadHttpRequestException bad ? bad.StatusCode
        : Limits.IsBadText(exception) ? 400 : 500,
});
app.UseStatusCodePages();
await Schema.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());

// The planner, when the Docker image has built it into wwwroot. An invitation opens it too, and so does the privacy page.
app.Use((http, next) =>
{
    if (http.Request.Path == "/invite" || http.Request.Path == "/privacy" || http.Request.Path == "/privacy/") http.Request.Path = "/";
    return next(http);
});
app.UseDefaultFiles();
app.UseStaticFiles();

app.UseAuthentication();
app.UseDeactivation();
app.UseSamePerson();
app.UseSameOrigin();
app.UseAuthorization();
app.UseRateLimiter();

app.MapOpenApi();
app.MapGet("/health", async (Store store) =>
{
    await store.Ping();
    return Results.Ok(new { status = "ok" });
}).AllowAnonymous();

app.MapSite();
app.MapSignIn();
app.MapAccepting();

var group = app.MapGroupApi();
group.MapPlans();
group.MapNotes();
group.MapMembers();
group.MapInvitations();

var admin = app.MapAdminApi();
admin.MapPeopleAndGroups();
admin.MapHouseholdInvitations();

app.CheckPaths();
app.Run();
return 0;

public partial class Program;
