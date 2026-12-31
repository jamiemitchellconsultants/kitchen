namespace Kitchen.Api;

// All lengths are whole millimetres. docs/room-format.md explains the coordinate system.

public enum RoomSource { Sample, Measured, Scanned }
public enum OpeningKind { Door, Window, Opening }
public enum ServiceKind { Water, Waste, Gas, Electric, Extraction, Boiler, Radiator }
public enum UnitKind { Base, Wall, Tall, Worktop, Appliance }

/// <summary>A point on the floor, seen from above.</summary>
public record Corner(int X, int Y);

/// <summary>A hole in a wall. Wall n runs from corner n to the next corner.</summary>
public record Opening(OpeningKind Kind, int Wall, int Offset, int Width, int Height, int Sill);

/// <summary>Somewhere a service enters or is fixed in the room.</summary>
public record ServicePoint(ServiceKind Kind, int X, int Y, int Height);

public record Room(
    string Name,
    RoomSource Source,
    int CeilingHeight,
    IReadOnlyList<Corner> Corners,
    IReadOnlyList<Opening> Openings,
    IReadOnlyList<ServicePoint> Services);

/// <summary>
/// A cabinet or appliance in the room. X and Y are the centre of its footprint and Elevation is the
/// height of its underside. At rotation 0 its back faces -Y; rotation is anticlockwise in degrees.
/// </summary>
public record Placement(
    UnitKind Kind, string Label,
    int Width, int Depth, int Height,
    int X, int Y, int Elevation, double Rotation);

/// <summary>One candidate design for a room. A room can have any number of these.</summary>
public record DesignOption(string Name, string Notes, IReadOnlyList<Placement> Placements);

public record StoredRoom(Guid Id, DateTime UpdatedAt, Room Room);
public record StoredOption(Guid Id, Guid RoomId, DateTime UpdatedAt, DesignOption Option);
public record CopyRequest(string Name);
