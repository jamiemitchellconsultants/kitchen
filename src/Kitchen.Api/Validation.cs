namespace Kitchen.Api;

public static class Validation
{
    // Well above any domestic room. It catches metres/millimetres mix-ups and keeps the geometry
    // arithmetic far away from overflow.
    public const int MaxLength = 50_000;

    // Far more than a real kitchen has. Checking compares each corner and opening with the others.
    private const int MaxCorners = 500, MaxOpenings = 200, MaxServices = 200, MaxPlacements = 1000;
    private const int MaxNotes = 20_000;

    public static Dictionary<string, string[]> Check(Room room)
    {
        var errors = new Errors();
        errors.Name("name", room.Name);
        errors.Size("ceilingHeight", room.CeilingHeight);

        if (errors.IsBadList("corners", room.Corners, MaxCorners) | errors.IsBadList("openings", room.Openings, MaxOpenings)
            | errors.IsBadList("services", room.Services, MaxServices))
            return errors.ToDictionary();

        var corners = room.Corners;
        for (var i = 0; i < corners.Count; i++)
        {
            errors.Position($"corners[{i}].x", corners[i].X);
            errors.Position($"corners[{i}].y", corners[i].Y);
        }

        if (corners.Count < 3)
            errors.Add("corners", "A room needs at least 3 corners.");
        else if (Crosses(corners))
            errors.Add("corners", "Walls must not cross, touch or have zero length.");
        else if (SignedDoubleArea(corners) <= 0)
            errors.Add("corners", "List corners anticlockwise as seen from above.");

        // Openings are measured along walls, so they can only be checked against a valid outline.
        if (!errors.Any)
            CheckOpenings(room, errors);

        for (var i = 0; i < room.Services.Count; i++)
        {
            errors.Position($"services[{i}].x", room.Services[i].X);
            errors.Position($"services[{i}].y", room.Services[i].Y);
            errors.NotNegative($"services[{i}].height", room.Services[i].Height);
        }

        return errors.ToDictionary();
    }

    public const decimal MaxPrice = 1_000_000;

    public static bool IsWebAddress(string? text) =>
        text is { Length: <= 2000 } && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https");

    public static Dictionary<string, string[]> Check(Product product)
    {
        var errors = new Errors();
        errors.Product("", product.Name, product.Price, product.Url);
        errors.Size("width", product.Width);
        errors.Size("depth", product.Depth);
        errors.Size("height", product.Height);
        errors.WebAddress("image", product.Image);
        return errors.ToDictionary();
    }

    public static Dictionary<string, string[]> Check(DesignOption option)
    {
        var errors = new Errors();
        errors.Name("name", option.Name);
        if (option.Notes.Length > MaxNotes) errors.Add("notes", $"Must be at most {MaxNotes} characters.");
        if (option.Finishes is { } finishes)
        {
            errors.Colour("finishes.doors", finishes.Doors);
            errors.Colour("finishes.walls", finishes.Walls);
            if (finishes.WallDoors is { } wallDoors) errors.Colour("finishes.wallDoors", wallDoors);
        }
        if (errors.IsBadList("placements", option.Placements, MaxPlacements)) return errors.ToDictionary();

        for (var i = 0; i < option.Placements.Count; i++)
        {
            var p = option.Placements[i];
            errors.Name($"placements[{i}].label", p.Label);
            errors.Size($"placements[{i}].width", p.Width);
            errors.Size($"placements[{i}].depth", p.Depth);
            errors.Size($"placements[{i}].height", p.Height);
            errors.Position($"placements[{i}].x", p.X);
            errors.Position($"placements[{i}].y", p.Y);
            errors.NotNegative($"placements[{i}].elevation", p.Elevation);
            if (p.Rounding is { } rounding) errors.Size($"placements[{i}].rounding", rounding);
            if (p.FrontCorners?.Left is { } left) errors.Size($"placements[{i}].frontCorners.left", left);
            if (p.FrontCorners?.Right is { } right) errors.Size($"placements[{i}].frontCorners.right", right);
            if (p.Product is { } product)
                errors.Product($"placements[{i}].product.", product.Name, product.Price, product.Url);
            if (p.Rotation is not (>= 0 and < 360))
                errors.Add($"placements[{i}].rotation", "Must be at least 0 and less than 360.");
        }

        return errors.ToDictionary();
    }

    private static void CheckOpenings(Room room, Errors errors)
    {
        for (var i = 0; i < room.Openings.Count; i++)
        {
            var o = room.Openings[i];
            var at = $"openings[{i}]";
            if (o.Wall < 0 || o.Wall >= room.Corners.Count)
            {
                errors.Add($"{at}.wall", $"Must be from 0 to {room.Corners.Count - 1}.");
                continue;
            }

            errors.Size($"{at}.width", o.Width);
            errors.Size($"{at}.height", o.Height);
            errors.NotNegative($"{at}.offset", o.Offset);
            errors.NotNegative($"{at}.sill", o.Sill);

            var a = room.Corners[o.Wall];
            var b = room.Corners[(o.Wall + 1) % room.Corners.Count];
            var wallLength = Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
            // Corners are rounded to whole millimetres, so allow one millimetre of slack.
            if ((long)o.Offset + o.Width > wallLength + 1)
                errors.Add($"{at}.width", $"Runs past the end of wall {o.Wall}, which is {wallLength:0} mm long.");
            if ((long)o.Sill + o.Height > room.CeilingHeight)
                errors.Add($"{at}.height", "Reaches above the ceiling.");

            for (var j = 0; j < i; j++)
            {
                var other = room.Openings[j];
                if (other.Wall == o.Wall
                    && o.Offset < (long)other.Offset + other.Width && other.Offset < (long)o.Offset + o.Width
                    && o.Sill < (long)other.Sill + other.Height && other.Sill < (long)o.Sill + o.Height)
                {
                    errors.Add(at, $"Overlaps openings[{j}].");
                    // One is enough to put right, and naming them all grows with the square of how many there are.
                    break;
                }
            }
        }
    }

    private static long SignedDoubleArea(IReadOnlyList<Corner> c)
    {
        long sum = 0;
        for (var i = 0; i < c.Count; i++)
        {
            var next = c[(i + 1) % c.Count];
            sum += (long)c[i].X * next.Y - (long)next.X * c[i].Y;
        }
        return sum;
    }

    private static bool Crosses(IReadOnlyList<Corner> c)
    {
        var n = c.Count;
        for (var i = 0; i < n; i++)
        {
            var (a, b, after) = (c[i], c[(i + 1) % n], c[(i + 2) % n]);
            if (a == b) return true;
            // Neighbouring walls share a corner, so only doubling straight back is wrong.
            if (Turn(a, b, after) == 0 && Dot(b, a, after) > 0) return true;

            for (var j = i + 2; j < n; j++)
            {
                if (i == 0 && j == n - 1) continue;
                if (Touch(a, b, c[j], c[(j + 1) % n])) return true;
            }
        }
        return false;
    }

    private static bool Touch(Corner a, Corner b, Corner c, Corner d)
    {
        int d1 = Turn(a, b, c), d2 = Turn(a, b, d), d3 = Turn(c, d, a), d4 = Turn(c, d, b);
        if (d1 * d2 < 0 && d3 * d4 < 0) return true;
        return (d1 == 0 && Within(a, b, c)) || (d2 == 0 && Within(a, b, d))
            || (d3 == 0 && Within(c, d, a)) || (d4 == 0 && Within(c, d, b));
    }

    private static int Turn(Corner a, Corner b, Corner c) =>
        Math.Sign((long)(b.X - a.X) * (c.Y - a.Y) - (long)(b.Y - a.Y) * (c.X - a.X));

    private static long Dot(Corner from, Corner a, Corner b) =>
        (long)(a.X - from.X) * (b.X - from.X) + (long)(a.Y - from.Y) * (b.Y - from.Y);

    private static bool Within(Corner a, Corner b, Corner p) =>
        p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X)
        && p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y);

    private sealed class Errors
    {
        private readonly Dictionary<string, List<string>> found = [];

        public bool Any => found.Count > 0;

        public void Add(string field, string message)
        {
            if (!found.TryGetValue(field, out var list)) found[field] = list = [];
            list.Add(message);
        }

        /// <summary>Whether it is no use looking at each item.</summary>
        public bool IsBadList<T>(string field, IReadOnlyList<T> items, int most) where T : class
        {
            if (items.Count > most)
            {
                Add(field, $"Must have at most {most}.");
                return true;
            }
            // The JSON reader rejects null fields but lets null list items through.
            if (!items.Any(item => item is null)) return false;
            Add(field, "Must not contain null.");
            return true;
        }

        public void Name(string field, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 200)
                Add(field, "Must be 1 to 200 characters.");
        }

        public void Product(string at, string name, decimal? price, string? url)
        {
            Name($"{at}name", name);
            if (price is < 0 or > MaxPrice) Add($"{at}price", $"Must be from 0 to {MaxPrice}.");
            WebAddress($"{at}url", url);
        }

        public void WebAddress(string field, string? value)
        {
            if (value is not null && !IsWebAddress(value)) Add(field, "Must be a web address, starting with https://.");
        }

        public void Colour(string field, string value)
        {
            if (value.Length != 7 || value[0] != '#' || !value.AsSpan(1).ContainsOnlyHex())
                Add(field, "Must be a colour such as #f2f2ee.");
        }

        public void Size(string field, int value)
        {
            if (value is < 1 or > MaxLength) Add(field, $"Must be from 1 to {MaxLength} mm.");
        }

        public void NotNegative(string field, int value)
        {
            if (value is < 0 or > MaxLength) Add(field, $"Must be from 0 to {MaxLength} mm.");
        }

        public void Position(string field, int value)
        {
            if (value is < -MaxLength or > MaxLength) Add(field, $"Must be within {MaxLength} mm of the origin.");
        }

        public Dictionary<string, string[]> ToDictionary() =>
            found.ToDictionary(e => e.Key, e => e.Value.ToArray());
    }
}

file static class HexExtensions
{
    public static bool ContainsOnlyHex(this ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }
}
