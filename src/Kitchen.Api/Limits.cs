using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Kitchen.Api;

/// <summary>How much can be sent in one request.</summary>
public static class Limits
{
    /// <summary>In bytes, for a path that doesn't say. A large design is about 400 KB.</summary>
    public const long Body = 2 * 1024 * 1024;

    /// <summary>Sets a path's own limit, in bytes. The web server stops reading there, even if it wasn't told the length.</summary>
    public static TBuilder TakesUpTo<TBuilder>(this TBuilder builder, long bytes) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new RequestSizeLimitAttribute(bytes));

    public static string TooBig(HttpContext http)
    {
        // While an error is being answered, the path that it came from is kept apart.
        var endpoint = http.GetEndpoint() ?? http.Features.Get<IExceptionHandlerFeature>()?.Endpoint;
        var most = endpoint?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize ?? Body;
        return $"That's too big to send. The most is {(most < 1024 * 1024 ? $"{most / 1024} KB" : $"{most / (1024 * 1024)} MB")}.";
    }

    /// <summary>Whether the database refused some text because it can't keep a character in it, which is the one numbered 0.</summary>
    public static bool IsBadText(Exception? e) =>
        e is PostgresException { SqlState: PostgresErrorCodes.UntranslatableCharacter or PostgresErrorCodes.CharacterNotInRepertoire };
}
