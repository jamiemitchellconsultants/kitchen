namespace Kitchen.Api;

/// <summary>What someone can do in a group. In order: each includes the ones before it.</summary>
public enum GroupRole { View, Edit, Owner }

public static class GroupRoles
{
    /// <summary>The role as the database and claims have it.</summary>
    public static string Text(this GroupRole role) => role switch
    {
        GroupRole.View => "view",
        GroupRole.Edit => "edit",
        GroupRole.Owner => "owner",
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    public static GroupRole Read(string text) => text switch
    {
        "view" => GroupRole.View,
        "edit" => GroupRole.Edit,
        "owner" => GroupRole.Owner,
        _ => throw new FormatException($"\"{text}\" is not a role."),
    };
}

/// <summary>A group that someone is in, and what they can do there.</summary>
public record Membership(Guid Id, string Name, GroupRole Role);
