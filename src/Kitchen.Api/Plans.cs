using System.Globalization;

namespace Kitchen.Api;

/// <summary>A group's rooms, the designs for them, and the products they use.</summary>
public static class Plans
{
    public static void MapPlans(this RouteGroupBuilder api)
    {
        var rooms = api.MapGroup("/rooms").WithTags("Rooms");
        rooms.MapGet("/", (Guid group, Store store) => store.Rooms(group)).Needs(GroupRole.View).Agents(AgentScope.View).Scanner();
        rooms.MapGet("/{id:guid}", async (Guid group, Guid id, Store store) => Found(await store.Room(group, id)))
            .Needs(GroupRole.View).Agents(AgentScope.View).Scanner();
        // With an id, a room that was sent before is given back, for when the first answer was lost.
        rooms.MapPost("/", async (Guid group, Guid? id, Room room, Store store) =>
        {
            if (Invalid(Validation.Check(room)) is { } problem) return problem;
            return await (id is { } chosen ? store.AddRoom(group, chosen, room) : store.AddRoom(group, room)) switch
            {
                { Result: Addition.AlreadyThere, Saved: { } there } => Results.Ok(there),
                { Result: Addition.Taken } => Results.Problem("This id is taken.", statusCode: 409),
                var added => Created(added, saved => $"/api/groups/{group}/rooms/{saved.Id}",
                    Full("group", Store.MaxRooms, "rooms", "Delete a room first.")),
            };
        }).Produces<StoredRoom>().Produces<StoredRoom>(201).Needs(GroupRole.Edit).Scanner();
        rooms.MapPut("/{id:guid}", async (Guid group, Guid id, Room room, Store store) =>
            Invalid(Validation.Check(room)) ?? Found(await store.ReplaceRoom(group, id, room))).Needs(GroupRole.Edit);
        // Unlike the plain way to replace a room, this keeps what was added in Kitchen.
        rooms.MapPut("/{id:guid}/scan", async (Guid group, Guid id, ScannedRoom scan, Store store) =>
            // The services were checked when they were saved, so a valid scan makes a valid room.
            Invalid(Validation.Check(scan.Alone())) ?? await store.UpdateRoom(group, id, scan) switch
            {
                null => Results.NotFound(),
                { ChangedAt: { } at } => Results.Problem("This room was changed in Kitchen after you last saw it. Nothing was saved.", statusCode: 409,
                    extensions: new Dictionary<string, object?> { ["code"] = "changed", ["changedAt"] = at }),
                var updated => Results.Ok(updated.Saved),
            }).Produces<StoredRoom>().Needs(GroupRole.Edit).Scanner();
        rooms.MapDelete("/{id:guid}", async (Guid group, Guid id, Store store) =>
            await store.DeleteRoom(group, id) ? Results.NoContent() : Results.NotFound()).Needs(GroupRole.Edit);

        rooms.MapGet("/{roomId:guid}/options", async (Guid group, Guid roomId, Store store) =>
            await store.Room(group, roomId) is null ? Results.NotFound() : Results.Ok(store.Options(group, roomId)))
            .Needs(GroupRole.View).Agents(AgentScope.View);
        rooms.MapPost("/{roomId:guid}/options", async (Guid group, Guid roomId, DesignOption option, HttpContext http, Store store) =>
            Invalid(Validation.Check(option))
            ?? (option.Locked == true && !http.Visitor().MayLock ? CannotLock() : CreatedOption(group, await store.AddOption(group, roomId, option))))
            .Needs(GroupRole.Edit).Agents(AgentScope.Edit);

        var options = api.MapGroup("/options").WithTags("Options");
        options.MapGet("/{id:guid}", async (Guid group, Guid id, Store store) => Found(await store.Option(group, id)))
            .Needs(GroupRole.View).Agents(AgentScope.View);
        options.MapPut("/{id:guid}", async (Guid group, Guid id, DesignOption option, HttpContext http, Store store) =>
        {
            if (Invalid(Validation.Check(option)) is { } problem) return problem;
            var mayLock = http.Visitor().MayLock;
            if (await store.ReplaceOption(group, id, option, mayLock) is { } saved) return Results.Ok(saved);
            return !mayLock && await store.NeedsLocking(group, id, option) ? CannotLock() : await LockedOrMissing(group, id, store);
        }).Produces<StoredOption>().Needs(GroupRole.Edit).Agents(AgentScope.Edit);
        options.MapDelete("/{id:guid}", async (Guid group, Guid id, Store store) =>
            await store.DeleteOption(group, id) ? Results.NoContent() : await LockedOrMissing(group, id, store))
            .Needs(GroupRole.Edit);
        options.MapPost("/{id:guid}/copy", async (Guid group, Guid id, CopyRequest request, Store store) =>
        {
            if (await store.Option(group, id) is not { } original) return Results.NotFound();
            var copy = original.Option with { Name = request.Name, Locked = null };
            return Invalid(Validation.Check(copy)) ?? CreatedOption(group, await store.AddOption(group, original.RoomId, copy));
        }).Needs(GroupRole.Edit).Agents(AgentScope.Edit);

        var products = api.MapGroup("/products").WithTags("Products");
        products.MapGet("/", (Guid group, Store store) => store.Products(group)).Needs(GroupRole.View).Agents(AgentScope.View);
        products.MapPost("/", async (Guid group, Product product, Store store) =>
        {
            if (Invalid(Validation.Check(product)) is { } problem) return problem;
            return Created(await store.AddProduct(group, product), _ => null,
                Full("group", Store.MaxProducts, "products", "Delete a product first."));
        }).Produces<StoredProduct>(201).Needs(GroupRole.Edit).Agents(AgentScope.Edit);
        products.MapPut("/{id:guid}", async (Guid group, Guid id, Product product, Store store) =>
            Invalid(Validation.Check(product)) ?? Found(await store.ReplaceProduct(group, id, product)))
            .Needs(GroupRole.Edit);
        products.MapDelete("/{id:guid}", async (Guid group, Guid id, Store store) =>
            await store.DeleteProduct(group, id) ? Results.NoContent() : Results.NotFound()).Needs(GroupRole.Edit);
        // Reads what it can and saves nothing, so that you can check it first.
        products.MapPost("/read", async (ReadRequest request, HttpContext http, PageFetcher pages, PageReader reader, InHand inHand, CancellationToken cancel) =>
        {
            try
            {
                if (request.Text is { Length: > ProductReader.MaxText })
                    return Results.Problem("That's too much text. Copy only the part about the product.", statusCode: 400);
                if (request.Text is { Length: > 0 } text) return Results.Ok(ProductReader.ReadText(text));
                if (!Validation.IsWebAddress(request.Url))
                    return Results.Problem("Paste a link that starts with https://.", statusCode: 400);
                using var turn = await inHand.Page(http.Visitor().Person, cancel);
                if (turn is null) return Results.Problem("Too many pages are being read at once. Try again in a moment.", statusCode: 503);
                var (html, address) = await pages.Fetch(new Uri(request.Url!), cancel);
                return Results.Ok(await reader.Read(html, address, cancel));
            }
            catch (PageException e)
            {
                return Results.Problem(e.Message, statusCode: 502);
            }
        }).Produces<ProductDetails>().Needs(GroupRole.Edit).Agents(AgentScope.Edit).RequireRateLimiting(Access.ReadingLinks);
    }

    private static IResult Found<T>(T? value) where T : class => value is null ? Results.NotFound() : Results.Ok(value);

    private static IResult CannotLock() => Results.Problem("An agent can't lock or unlock a design.", statusCode: 403);

    private static async Task<IResult> LockedOrMissing(Guid group, Guid id, Store store) =>
        await store.Option(group, id) is { } option
            ? Results.Problem($"\"{option.Option.Name}\" is locked. Copy it, or unlock it first.", statusCode: 409)
            : Results.NotFound();

    private static IResult CreatedOption(Guid group, Added<StoredOption> added) =>
        Created(added, saved => $"/api/groups/{group}/options/{saved.Id}", Full("room", Store.MaxOptions, "designs", "Delete a design first."));

    private static IResult Created<T>(Added<T> added, Func<T, string?> address, string full) where T : class => added switch
    {
        { Saved: { } saved } => Results.Created(address(saved), saved),
        { Result: Addition.TooMany } => Results.Problem(full, statusCode: 409),
        _ => Results.NotFound(),
    };

    /// <summary>Says that there are as many as there can be, and what to do about it.</summary>
    public static string Full(string where, int most, string what, string instead) =>
        string.Create(CultureInfo.InvariantCulture, $"This {where} has {most:N0} {what}, and can't have more. {instead}");

    private static IResult? Invalid(Dictionary<string, string[]> errors) =>
        errors.Count == 0 ? null : Results.ValidationProblem(errors);
}
