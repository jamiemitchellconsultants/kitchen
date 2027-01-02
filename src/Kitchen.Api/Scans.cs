namespace Kitchen.Api;

/// <summary>
/// What a corrected scan says about a room that is in Kitchen already. Seen is the room's updatedAt when the phone last
/// saw it. The scan's walls are numbered as the room's are, because it was made from the same scan.
/// </summary>
public record ScannedRoom(
    string Name, int CeilingHeight, IReadOnlyList<Corner> Corners, IReadOnlyList<Opening> Openings, DateTime? Seen = null)
{
    /// <summary>The scan as a room of its own, which has to be valid before it is merged into another.</summary>
    public Room Alone() => new(Name, RoomSource.Scanned, CeilingHeight, Corners, Openings, []);
}

public static class Scans
{
    /// <summary>
    /// The room with the scan's name, height, corners and openings. A door that is still on the same wall, and overlaps
    /// where it was, keeps its hinge as it is here, also when it has none. The rest of the room stays as it is.
    /// </summary>
    public static Room Merge(Room kept, ScannedRoom scan)
    {
        var openings = scan.Openings.ToArray();
        // Every door takes part, even without a hinge, so that a door beside it can't be mistaken for it.
        var pairs = from before in Doors(kept.Openings)
                    from after in Doors(openings)
                    where before.Door.Wall == after.Door.Wall
                    let overlap = Overlap(before.Door, after.Door)
                    where overlap > 0
                    orderby overlap descending
                    select (Before: before, After: after);
        var (used, placed) = (new HashSet<int>(), new HashSet<int>());
        foreach (var (before, after) in pairs)
        {
            if (used.Contains(before.Index) || placed.Contains(after.Index)) continue;
            used.Add(before.Index);
            placed.Add(after.Index);
            openings[after.Index] = after.Door with { Hinge = before.Door.Hinge };
        }
        return kept with { Name = scan.Name, CeilingHeight = scan.CeilingHeight, Corners = scan.Corners, Openings = openings };
    }

    private static List<(int Index, Opening Door)> Doors(IReadOnlyList<Opening> openings) =>
        [.. openings.Index().Where(opening => opening.Item.Kind == OpeningKind.Door)];

    /// <summary>How much of the wall both take up, in millimetres. It is less than 0 when there is a gap between them.</summary>
    private static int Overlap(Opening a, Opening b) => Math.Min(a.Offset + a.Width, b.Offset + b.Width) - Math.Max(a.Offset, b.Offset);
}
