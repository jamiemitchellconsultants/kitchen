using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using AngleSharp.Html.Parser.Tokens.Struct;
using AngleSharp.Text;

namespace Kitchen.Api;

/// <summary>What could be read about a product. Anything not found, or not certain enough, is null.</summary>
public record ProductDetails(
    string? Name = null, decimal? Price = null,
    int? Width = null, int? Depth = null, int? Height = null,
    string? Image = null, string? Url = null);

/// <summary>
/// Reads a shop's product page. It uses the data shops publish for search engines first, then the wording
/// on the page. A wrong size is worse than a missing one, so it skips sizes for packaging, cut-outs and parts.
/// </summary>
public static partial class ProductReader
{
    /// <summary>The most text that is read, in characters.</summary>
    public const int MaxText = 500_000;

    // Large shop pages have about 10,000 elements. Each takes about 1 KB of memory, however short it is in the page.
    private const int MaxElements = 30_000;
    private const int MaxTokens = 200_000;

    // Browsers stop at 512.
    private const int MaxDepth = 500;

    private static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(3);

    /// <summary>Throws a <see cref="PageException"/> when the page is too much to read.</summary>
    public static ProductDetails ReadPage(Stream html, Uri address) => InTime(() => Read(Parse(html), address));

    /// <summary>
    /// Reads the text of a page, as copied from a browser. It can't tell which line is the name. Throws a
    /// <see cref="PageException"/> when the text is too much to read.
    /// </summary>
    public static ProductDetails ReadText(string text) => InTime(() => Wording(text));

    internal static ProductDetails InTime(Func<ProductDetails> read)
    {
        try
        {
            return read();
        }
        catch (RegexMatchTimeoutException e)
        {
            throw TooMuch(e);
        }
    }

    private static PageException TooMuch(Exception? why = null) => new("That page couldn't be read. Type the details in yourself.", why);

    /// <summary>
    /// The page without what only changes how it looks. It stops at a page that is far larger or deeper than a shop's,
    /// because the time and memory that AngleSharp needs can grow much faster than the page.
    /// </summary>
    private static Document Parse(Stream html)
    {
        var started = Stopwatch.GetTimestamp();
        var (elements, tokens) = (0, 0);
        IElement? last = null;
        void CheckTime()
        {
            if (Stopwatch.GetElapsedTime(started) > MaxTime) throw TooMuch();
        }

        var options = new HtmlParserOptions
        {
            SkipComments = true,
            ShouldEmitAttribute = (ref StructHtmlToken tag, ReadOnlyMemory<char> name) =>
            {
                CheckTime();
                return tag.Name.ToString() switch
                {
                    "meta" => name.Span is "name" or "property" or "content" or "charset" or "http-equiv",
                    "script" => name.Span is "type",
                    _ => false,
                };
            },
            OnCreated = (element, _) =>
            {
                if (++elements > MaxElements) throw TooMuch();
                // The one before is in its place by now, and this one isn't.
                var depth = 0;
                for (INode? node = last; node is not null; node = node.Parent)
                    if (++depth > MaxDepth) throw TooMuch();
                last = element;
            },
        };
        using var source = new TextSource(html);
        return new HtmlParser(options).ParseDocument<Document, Element>(source, (ref StructHtmlToken token, TokenConsumer build) =>
        {
            if (++tokens > MaxTokens) throw TooMuch();
            CheckTime();
            if (token.Type is HtmlTokenType.StartTag or HtmlTokenType.EndTag && PlainName(token.Name.ToString()) is { } plain) token.Name = plain;
            build(ref token);
            return TokenConsumptionResult.Continue;
        });
    }

    /// <summary>
    /// What to call the elements that HTML opens again in every later paragraph if they aren't closed, which makes a small
    /// page huge. By another name they stay where they are. Returns null for any other element.
    /// </summary>
    private static string? PlainName(string name) => name switch
    {
        "a" or "b" or "em" or "font" or "i" or "small" or "strong" => "span",
        "big" or "code" or "nobr" or "s" or "strike" or "tt" or "u" => "x-plain",
        _ => null,
    };

    private static ProductDetails Read(Document page, Uri address)
    {
        var product = new ProductDetails(Url: address.AbsoluteUri);
        var listed = new StringBuilder();

        foreach (var script in page.QuerySelectorAll("script[type='application/ld+json']"))
        {
            if (script.TextContent is not { Length: <= MaxText } data) continue;
            try
            {
                using var json = JsonDocument.Parse(data,
                    new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                if (FindProduct(json.RootElement) is not { } found) continue;
                product = Merge(product, FromData(found, listed));
            }
            // The second is for half of a pair of surrogates.
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // Shops do publish broken data. The rest of the page may still be readable.
            }
        }

        string? Meta(string name) =>
            page.QuerySelector($"meta[property='{name}'], meta[name='{name}']")?.GetAttribute("content");
        var currency = Meta("product:price:currency") ?? Meta("og:price:currency");
        product = Merge(product, new ProductDetails(
            Name: Tidy(Meta("og:title") ?? page.QuerySelector("h1")?.TextContent ?? page.Title),
            Price: currency is null or "GBP" ? Money(Meta("product:price:amount") ?? Meta("og:price:amount")) : null,
            Image: Meta("og:image")));

        product = Merge(product, Sizes(OneSpace(listed.ToString(0, Math.Min(listed.Length, MaxText)), keepLines: true)));
        product = Merge(product, Wording(page.Body is { } body ? TextOf(body) : ""));
        product = Merge(product, WidthFromName(product.Name));
        return product with { Image = WebAddress(product.Image, address) };
    }

    private static ProductDetails Wording(string text)
    {
        text = OneSpace(text, keepLines: true);
        return Sizes(text) with { Price = Money(PriceLine().Match(text) is { Success: true } m ? m.Groups[1].Value : null) };
    }

    private static ProductDetails Merge(ProductDetails a, ProductDetails b) => new(
        a.Name ?? b.Name, a.Price ?? b.Price, a.Width ?? b.Width, a.Depth ?? b.Depth, a.Height ?? b.Height,
        a.Image ?? b.Image, a.Url ?? b.Url);

    // ---- Structured data ----

    private static JsonElement? FindProduct(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Array)
            return e.EnumerateArray().Select(FindProduct).FirstOrDefault(found => found is not null);
        if (e.ValueKind != JsonValueKind.Object) return null;
        if (e.TryGetProperty("@type", out var type) && Strings(type).Any(t => t.EndsWith("Product", StringComparison.Ordinal)))
            return e;
        foreach (var inside in (string[])["@graph", "mainEntity"])
            if (e.TryGetProperty(inside, out var value) && FindProduct(value) is { } found) return found;
        return null;
    }

    private static ProductDetails FromData(JsonElement p, StringBuilder listed)
    {
        foreach (var property in Each(p, "additionalProperty"))
            listed.AppendLine($"{Text(property, "name")}: {Text(property, "value")} {Text(property, "unitText")}");

        return new ProductDetails(
            Tidy(Text(p, "name")), Price(p),
            Length(p, "width"), Length(p, "depth"), Length(p, "height"),
            Each(p, "image").Select(i => i.ValueKind == JsonValueKind.Object ? Text(i, "url") ?? Text(i, "contentUrl") : AsText(i))
                .FirstOrDefault(i => i is not null));
    }

    private static decimal? Price(JsonElement product)
    {
        foreach (var offer in Each(product, "offers"))
        {
            if (Text(offer, "priceCurrency") is { } currency && currency != "GBP") continue;
            if (Money(Text(offer, "price") ?? Text(offer, "lowPrice")) is { } price) return price;
            foreach (var part in Each(offer, "priceSpecification").Concat(Each(offer, "offers")))
                if (Text(part, "priceCurrency") is null or "GBP" && Money(Text(part, "price")) is { } inner) return inner;
        }
        return null;
    }

    private static int? Length(JsonElement product, string name)
    {
        foreach (var e in Each(product, name))
        {
            var text = e.ValueKind == JsonValueKind.Object ? Text(e, "value") : AsText(e);
            var unit = e.ValueKind == JsonValueKind.Object ? Text(e, "unitCode") ?? Text(e, "unitText") : null;
            if (text is null || WithUnit().Match(text) is not { Success: true } m) continue;
            var found = m.Groups["unit"].Success ? m.Groups["unit"].Value : unit;
            if (found is not null && Millimetres(m.Groups["n"].Value, found) is { } length) return length;
        }
        return null;
    }

    private static IEnumerable<JsonElement> Each(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var value)) return [];
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [value];
    }

    private static IEnumerable<string> Strings(JsonElement e) =>
        (e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : Enumerable.Repeat(e, 1)).Select(AsText).OfType<string>();

    private static string? Text(JsonElement e, string name) => Each(e, name).Select(AsText).FirstOrDefault();

    private static string? AsText(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetRawText(),
        _ => null,
    };

    // ---- Wording ----

    private static ProductDetails Sizes(string text)
    {
        foreach (var triple in (Regex[])[LetterFirst(), LetterLast()])
            foreach (Match m in triple.Matches(text))
            {
                if (AboutSomethingElse(text, m.Index)) continue;
                var letters = m.Groups["d"].Captures.Select(c => char.ToUpperInvariant(c.Value[0])).ToList();
                if (letters.Distinct().Count() != 3) continue;
                var numbers = m.Groups["n"].Captures.Select(c => c.Value).ToList();
                // One unit usually covers all three. With none at all, only centimetres give sizes this small.
                var unit = m.Groups["unit"].Captures.LastOrDefault()?.Value
                    ?? (numbers.All(n => decimal.Parse(n, CultureInfo.InvariantCulture) < 250) ? "cm" : "mm");
                int? Of(char letter) => Millimetres(numbers[letters.IndexOf(letter)], unit);
                return new ProductDetails(Width: Of('W'), Depth: Of('D'), Height: Of('H'));
            }

        var labelled = LabelledSize().Matches(text).Where(m => !AboutSomethingElse(text, m.Index))
            .ToLookup(m => m.Groups["what"].Value, StringComparer.OrdinalIgnoreCase);
        return new ProductDetails(Width: Labelled(labelled["width"]), Depth: Labelled(labelled["depth"]), Height: Labelled(labelled["height"]));
    }

    private static int? Labelled(IEnumerable<Match> all)
    {
        // "Width (mm)" followed by a bare number may be a list of the sizes on sale, so prefer "60 cm".
        var best = all.FirstOrDefault(m => m.Groups["unit"].Success) ?? all.FirstOrDefault(m => m.Groups["labelUnit"].Success);
        return best is null ? null
            : Millimetres(best.Groups["n"].Value, best.Groups["unit"].Success ? best.Groups["unit"].Value : best.Groups["labelUnit"].Value);
    }

    private static ProductDetails WidthFromName(string? name) =>
        new(Width: name is not null && WidthInName().Match(name) is { Success: true } m
            ? Millimetres(m.Groups["n"].Value, m.Groups["unit"].Value) : null);

    /// <summary>Whether the nearest heading before a size says it is for the box it comes in, or the hole it goes in.</summary>
    private static bool AboutSomethingElse(string text, int at)
    {
        var lines = text[Math.Max(0, at - 400)..at].Split('\n');
        if (SomethingElse().IsMatch(lines[^1])) return true;
        // Skip back over the other sizes in the same list, to what it is a list of.
        var heading = lines.SkipLast(1).LastOrDefault(l => l.Any(char.IsLetter) && !l.Any(char.IsAsciiDigit)
            && !JustALabel().IsMatch(l));
        return heading is { Length: < 80 } && SomethingElse().IsMatch(heading);
    }

    private static string TextOf(INode body)
    {
        var text = new StringBuilder();
        // In reverse. null is the end of a line.
        var left = new Stack<INode?>();
        AddChildren(body);
        while (text.Length < MaxText && left.TryPop(out var node))
        {
            if (node is null) text.Append('\n');
            else if (node is IText t) text.Append(OneSpace(t.Data.AsSpan(0, Math.Min(t.Data.Length, MaxText))));
            else if (node is IElement e && e.LocalName is not ("script" or "style" or "noscript" or "template" or "svg"))
            {
                if (e.LocalName is not ("span" or "sup" or "sub"))
                {
                    text.Append('\n');
                    left.Push(null);
                }
                AddChildren(e);
            }
        }
        return text.ToString(0, Math.Min(text.Length, MaxText));

        void AddChildren(INode parent)
        {
            for (var i = parent.ChildNodes.Length - 1; i >= 0; i--) left.Push(parent.ChildNodes[i]);
        }
    }

    /// <summary>
    /// The text with one space, or one line break, in place of each run of blank space. The patterns below rely on that:
    /// two parts of a pattern that could share a long run would try every way to.
    /// </summary>
    private static string OneSpace(ReadOnlySpan<char> text, bool keepLines = false)
    {
        var tidy = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                tidy.Append(text[i]);
                continue;
            }
            var endsLine = false;
            for (; i < text.Length && char.IsWhiteSpace(text[i]); i++) endsLine |= text[i] == '\n';
            i--;
            tidy.Append(endsLine && keepLines ? '\n' : ' ');
        }
        return tidy.ToString();
    }

    // ---- Values ----

    private static int? Millimetres(string number, string unit)
    {
        if (!decimal.TryParse(number.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)) return null;
        decimal? scale = unit.Trim().ToLowerInvariant() switch
        {
            "mm" or "mmt" or "millimetres" or "millimeters" => 1,
            "cm" or "cmt" or "centimetres" or "centimeters" => 10,
            "m" or "mtr" or "metres" or "meters" => 1000,
            "in" or "inh" or "inches" => 25.4m,
            _ => null,
        };
        return n * scale is >= 1 and <= 10_000 and var mm ? (int)Math.Round(mm, MidpointRounding.AwayFromZero) : null;
    }

    private static decimal? Money(string? text) =>
        decimal.TryParse(text?.Replace("£", "").Replace(",", "").Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price)
        && price is > 0 and <= Validation.MaxPrice ? Math.Round(price, 2) : null;

    private static string? Tidy(string? name)
    {
        name = OneSpace(name.AsSpan(0, Math.Min(name?.Length ?? 0, MaxText))).Trim();
        return name.Length == 0 ? null : name.Length <= 200 ? name : name[..200].TrimEnd();
    }

    private static string? WebAddress(string? text, Uri page) =>
        text is not null && Uri.TryCreate(page, text, out var uri) && Validation.IsWebAddress(uri.AbsoluteUri) ? uri.AbsoluteUri : null;

    // In milliseconds, for one match. Each pattern takes a time in line with its text, so this is for a mistake.
    private const int PatternTime = 1000;

    private const string Number = @"(?<n>(?>[0-9]{1,5}(?:\.[0-9]+)?))";
    private const string Unit = @"(?:\s?(?<unit>mm|cm|m)\b)?";
    private const string First = @"\(?\b(?<d>[HWD])\)?\s?[:=]?\s?" + Number + Unit;
    private const string Last = Number + Unit + @"\s?\(?(?<d>[HWD])\b\)?";
    private const string By = @"\s?[x×*,]\s?";

    [GeneratedRegex(First + By + First + By + First, RegexOptions.IgnoreCase, PatternTime)]
    private static partial Regex LetterFirst();

    [GeneratedRegex(@"(?<![0-9.])" + Last + By + Last + By + Last, RegexOptions.IgnoreCase, PatternTime)]
    private static partial Regex LetterLast();

    // Only at the start of a line, so that "Frame, depth 60 cm" is not taken for the depth.
    [GeneratedRegex(@"^(?>[ •*·-]*)(?:(?:product|overall|total|assembled|external|unit|cabinet|maximum|max\.?)\s)?(?<what>width|depth|height)\s?(?:\((?<labelUnit>mm|cm|m)\))?\s?[:|-]?\s?(?<n>[0-9]{1,2},[0-9]{3}|[0-9]{1,5}(?:\.[0-9]+)?)(?:\s?(?<unit>mm|cm|m)\b)?",
        RegexOptions.IgnoreCase | RegexOptions.Multiline, PatternTime)]
    private static partial Regex LabelledSize();

    [GeneratedRegex(@"^\s*" + Number + @"\s*(?<unit>mm|cm|m|in)?\b", RegexOptions.IgnoreCase, PatternTime)]
    private static partial Regex WithUnit();

    [GeneratedRegex(@"(?<![0-9x×.]\s?)\b(?<n>[0-9]{2,4})\s?(?<unit>mm|cm)\b(?!\s?[x×])", RegexOptions.IgnoreCase, PatternTime)]
    private static partial Regex WidthInName();

    [GeneratedRegex(@"packag|packed|\bbox|apertur|cut-?\s?out|niche|recess|installation|space needed|\bbowl|cavity", RegexOptions.IgnoreCase, PatternTime)]
    private static partial Regex SomethingElse();

    [GeneratedRegex(@"^\W*(?:width|depth|height|length|weight)\W*(?:\((?:mm|cm|m|kg)\)\W*)?$", RegexOptions.IgnoreCase, PatternTime)]
    private static partial Regex JustALabel();

    [GeneratedRegex(@"^ ?(?:price|now|only)?\s?:?\s?£\s?((?>[0-9]{1,3}(?:,[0-9]{3})+(?:\.[0-9]{2})?|[0-9]+(?:\.[0-9]{2})?))(?!\s?(?:off|deposit|per|a month|/))",
        RegexOptions.IgnoreCase | RegexOptions.Multiline, PatternTime)]
    private static partial Regex PriceLine();
}
