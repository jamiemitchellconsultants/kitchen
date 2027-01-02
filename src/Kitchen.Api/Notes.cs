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
        notes.MapGet("/{name}", async (Guid group, string name, Store store, HttpResponse response) =>
        {
            if (!GoodName().IsMatch(name) || await store.Note(group, name) is not { } note) return Results.NotFound();
            response.Headers.CacheControl = Kept;
            return Results.Bytes(note.Content, Types[name[(name.LastIndexOf('.') + 1)..]],
                entityTag: new EntityTagHeaderValue($"\"{note.UpdatedAt.Ticks:x}\""));
        }).Needs(GroupRole.View);
        notes.MapPut("/{name}", async (
            Guid group, string name, string title, string section, bool? outOfDate,
            HttpRequest request, Store store, AccountStore accounts, IConfiguration settings) =>
        {
            if (!GoodName().IsMatch(name))
                return Refused("The name must be lower case letters, digits, - and _, ending in .md, .png, .jpg, .pdf or .json.");
            if (string.IsNullOrWhiteSpace(title) || title.Length > 200) return Refused("The title must be from 1 to 200 characters.");
            if (!Sections.TryGetValue(section, out var where)) return Refused($"The section must be one of {string.Join(", ", Sections.Keys)}.");
            if (request.ContentLength is not { } size) return Results.Problem("Say how long the file is.", statusCode: 411);
            if (size == 0) return Refused("The file is empty.");
            if (size > MaxSize) return Results.Problem("The file is over 20 MB.", statusCode: 413);

            var content = new byte[size];
            await request.Body.ReadExactlyAsync(content, request.HttpContext.RequestAborted);
            var limit = settings.GetValue("Limits:NotesPerGroup", MaxGroupSize);
            return await store.SaveNote(group, name, title.Trim(), where, outOfDate ?? false, content, limit) is { } saved ? Results.Ok(saved)
                : await accounts.NameOf(group) is null ? Results.NotFound()
                : Results.Problem("This group's notes and photos are full. Delete some first.", statusCode: 413);
        }).Produces<StoredNote>().Needs(GroupRole.Edit);
        notes.MapDelete("/{name}", async (Guid group, string name, Store store) =>
            await store.DeleteNote(group, name) ? Results.NoContent() : Results.NotFound()).Needs(GroupRole.Edit);
    }

    private static IResult Refused(string why) => Results.Problem(why, statusCode: 400);
}
