using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;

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

/// <summary>Someone in a group, and what they can do there.</summary>
public record Member(Guid Id, string Name, string Email, GroupRole Role);

public record GroupName(Guid Id, string Name);

public record PersonName(Guid Id, string Name);

/// <summary>
/// Someone as an admin sees them, with how many groups they are in. <paramref name="KeycloakPending"/> means that they
/// are deactivated here, but Keycloak hasn't shut their account yet. Deactivating them again tries again.
/// </summary>
public record KnownPerson(Guid Id, string Name, string Email, int Groups, DateTime LastSeenAt, bool Deactivated, bool KeycloakPending);

/// <summary>
/// A group as an admin sees it, with nothing of what is in it but the size of its notes. Those who could be handed
/// the group are there only while its owner is deactivated.
/// </summary>
public record KnownGroup(Guid Id, string Name, string? Owner, bool OwnerDeactivated, int People, long Bytes, IReadOnlyList<PersonName>? Editors);

/// <summary>What came of changing a group, or someone in it.</summary>
public enum MemberChange { Done, NotAMember, NotTheOwner, NeedsAnOwner, CannotEdit, OwnerIsActive }

/// <summary>A link that is waiting to be used. Without a role, it starts a group.</summary>
public record Invitation(Guid Id, string Label, GroupRole? Role, DateTime ExpiresAt);

/// <summary>A link just made. This is the only answer that holds its token.</summary>
public record NewInvitation(Guid Id, string Label, GroupRole? Role, DateTime ExpiresAt, string Token);

/// <summary>An access key, and who made it.</summary>
public record AccessKey(Guid Id, string Name, GroupRole Role, string MadeBy, DateTime ExpiresAt);

/// <summary>A key just made. This is the only answer that holds it.</summary>
public record NewKey(Guid Id, string Name, GroupRole Role, DateTime ExpiresAt, string Key);

/// <summary>What a key is good for: what its maker can do in the group, but never more than its own role.</summary>
public record KeyUse(Guid Person, Guid Group, GroupRole Role);

public enum InvitationState { Open, Used, Expired, Cancelled, Unknown }

/// <summary>What a link's holder can know about it. The details are there only while it is open.</summary>
public record InvitationDetails(
    InvitationState State, GroupName? Group = null, GroupRole? Role = null, string? InvitedBy = null);

/// <summary>
/// What came of accepting. Without a group nothing has changed, and the state says why. If that is "open", a name for
/// the new group was missing.
/// </summary>
public record Acceptance(InvitationState State, GroupName? Group = null);

/// <summary>Part of a list. Send <paramref name="Next"/> back as "after" for the rest; there is none on the last page.</summary>
public record Page<T>(List<T> Items, string? Next);

/// <summary>The row that a page ended at, by what the list is sorted by.</summary>
public record Cursor(DateTime At, Guid Id)
{
    public override string ToString()
    {
        Span<byte> bytes = stackalloc byte[24];
        BinaryPrimitives.WriteInt64BigEndian(bytes, At.Ticks);
        Id.TryWriteBytes(bytes[8..]);
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>Reads it from an address. ASP.NET answers 400 when this gives false.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out Cursor? cursor)
    {
        cursor = null;
        Span<byte> bytes = stackalloc byte[24];
        if (Base64Url.DecodeFromChars(text, bytes, out _, out var written) != OperationStatus.Done || written != bytes.Length) return false;
        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes);
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return false;
        cursor = new(new DateTime(ticks, DateTimeKind.Utc), new Guid(bytes[8..]));
        return true;
    }
}
