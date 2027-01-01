using Kitchen.Api;

namespace Kitchen.Api.Tests;

public class ValidationTests
{
    private static readonly Corner[] Rectangle = [new(0, 0), new(4000, 0), new(4000, 3000), new(0, 3000)];

    private static Room RoomWith(Corner[]? corners = null, params Opening[] openings) =>
        new("Test", RoomSource.Sample, 2400, corners ?? Rectangle, openings, []);

    private static Opening Window(int wall = 0, int offset = 0, int width = 1000, int height = 1000, int sill = 1000) =>
        new(OpeningKind.Window, wall, offset, width, height, sill);

    [Fact]
    public void Accepts_an_L_shaped_room() =>
        Assert.Empty(Validation.Check(RoomWith(
            [new(0, 0), new(4000, 0), new(4000, 2000), new(2000, 2000), new(2000, 4000), new(0, 4000)])));

    [Fact]
    public void Accepts_a_corner_part_way_along_a_straight_wall() =>
        Assert.Empty(Validation.Check(RoomWith([new(0, 0), new(2000, 0), new(4000, 0), new(4000, 3000), new(0, 3000)])));

    [Fact]
    public void Rejects_two_corners() =>
        Assert.Contains("corners", Validation.Check(RoomWith([new(0, 0), new(4000, 0)])));

    [Fact]
    public void Rejects_clockwise_corners() =>
        Assert.Contains("anticlockwise", Validation.Check(RoomWith([.. Rectangle.Reverse()]))["corners"][0]);

    public static TheoryData<Corner[]> BadOutlines => new()
    {
        { [new(0, 0), new(4000, 3000), new(4000, 0), new(0, 3000)] },              // bow tie
        { [new(0, 0), new(0, 0), new(4000, 0), new(4000, 3000)] },                 // zero-length wall
        { [new(0, 0), new(4000, 0), new(2000, 0), new(2000, 3000)] },              // doubles back
        { [new(0, 0), new(4000, 0), new(4000, 3000), new(2000, 0), new(0, 3000)] }, // touches a wall
    };

    [Theory, MemberData(nameof(BadOutlines))]
    public void Rejects_walls_that_cross_or_touch(Corner[] corners) =>
        Assert.Contains("cross", Validation.Check(RoomWith(corners))["corners"][0]);

    [Fact]
    public void Accepts_an_opening_that_fills_its_wall() =>
        Assert.Empty(Validation.Check(RoomWith(null, Window(offset: 0, width: 4000, height: 2400, sill: 0))));

    public static TheoryData<Opening, string> BadOpenings => new()
    {
        { Window(wall: 4), "openings[0].wall" },
        { Window(wall: -1), "openings[0].wall" },
        { Window(offset: 3500), "openings[0].width" },
        { Window(wall: 3, offset: 2100), "openings[0].width" }, // the last wall runs back to corner 0
        { Window(height: 1500), "openings[0].height" },
        { Window(offset: -1), "openings[0].offset" },
        { Window(width: int.MaxValue), "openings[0].width" },
    };

    [Theory, MemberData(nameof(BadOpenings))]
    public void Rejects_openings_that_do_not_fit(Opening opening, string field) =>
        Assert.Contains(field, Validation.Check(RoomWith(null, opening)));

    [Fact]
    public void Openings_may_sit_side_by_side_or_above_each_other_but_not_overlap()
    {
        var first = Window(offset: 500, height: 500);
        Assert.Empty(Validation.Check(RoomWith(null, first, Window(offset: 1500))));
        Assert.Empty(Validation.Check(RoomWith(null, first, Window(offset: 500, sill: 1500, height: 500))));
        Assert.Empty(Validation.Check(RoomWith(null, first, Window(wall: 1, offset: 500))));
        Assert.Contains("openings[1]", Validation.Check(RoomWith(null, first, Window(offset: 1499))));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(359.5, true)]
    [InlineData(360, false)]
    [InlineData(-90, false)]
    [InlineData(double.NaN, false)]
    public void Checks_rotation(double rotation, bool valid)
    {
        var option = new DesignOption("Test", "", [new(UnitKind.Base, "Unit", 600, 600, 870, 0, 0, 0, rotation)]);
        Assert.Equal(valid, Validation.Check(option).Count == 0);
    }

    [Theory]
    [InlineData("#f2F2ee", true)]
    [InlineData("f2f2ee", false)]
    [InlineData("#f2f2e", false)]
    [InlineData("#f2f2eg", false)]
    [InlineData("red", false)]
    public void Checks_colours(string colour, bool valid)
    {
        var finishes = new Finishes(colour, WorktopFinish.Oak, "#ffffff", FloorFinish.Oak, SplashbackFinish.None);
        Assert.Equal(!valid, Validation.Check(new DesignOption("Test", "", [], finishes)).ContainsKey("finishes.doors"));
        var wall = finishes with { Doors = "#ffffff", WallDoors = colour };
        Assert.Equal(!valid, Validation.Check(new DesignOption("Test", "", [], wall)).ContainsKey("finishes.wallDoors"));
    }
}
