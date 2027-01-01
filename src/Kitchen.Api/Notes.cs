using System.Text.RegularExpressions;
using Microsoft.Net.Http.Headers;

namespace Kitchen.Api;

/// <summary>Keeps notes, drawings and photos with the kitchen.</summary>
public static partial class Notes
{
    private const int MaxSize = 20 * 1024 * 1024;

    // Only types a browser can't run. The planner has no sign-in, so a page stored here could act as the planner.
    private static readonly Dictionary<string, string> Types = new()
    {
        ["md"] = "text/markdown; charset=utf-8", ["png"] = "image/png", ["jpg"] = "image/jpeg",
        ["pdf"] = "application/pdf", ["json"] = "application/json",
    };

    private static readonly Dictionary<string, NoteSection> Sections =
        Enum.GetValues<NoteSection>().ToDictionary(s => s.ToString().ToLowerInvariant());

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,99}\.(md|png|jpg|pdf|json)\z")]
    private static partial Regex GoodName();

    public static void MapNotes(this WebApplication app)
    {
        var notes = app.MapGroup("/api/notes").WithTags("Notes");
        notes.MapGet("/", (Store store) => store.Notes());
        notes.MapGet("/{name}", async (string name, Store store, HttpResponse response) =>
        {
            if (!GoodName().IsMatch(name) || await store.Note(name) is not { } note) return Results.NotFound();
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.CacheControl = "no-cache";
            return Results.Bytes(note.Content, Types[name[(name.LastIndexOf('.') + 1)..]],
                entityTag: new EntityTagHeaderValue($"\"{note.UpdatedAt.Ticks:x}\""));
        });
        notes.MapPut("/{name}", async (string name, string title, string section, bool? outOfDate, HttpRequest request, Store store) =>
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
            return Results.Ok(await store.SaveNote(name, title.Trim(), where, outOfDate ?? false, content));
        }).Produces<StoredNote>();
        notes.MapDelete("/{name}", async (string name, Store store) =>
            await store.DeleteNote(name) ? Results.NoContent() : Results.NotFound());
    }

    private static IResult Refused(string why) => Results.Problem(why, statusCode: 400);
}
