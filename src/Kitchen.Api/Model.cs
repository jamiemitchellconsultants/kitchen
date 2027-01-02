namespace Kitchen.Api;

// All lengths are whole millimetres. docs/room-format.md explains the coordinate system.

public enum RoomSource { Sample, Measured, Scanned }
public enum OpeningKind { Door, Window, Opening }
public enum ServiceKind { Water, Waste, Gas, Electric, Extraction, Boiler, Radiator }
public enum UnitKind { Base, Wall, Tall, Worktop, Appliance }

/// <summary>What a placement is drawn as.</summary>
public enum UnitModel
{
    Doors, Drawers, Worktop, Sink, SinkUndermount, Hob, HobInduction, HobTwoBurner, HobWok, HobMixed, Oven, Cooker, Hood, HoodBox, Duct,
    FridgeFreezer, FridgeFreezerSteel, Dishwasher, Washer, Boiler, BoilerOnView, Table, Chair, CutOut, Panel,
}

/// <summary>Which side a door is hinged as you face it. Both is a pair that opens from the middle.</summary>
public enum Hinge { Left, Right, Both }

public enum WorktopFinish { Oak, Walnut, White, Grey, Black, PaleStone }
public enum FloorFinish { StoneTile, DarkTile, Oak, Walnut, MetallicResin }
public enum SplashbackFinish { None, MetroTile, Worktop }
public enum Sheen { Satin, Gloss }
public enum Handles { Bar, None }

/// <summary>A point on the floor, seen from above.</summary>
public record Corner(int X, int Y);

/// <summary>Which side a door is hinged, seen from inside the room. Doors open into the room.</summary>
public enum DoorHinge { Left, Right }

/// <summary>A hole in a wall. Wall n runs from corner n to the next corner. Hinge only matters for doors.</summary>
public record Opening(
    OpeningKind Kind, int Wall, int Offset, int Width, int Height, int Sill, DoorHinge? Hinge = null);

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
/// Without a Model, it is drawn as the plainest unit of its kind. Hinge only matters for things with doors,
/// Rounding for round cut-outs and FrontCorners for worktops.
/// </summary>
public record Placement(
    UnitKind Kind, string Label,
    int Width, int Depth, int Height,
    int X, int Y, int Elevation, double Rotation,
    UnitModel? Model = null, ChosenProduct? Product = null, Hinge? Hinge = null,
    int? Rounding = null, FrontCorners? FrontCorners = null);

/// <summary>The radius of a worktop's front corners, as you face it. Without one, a corner is square.</summary>
public record FrontCorners(int? Left = null, int? Right = null);

/// <summary>The real product chosen for a placement, as it was when chosen. The price is in pounds.</summary>
public record ChosenProduct(string Name, decimal? Price = null, string? Url = null);

/// <summary>
/// Colours and materials. Doors, Walls and WallDoors are colours such as #f2f2ee. Without WallDoors, wall units
/// match the rest.
/// </summary>
public record Finishes(
    string Doors, WorktopFinish Worktop, string Walls, FloorFinish Floor, SplashbackFinish Splashback,
    string? WallDoors = null, Sheen? Sheen = null, Handles? Handles = null);

/// <summary>
/// One candidate design for a room. A room can have any number of these. A Locked one can be copied or
/// unlocked, but not changed or deleted.
/// </summary>
public record DesignOption(
    string Name, string Notes, IReadOnlyList<Placement> Placements, Finishes? Finishes = null, bool? Locked = null);

/// <summary>A real product to use in designs, with its own size. The price is in pounds.</summary>
public record Product(
    string Name, UnitKind Kind, UnitModel Model, int Width, int Depth, int Height,
    decimal? Price = null, string? Url = null, string? Image = null);

public record StoredProduct(Guid Id, DateTime UpdatedAt, Product Product);

/// <summary>Either a link to a product page, or the text copied from one.</summary>
public record ReadRequest(string? Url = null, string? Text = null);

public record StoredRoom(Guid Id, DateTime UpdatedAt, Room Room);
public record StoredOption(Guid Id, Guid RoomId, DateTime UpdatedAt, DesignOption Option);
public record CopyRequest(string Name);

public enum NoteSection { Notes, Drawings, Pictures, Photos, Baselines }

/// <summary>A file kept with the kitchen, such as a page of notes or a photo. Its content is fetched by its name.</summary>
public record StoredNote(string Name, DateTime UpdatedAt, string Title, NoteSection Section, bool OutOfDate, int Size);
