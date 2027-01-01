using System.Text.Json;
using System.Text.Json.Serialization;
using Kitchen.Api;
using Microsoft.Extensions.Options;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    var json = options.SerializerOptions;
    json.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    json.NumberHandling = JsonNumberHandling.Strict;
    // A misspelt or missing field is an error, not a silent zero in someone's kitchen.
    json.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    json.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    json.RespectRequiredConstructorParameters = true;
    json.RespectNullableAnnotations = true;
});
builder.Services.AddOpenApi();
// Say which field of a request could not be read, in every environment.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    if (context.Exception is BadHttpRequestException bad)
        context.ProblemDetails.Detail = bad.InnerException?.Message ?? bad.Message;
});
builder.Services.AddSingleton(services =>
{
    var connection = services.GetRequiredService<IConfiguration>().GetConnectionString("Kitchen")
        ?? throw new InvalidOperationException("Set ConnectionStrings__Kitchen.");
    return NpgsqlDataSource.Create(connection);
});
builder.Services.AddSingleton(services => new Store(
    services.GetRequiredService<NpgsqlDataSource>(),
    services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions));

var app = builder.Build();
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = exception => exception is BadHttpRequestException bad ? bad.StatusCode : 500,
});
app.UseStatusCodePages();
await app.Services.GetRequiredService<Store>().CreateTables();

// The planner, when the Docker image has built it into wwwroot.
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapOpenApi();
app.MapGet("/health", async (Store store) =>
{
    await store.Ping();
    return Results.Ok(new { status = "ok" });
});

var rooms = app.MapGroup("/api/rooms").WithTags("Rooms");
rooms.MapGet("/", (Store store) => store.Rooms());
rooms.MapGet("/{id:guid}", async (Guid id, Store store) => Found(await store.Room(id)));
rooms.MapPost("/", async (Room room, Store store) =>
{
    if (Invalid(Validation.Check(room)) is { } problem) return problem;
    var saved = await store.AddRoom(room);
    return Results.Created($"/api/rooms/{saved.Id}", saved);
}).Produces<StoredRoom>(201);
rooms.MapPut("/{id:guid}", async (Guid id, Room room, Store store) =>
    Invalid(Validation.Check(room)) ?? Found(await store.ReplaceRoom(id, room)));
rooms.MapDelete("/{id:guid}", async (Guid id, Store store) =>
    await store.DeleteRoom(id) ? Results.NoContent() : Results.NotFound());

rooms.MapGet("/{roomId:guid}/options", async (Guid roomId, Store store) =>
    await store.Room(roomId) is null ? Results.NotFound() : Results.Ok(await store.Options(roomId)));
rooms.MapPost("/{roomId:guid}/options", async (Guid roomId, DesignOption option, Store store) =>
    Invalid(Validation.Check(option)) ?? Created(await store.AddOption(roomId, option)));

var options = app.MapGroup("/api/options").WithTags("Options");
options.MapGet("/{id:guid}", async (Guid id, Store store) => Found(await store.Option(id)));
options.MapPut("/{id:guid}", async (Guid id, DesignOption option, Store store) =>
{
    if (Invalid(Validation.Check(option)) is { } problem) return problem;
    return await store.ReplaceOption(id, option) is { } saved ? Results.Ok(saved) : await LockedOrMissing(id, store);
}).Produces<StoredOption>();
options.MapDelete("/{id:guid}", async (Guid id, Store store) =>
    await store.DeleteOption(id) ? Results.NoContent() : await LockedOrMissing(id, store));
options.MapPost("/{id:guid}/copy", async (Guid id, CopyRequest request, Store store) =>
{
    if (await store.Option(id) is not { } original) return Results.NotFound();
    var copy = original.Option with { Name = request.Name, Locked = null };
    return Invalid(Validation.Check(copy)) ?? Created(await store.AddOption(original.RoomId, copy));
});

app.Run();

static IResult Found<T>(T? value) where T : class => value is null ? Results.NotFound() : Results.Ok(value);

static async Task<IResult> LockedOrMissing(Guid id, Store store) =>
    await store.Option(id) is { } option
        ? Results.Problem($"\"{option.Option.Name}\" is locked. Copy it, or unlock it first.", statusCode: 409)
        : Results.NotFound();

static IResult Created(StoredOption? saved) =>
    saved is null ? Results.NotFound() : Results.Created($"/api/options/{saved.Id}", saved);

static IResult? Invalid(Dictionary<string, string[]> errors) =>
    errors.Count == 0 ? null : Results.ValidationProblem(errors);

public partial class Program;
