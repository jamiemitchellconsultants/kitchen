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
        notes.MapGet("/", (Guid group, Store store) => store.Notes(group)).Needs(GroupRole.View);
        notes.MapGet("/{name}", async (Guid group, string name, Store store, InHand inHand, HttpContext http) =>
        {
            if (!GoodName().IsMatch(name) || await store.NoteSize(group, name) is not { } size) return Results.NotFound();
            if (await inHand.Read(http.Visitor().Person, size, http.RequestAborted) is not { } turn) return Busy();
            // Until the last of it has been sent. Someone who reads it too slowly is cut off, because others wait for the space.
            http.Response.RegisterForDispose(turn);
            var late = new CancellationTokenSource(inHand.FileTime);
            http.Response.RegisterForDispose(late);
            late.Token.Register(http.Abort);
            if (await store.Note(group, name) is not { } note) return Results.NotFound();
            http.Response.Headers.CacheControl = Kept;
            // As a stream it goes a little at a time. Bytes are all copied to the web server's memory first.
            return Results.Stream(new MemoryStream(note.Content), Types[name[(name.LastIndexOf('.') + 1)..]],
                entityTag: new EntityTagHeaderValue($"\"{note.UpdatedAt.Ticks:x}\""));
        }).Needs(GroupRole.View);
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
            ReadOnlyMemory<byte> content;
            try
            {
                content = await Receive(http.Request.Body, (int)size, late.Token);
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
            {
                return Results.Problem("The file took too long to arrive. Try again on a faster connection.", statusCode: 408);
            }
            if (content.Length > size) return TooBig(http);
            if (content.IsEmpty) return Refused("The file is empty.");
            if (content.Length < http.Request.ContentLength) return Refused("Only part of the file arrived. Try again.");
            var limit = settings.GetValue("Limits:NotesPerGroup", MaxGroupSize);
            return await store.SaveNote(group, name, title.Trim(), where, outOfDate ?? false, content, limit) switch
            {
                { Saved: { } saved } => Results.Ok(saved),
                { Result: Addition.TooMany } => Results.Problem(
                    Plans.Full("group", Store.MaxNotes, "notes and photos", "Delete one first."), statusCode: 409),
                { Result: Addition.TooBig } => Results.Problem("This group's notes and photos are full. Delete some first.", statusCode: 413),
                _ => Results.NotFound(),
            };
        }).Produces<StoredNote>().Needs(GroupRole.Edit).TakesUpTo(MaxSize);
        notes.MapDelete("/{name}", async (Guid group, string name, Store store) =>
            await store.DeleteNote(group, name) ? Results.NoContent() : Results.NotFound()).Needs(GroupRole.Edit);
    }

    /// <summary>
    /// Reads what is sent, and stops once it is over the size that was expected. It takes up memory only as it arrives,
    /// because anyone can say that a large file is coming and then not send it.
    /// </summary>
    internal static async Task<ReadOnlyMemory<byte>> Receive(Stream body, int expected, CancellationToken cancel)
    {
        const int start = 64 * 1024;
        var (content, length) = (new byte[Math.Min(start, expected + 1)], 0);
        while (true)
        {
            var read = await body.ReadAsync(content.AsMemory(length), cancel);
            length += read;
            if (read == 0 || length > expected) return content.AsMemory(0, length);
            if (length == content.Length) Array.Resize(ref content, (int)Math.Min(length * 4L, expected + 1));
        }
    }

    private static IResult Refused(string why) => Results.Problem(why, statusCode: 400);

    private static IResult TooBig(HttpContext http) => Results.Problem(Limits.TooBig(http), statusCode: 413);

    private static IResult Busy() => Results.Problem("Too many files are being opened or sent at once. Try again in a moment.", statusCode: 503);
}
