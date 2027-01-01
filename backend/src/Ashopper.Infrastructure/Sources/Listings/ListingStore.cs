using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ashopper.Infrastructure.Sources.Listings;

/// <summary>One product as a shop's category page shows it.</summary>
/// <param name="Kind">The shop's own, finer category name, when it has one ("Pamięć RAM SODIMM DDR5").</param>
/// <param name="Seller">Set when a marketplace seller, not the shop itself, sells it.</param>
/// <param name="Features">Specs under the shop's own names ("Pojemność łączna" → "32 GB").</param>
public sealed record ListingItem(
    string Id, string Brand, string Name, string Url, decimal Price, bool InStock,
    string? Mpn, string? Ean, string? Kind, string? Seller, IReadOnlyDictionary<string, string> Features);

/// <param name="LastPage">The last page the shop really serves, when that is less than <paramref name="PageCount"/>.</param>
public sealed record ListingPage(IReadOnlyList<ListingItem> Items, int PageCount, int? LastPage = null);

/// <summary>
/// What is specific to one shop's category pages: their URLs and how to read them. To add a shop: check its robots.txt
/// and that it serves category pages to an honestly identified client, subclass this, register it in
/// <see cref="All"/>, and add a trimmed page as a fixture test.
/// </summary>
public abstract class ListingStore
{
    public static ListingStore[] All => [new XKomListing(), new MoreleListing(), new MediaMarktListing()];

    /// <summary>Price source key, e.g. "x-kom-listing".</summary>
    public string SourceKey => Key + "-listing";

    public abstract string Key { get; }
    public abstract string Name { get; }
    public abstract string Domain { get; }
    public virtual string MarketCode => "PL";
    /// <summary>Set for a shop that pushes back on a full daily sweep; null = everything, every run.</summary>
    public virtual ListingPace? Pace => null;

    /// <summary>Canonical category slug → the shop's category id or path.</summary>
    public abstract IReadOnlyDictionary<string, string> Categories { get; }

    public abstract Uri PageUrl(string categorySlug, int page);

    /// <summary>Reads a category page. No items means the layout isn't what we expect.</summary>
    public abstract ListingPage Parse(string html, string categorySlug);

    protected static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => NullIfBlank(v.GetString()), JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;

    protected static decimal? Dec(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) && d > 0 ? d : null;

    protected static bool Flag(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    protected static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Plain text of an HTML fragment.</summary>
    protected static string Text(string html) => WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")).Trim();

    protected static int FirstInt(string html, Regex regex, int fallback) =>
        regex.Match(html) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n) ? n : fallback;

    /// <summary>The JSON object that starts right at <paramref name="start"/>, ignoring whatever follows it.</summary>
    protected static JsonElement? ObjectAt(string text, int start)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text[start..]);
        var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
        try
        {
            return JsonDocument.TryParseValue(ref reader, out var doc) ? doc.RootElement : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>x-kom.pl: the page state holds a "products" map with price, stock, manufacturer code and key specs.</summary>
public sealed partial class XKomListing : ListingStore
{
    public override string Key => "x-kom";
    public override string Name => "x-kom";
    public override string Domain => "x-kom.pl";

    /// <summary>
    /// It served a bot challenge after 11 pages in a few minutes. Its 110 pages take about 18 days this way; 3 spare days
    /// for prices cover a block or downtime.
    /// </summary>
    public override ListingPace? Pace { get; } = new(PagesPerDay: 6, BetweenPages: TimeSpan.FromMinutes(3), PriceDays: 21);

    public override IReadOnlyDictionary<string, string> Categories { get; } = new Dictionary<string, string>
    {
        ["pc-cpu"] = "11-procesory",
        ["pc-motherboard"] = "14-plyty-glowne",
        ["pc-ram"] = "28-pamieci-ram",
        ["pc-gpu"] = "345-karty-graficzne",
        ["pc-ssd"] = "1779-dyski-ssd",
        ["pc-psu"] = "2493-zasilacze-komputerowe",
    };

    public override Uri PageUrl(string categorySlug, int page) =>
        new($"https://www.x-kom.pl/g-5/c/{Categories[categorySlug]}.html{(page > 1 ? $"?page={page}" : "")}");

    public override ListingPage Parse(string html, string categorySlug)
    {
        var categoryId = Categories[categorySlug].Split('-')[0];
        var items = new List<ListingItem>();
        if (ProductsMap().Match(html) is { Success: true } m && ObjectAt(html, m.Groups[1].Index) is { } products)
        {
            foreach (var entry in products.EnumerateObject())
            {
                var p = entry.Value;
                // The map also holds products from "recommended" boxes: of other categories, or without specs. Skip both;
                // the ones that belong here come complete on their own page.
                if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("featureSummary", out var summary) || summary.ValueKind != JsonValueKind.Array
                    || !p.TryGetProperty("category", out var category)
                    || (Str(category, "id") != categoryId && Str(category, "parentCategoryId") != categoryId))
                    continue;
                if (Flag(p, "isOutlet") || Dec(p, "price") is not { } price || Str(p, "fullName") is not { } name || Str(p, "webUrl") is not { } url)
                    continue;

                var features = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in summary.EnumerateArray().Select(x => x.GetString()?.Split(':', 2)))
                    if (line is { Length: 2 })
                        features.TryAdd(line[0].Trim(), line[1].Trim());

                var code = Str(p, "producerCode");
                var codeIsEan = code is { Length: 12 or 13 } && code.All(char.IsAsciiDigit); // some entries carry the barcode instead
                items.Add(new ListingItem(
                    entry.Name,
                    p.TryGetProperty("producer", out var producer) ? Str(producer, "name") ?? "" : "",
                    name, new Uri(new Uri("https://www.x-kom.pl"), url).ToString(), price,
                    InStock: Str(p, "availabilityStatus") == "Available",
                    Mpn: codeIsEan ? null : code, Ean: codeIsEan ? code : null,
                    Kind: Str(category, "singularName"), Seller: null, features));
            }
        }
        return new ListingPage(items, FirstInt(html, TotalPages(), 1));
    }

    [GeneratedRegex("""
        "products":(\{)"\d+":\{
        """)]
    private static partial Regex ProductsMap();

    [GeneratedRegex("""
        "totalPages":(\d+)
        """)]
    private static partial Regex TotalPages();
}

/// <summary>morele.net: a JSON list with prices and stock, plus HTML cards with the link and key specs.</summary>
public sealed partial class MoreleListing : ListingStore
{
    /// <summary>The page says an item is sold by a marketplace seller, but not by whom.</summary>
    public const string UnnamedSeller = "marketplace";

    public override string Key => "morele";
    public override string Name => "Morele";
    public override string Domain => "morele.net";

    public override IReadOnlyDictionary<string, string> Categories { get; } = new Dictionary<string, string>
    {
        ["pc-cpu"] = "procesory-45",
        ["pc-motherboard"] = "plyty-glowne-42",
        ["pc-ram"] = "pamieci-ram-38",
        ["pc-gpu"] = "karty-graficzne-12",
        ["pc-ssd"] = "dyski-ssd-518",
        ["pc-psu"] = "zasilacze-komputerowe-61",
    };

    public override Uri PageUrl(string categorySlug, int page) =>
        new($"https://www.morele.net/kategoria/{Categories[categorySlug]}/{(page > 1 ? $",,,,,,,,0,,,,/{page}/" : "")}");

    public override ListingPage Parse(string html, string categorySlug)
    {
        var cards = new Dictionary<string, (string Url, Dictionary<string, string> Features)>();
        foreach (var card in CardStart().Split(html).Skip(1))
        {
            if (CardLink().Match(card) is not { Success: true } link)
                continue;
            var features = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match f in CardFeature().Matches(card))
                features.TryAdd(Text(f.Groups[1].Value).TrimEnd(':', ' '), Text(f.Groups[2].Value));
            cards.TryAdd(link.Groups["id"].Value, (WebUtility.HtmlDecode(link.Groups["url"].Value), features));
        }

        var items = new List<ListingItem>();
        if (CategoryData().Match(html) is { Success: true } m && ObjectAt(html, m.Groups[1].Index) is { } data
            && data.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in list.EnumerateArray())
            {
                if (Str(p, "id") is not { } id || !cards.TryGetValue(id, out var card) || Dec(p, "price") is not { } price || Str(p, "name") is not { } name)
                    continue;
                name = WebUtility.HtmlDecode(name);
                items.Add(new ListingItem(
                    id, WebUtility.HtmlDecode(Str(p, "itemBrand") ?? ""), name, card.Url, price,
                    InStock: Dec(p, "available") is > 0, Mpn: MpnFromName(name), Ean: null, Kind: null,
                    Seller: Flag(p, "marketplace") ? UnnamedSeller : null, card.Features));
            }
        }
        return new ListingPage(items, FirstInt(html, PageCount(), 1));
    }

    /// <summary>Names end with the manufacturer code in brackets: "… CL36 (KF556C36BBEK2-32)".</summary>
    public static string? MpnFromName(string name) =>
        TrailingCode().Match(name) is { Success: true } m && m.Groups[1].Value is { Length: >= 6 } code
        && code.Any(char.IsAsciiDigit) && !KitSize().IsMatch(code) ? code.Trim() : null;

    [GeneratedRegex("""<div[^>]*\bclass="product-card["\s]""")]
    private static partial Regex CardStart();

    [GeneratedRegex("""href="(?<url>https://www\.morele\.net/[^"]*-(?<id>\d+)/)"[^>]*class="product-card__name-link""")]
    private static partial Regex CardLink();

    [GeneratedRegex("""product-card__feature-name">(.*?)</span>\s*<span class="product-card__feature-value">(.*?)</span>""", RegexOptions.Singleline)]
    private static partial Regex CardFeature();

    [GeneratedRegex("""data-serialize-id="category">(\{)""")]
    private static partial Regex CategoryData();

    [GeneratedRegex("""class="pagination dynamic"[^>]*data-count="(\d+)""")]
    private static partial Regex PageCount();

    [GeneratedRegex("""\(([^()]+)\)\s*$""")]
    private static partial Regex TrailingCode();

    [GeneratedRegex("""^\d+\s*x\s*\d+\s*(GB|TB)?$""", RegexOptions.IgnoreCase)]
    private static partial Regex KitSize();
}

/// <summary>mediamarkt.pl: an Apollo cache in the page state with EAN, price, stock, seller and key specs per product.</summary>
public sealed partial class MediaMarktListing : ListingStore
{
    public override string Key => "mediamarkt";
    public override string Name => "MediaMarkt";
    public override string Domain => "mediamarkt.pl";

    public override IReadOnlyDictionary<string, string> Categories { get; } = new Dictionary<string, string>
    {
        ["pc-cpu"] = "procesory-26953",
        ["pc-motherboard"] = "plyty-glowne-26479",
        ["pc-ram"] = "pamieci-ram-26675",
        ["pc-gpu"] = "karty-graficzne-26505",
        ["pc-ssd"] = "dyski-ssd-26499",
        ["pc-psu"] = "zasilacze-komputerowe-26731",
    };

    public override Uri PageUrl(string categorySlug, int page) =>
        new($"https://mediamarkt.pl/pl/category/{Categories[categorySlug]}.html{(page > 1 ? $"?page={page}" : "")}");

    public override ListingPage Parse(string html, string categorySlug)
    {
        var items = new List<ListingItem>();
        if (ApolloState().Match(html) is { Success: true } m
            && ObjectAt(Undefined().Replace(html[m.Groups[1].Index..], "\":null"), 0) is { } cache)
        {
            // Prices are keyed by a JSON blob, so index them by the id inside.
            var prices = cache.EnumerateObject()
                .Where(e => e.Name.StartsWith("CofrPriceFeature:", StringComparison.Ordinal) && Str(e.Value, "id") is not null)
                .GroupBy(e => Str(e.Value, "id")!)
                .ToDictionary(g => g.Key, g => g.First().Value);

            foreach (var entry in cache.EnumerateObject().Where(e => e.Name.StartsWith("CofrCoreFeature:", StringComparison.Ordinal)))
            {
                var p = entry.Value;
                if (Str(p, "id") is not { } id || Str(p, "productName") is not { } name || Str(p, "urlRelative") is not { } url
                    || !prices.TryGetValue(id, out var offer) || !offer.TryGetProperty("price", out var amount) || Dec(amount, "amount") is not { } price
                    || Str(offer, "currency") is not (null or "PLN"))
                    continue;

                var features = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (p.TryGetProperty("highlightedFeatures", out var refs) && refs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in refs.EnumerateArray())
                        if (Str(r, "__ref") is { } key && cache.TryGetProperty(key, out var f) && Str(f, "name") is { } fname && Str(f, "values") is { } value)
                            features.TryAdd(fname, Text(value));
                }

                var status = cache.TryGetProperty($"CofrOnlineStatusFeature:{id}", out var s) ? s : default;
                items.Add(new ListingItem(
                    id[(id.LastIndexOf(':') + 1)..], Str(p, "manufacturerName") ?? "", WebUtility.HtmlDecode(name),
                    new Uri(new Uri("https://mediamarkt.pl"), url).ToString(), price,
                    InStock: Flag(status, "isAvailableAndBuyable"),
                    Mpn: null, Ean: Str(p, "ean"), Kind: null,
                    Seller: offer.TryGetProperty("marketplaceSeller", out var seller) ? Str(seller, "sellerName") : null, features));
            }
        }
        // Past maxPage the shop answers with page 1 again, whatever pageCount says.
        return new ListingPage(items, FirstInt(html, PageCount(), 1), MaxPage().Match(html) is { Success: true } max ? int.Parse(max.Groups[1].Value) : null);
    }

    [GeneratedRegex("""
        "maxPage":(\d{1,4})\b
        """)]
    private static partial Regex MaxPage();

    [GeneratedRegex("""
        "apolloState":(\{)
        """)]
    private static partial Regex ApolloState();

    /// <summary>The state is JavaScript, not JSON: it may contain undefined.</summary>
    [GeneratedRegex(@""":\s*undefined\b")]
    private static partial Regex Undefined();

    [GeneratedRegex("""
        "pageCount":(\d+)
        """)]
    private static partial Regex PageCount();
}
