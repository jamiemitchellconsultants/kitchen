using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Kitchen.Api;

public record KeyRequest(string Name, GroupRole Role);

/// <summary>Access keys, which let scripts and agents into one group. Only its maker is ever sent the key, once.</summary>
public static class Keys
{
    public const string Prefix = "kitchen_";

    public static void MapKeys(this RouteGroupBuilder api)
    {
        var keys = api.MapGroup("/keys").PeopleOnly().WithTags("Access keys");
        // Someone who can now only view still sees the keys they made, and can delete them.
        keys.MapGet("/", (Guid group, Cursor? after, HttpContext http, KeyStore store) =>
            store.List(group, http.Role() == GroupRole.Owner ? null : http.Visitor().Person, after)).Needs(GroupRole.View);
        keys.MapPost("/", async (Guid group, KeyRequest asked, HttpContext http, KeyStore store) =>
        {
            if (Groups.OneLine(asked.Name) is not { Length: > 0 } name)
                return Results.Problem("The key's name must be one line of 1 to 100 characters.", statusCode: 400);
            if (asked.Role == GroupRole.Owner) return Results.Problem("A key can be to view or to edit, but not to own the group.", statusCode: 400);
            return await store.Make(group, http.Visitor().Person, name, asked.Role) is { } made
                ? Results.Created((string?)null, made)
                : await http.RefusalNow();
        }).Produces<NewKey>(201).Needs(GroupRole.Edit);
        keys.MapDelete("/{id:guid}", async (Guid group, Guid id, HttpContext http, KeyStore store) =>
            await store.Delete(group, id, http.Visitor().Person) ? Results.NoContent() : await http.RefusalNow()).Needs(GroupRole.View);
    }

    /// <summary>The key that a request was sent with, without its prefix. It need not be one of ours.</summary>
    public static string? SentWith(HttpRequest request)
    {
        const string bearer = "Bearer ";
        foreach (var header in request.Headers.Authorization)
            if (header is not null && header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)
                && header[bearer.Length..].Trim() is var key && key.StartsWith(Prefix, StringComparison.Ordinal))
                return key[Prefix.Length..];
        return null;
    }
}

/// <summary>Signs in whoever made the key that a request was sent with, as no more than that key.</summary>
public sealed class KeySignIn(
    KeyStore keys, IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Keys.SentWith(Request) is not { } token) return AuthenticateResult.NoResult();
        if (await keys.Find(Secrets.Hash(token)) is not { } key) return AuthenticateResult.Fail("There is no such key, or it has ended.");
        Claim[] claims = [new(Claims.Sub, key.Person.ToString()), new(Claims.KeyGroup, key.Group.ToString()), new(Claims.KeyRole, key.Role.Text())];
        return AuthenticateResult.Success(new(new(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
    }
}
