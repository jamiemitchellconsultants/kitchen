using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Kitchen.Api;

/// <summary>What someone agreed that an agent may do to their kitchens. In order: each includes the ones before it.</summary>
public enum AgentScope { View, Edit, All }

public static class AgentScopes
{
    /// <summary>
    /// The iPhone scanner's, by its name in Keycloak. It gives rooms only, so it isn't a step among the others, and a token
    /// has it alone.
    /// </summary>
    public const string Rooms = "kitchen:rooms";

    /// <summary>The others, by the names they have in Keycloak.</summary>
    public static readonly IReadOnlyDictionary<string, AgentScope> Named = new Dictionary<string, AgentScope>
    {
        ["kitchen:view"] = AgentScope.View, ["kitchen:edit"] = AgentScope.Edit, ["kitchen:all"] = AgentScope.All,
    };
}

/// <summary>
/// Lets in scripts and AI agents, with a token that Keycloak gave them for a person. They reach that person's groups, and
/// never do more there than the person can.
/// </summary>
public static class Agents
{
    /// <summary>Without an audience, which is the address that tokens must be made for, every token is refused.</summary>
    public static void AddAgents(this AuthenticationBuilder signIn, string authority, string? metadata, string? audience) =>
        signIn.AddJwtBearer(SignIn.Agent, options =>
        {
            options.Authority = authority;
            if (!string.IsNullOrEmpty(metadata)) options.MetadataAddress = metadata;
            // The settings decide: http is for a Keycloak on the same machine.
            options.RequireHttpsMetadata = false;
            options.Audience = audience;
            options.MapInboundClaims = false;
            options.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(1);
            // A token signed with a key not seen before has the keys read again, but at most this often. Anyone can send one.
            options.RefreshInterval = TimeSpan.FromMinutes(1);
            // Until the keys have been read once, requests with a token wait for each other.
            options.BackchannelTimeout = TimeSpan.FromSeconds(10);
            options.Events = new()
            {
                OnMessageReceived = context =>
                {
                    if (string.IsNullOrWhiteSpace(audience)) context.Fail("There is no address that tokens must be made for.");
                    return Task.CompletedTask;
                },
                OnTokenValidated = Recognise,
                OnChallenge = context =>
                {
                    // It can quote the token before anyone has checked it, and a header that can't be sent is an error.
                    if (context.ErrorDescription?.Any(letter => letter is < ' ' or > '~' or '"') == true) context.ErrorDescription = null;
                    return Task.CompletedTask;
                },
            };
        });

    // Runs once the token is known to be Keycloak's, made for Kitchen and in time. Nothing else it says is kept.
    private static Task Recognise(TokenValidatedContext context)
    {
        // A list gives one claim for each.
        var scopes = context.Principal!.FindAll("scope").SelectMany(claim => claim.Value.Split(' ')).ToList();
        var forRooms = scopes.Contains(AgentScopes.Rooms);
        var scope = forRooms ? AgentScopes.Rooms : scopes.Where(AgentScopes.Named.ContainsKey).MaxBy(name => AgentScopes.Named[name]);
        var issued = ((JsonWebToken)context.SecurityToken).IssuedAt;
        // An ID token can have the same audience, and is for telling a program who signed in.
        if (context.Principal!.FindFirstValue("typ") != "Bearer") context.Fail("The token is not an access token.");
        else if (scope is null) context.Fail("The token is not for using Kitchen.");
        else if (forRooms && scopes.Any(name => name != AgentScopes.Rooms && name.StartsWith("kitchen:", StringComparison.Ordinal)))
            context.Fail("The token is for rooms and for something else.");
        else if (!Guid.TryParse(context.Principal!.FindFirstValue(Claims.Sub), out var person)) context.Fail("The token doesn't say who it is for.");
        else if (issued == DateTime.MinValue) context.Fail("The token doesn't say when it was made.");
        else
        {
            Claim[] claims = [new(Claims.Sub, person.ToString()), new(Claims.SignedInAt, issued.ToString("O")), new(Claims.AgentScope, scope)];
            context.Principal = new(new ClaimsIdentity(claims, SignIn.Agent));
        }
        return Task.CompletedTask;
    }
}
