using System.Text.RegularExpressions;
using Microsoft.Net.Http.Headers;

namespace Kitchen.Api;

/// <summary>Keeps notes, drawings and photos with the kitchen.</summary>
public static partial class Notes
{
    private const int MaxSize = 20 * 1024 * 1024;
    private const long MaxGroupSize = 200 * 1024 * 1024;

    /// <summary>The browser can keep a note, but asks whether it has changed, and is still allowed, each time.</summary>
    public const string Kept = "private, no-cache";

    // Only types a browser can't run, because a page stored here could act as whoever opens it.
    private static readonly Dictionary<string, string> Types = new()
    {
        ["md"] = "text/markdown; charset=utf-8", ["png"] = "image/png", ["jpg"] = "image/jpeg",
        ["pdf"] = "application/pdf", ["json"] = "application/json",
    };

    private static readonly Dictionary<string, NoteSection> Sections =
        Enum.GetValues<NoteSection>().ToDictionary(s => s.ToString().ToLowerInvariant());

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,99}\.(md|png|jpg|pdf|json)\z")]
    private static partial Regex GoodName();

    public static void MapNotes(this RouteGroupBuilder api)
    {
        var notes = api.MapGroup("/notes").WithTags("Notes");
        notes.MapGet("/", (Guid group, Store store) => store.Notes(group)).Needs(GroupRole.View).Agents(AgentScope.View);
        notes.MapGet("/{name}", async (Guid group, string name, Store store, InHand inHand, HttpContext http) =>
        {
            if (!GoodName().IsMatch(name)) return Results.NotFound();
            NoteFile? note = null;
            while (note is null)
            {
                if (await store.NoteSize(group, name) is not { } size) return Results.NotFound();
                if (await inHand.Read(http.Visitor().Person, size, http.RequestAborted) is not { } turn) return Busy();
                // Until the last of it has been sent.
                http.Response.RegisterForDispose(turn);
                note = await store.Note(group, name, size);
                // While it waited it was deleted, or replaced by a bigger one, which needs more space.
                if (note is null) turn.Dispose();
            }
            http.Response.RegisterForDispose(note.Content);
            // Someone who reads it too slowly is cut off, because others wait for the space.
            var late = new CancellationTokenSource(inHand.FileTime);
            http.Response.RegisterForDispose(late);
            late.Token.Register(http.Abort);
            http.Response.Headers.CacheControl = Kept;
            return Results.Stream(note.Content, Types[name[(name.LastIndexOf('.') + 1)..]],
                entityTag: new EntityTagHeaderValue($"\"{note.UpdatedAt.Ticks:x}\""));
        }).Needs(GroupRole.View).Agents(AgentScope.View);
        notes.MapPut("/{name}", async (
            Guid group, string name, string title, string section, bool? outOfDate,
            HttpContext http, Store store, InHand inHand, IConfiguration settings) =>
        {
            if (!GoodName().IsMatch(name))
                return Refused("The name must be lower case letters, digits, - and _, ending in .md, .png, .jpg, .pdf or .json.");
            if (string.IsNullOrWhiteSpace(title) || title.Length > 200) return Refused("The title must be from 1 to 200 characters.");
            if (!Sections.TryGetValue(section, out var where)) return Refused($"The section must be one of {string.Join(", ", Sections.Keys)}.");
            var size = http.Request.ContentLength ?? MaxSize;
            if (size > MaxSize) return TooBig(http);

            using var turn = await inHand.Upload(http.Visitor().Person, size, http.RequestAborted);
            if (turn is null) return Busy();
            using var late = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            late.CancelAfter(inHand.FileTime);
            Pieces received;
            try
            {
                // Anyone can say that a large file is coming and then not send it, so its size is only the most that is read.
                received = await Pieces.Receive(http.Request.Body, size, late.Token);
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
            {
                return Results.Problem("The file took too long to arrive. Try again on a faster connection.", statusCode: 408);
            }
            using var content = received;
            if (content.Length > size) return TooBig(http);
            if (content.Length == 0) return Refused("The file is empty.");
            if (content.Length < http.Request.ContentLength) return Refused("Only part of the file arrived. Try again.");
            var limit = settings.GetValue("Limits:NotesPerGroup", MaxGroupSize);
            return await store.SaveNote(group, name, title.Trim(), where, outOfDate ?? false, content, limit, http.Visitor().MayReplaceNotes) switch
            {
                { Saved: { } saved } => Results.Ok(saved),
                { Result: Addition.Taken } => Results.Problem("An agent can't replace a note. Choose another name.", statusCode: 409),
                { Result: Addition.TooMany } => Results.Problem(
                    Plans.Full("group", Store.MaxNotes, "notes and photos", "Delete one first."), statusCode: 409),
                { Result: Addition.TooBig } => Results.Problem("This group's notes and photos are full. Delete some first.", statusCode: 413),
                _ => Results.NotFound(),
            };
        }).Produces<StoredNote>().Needs(GroupRole.Edit).Agents(AgentScope.Edit).TakesUpTo(MaxSize);
        notes.MapDelete("/{name}", async (Guid group, string name, Store store) =>
            await store.DeleteNote(group, name) ? Results.NoContent() : Results.NotFound()).Needs(GroupRole.Edit);
    }

    private static IResult Refused(string why) => Results.Problem(why, statusCode: 400);

    private static IResult TooBig(HttpContext http) => Results.Problem(Limits.TooBig(http), statusCode: 413);

    private static IResult Busy() => Results.Problem("Too many files are being opened or sent at once. Try again in a moment.", statusCode: 503);
}
