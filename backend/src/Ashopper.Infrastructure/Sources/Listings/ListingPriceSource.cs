using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ashopper.Infrastructure.Scraping;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Ashopper.Infrastructure.Sources.Listings;

/// <summary>Bound from "Sources:Listings".</summary>
public sealed class ListingOptions
{
    public const string Section = "Sources:Listings";

    /// <summary>Off by default: a sweep sends a few hundred requests to real shops.</summary>
    public bool Enabled { get; set; }

    /// <summary>Safety cap. A category with more pages is read only this far.</summary>
    public int MaxPagesPerCategory { get; set; } = 80;

    /// <summary>Only these categories (canonical slugs); empty = every category the shop has.</summary>
    public List<string> Categories { get; set; } = [];
}

/// <summary>
/// Reads a shop's category pages, so products and prices arrive without anyone pasting links. Every request goes through
/// <see cref="PoliteFetcher"/>: honest User-Agent, robots.txt, spacing shared with the link scraper, and no way around
/// a bot challenge.
/// </summary>
public sealed partial class ListingPriceSource(
    ListingStore store, PoliteFetcher fetcher, IOptions<ListingOptions> options, ILogger<ListingPriceSource> logger) : IPriceSource
{
    public string Key => store.SourceKey;
    public IReadOnlySet<string> Markets { get; } = new HashSet<string> { store.MarketCode };
    public IReadOnlySet<string> CategorySlugs { get; } = store.Categories.Keys
        .Where(c => options.Value.Categories.Count == 0 || options.Value.Categories.Contains(c))
        .ToHashSet();

    public async IAsyncEnumerable<SourceProduct> DiscoverAsync(
        string marketCode, string categorySlug, [EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>();
        string? problem = null;
        int pageCount = 1, lastPage = 1, errorsInARow = 0;

        for (var page = 1; page <= lastPage; page++)
        {
            var url = store.PageUrl(categorySlug, page);
            var fetch = await fetcher.FetchAsync(url, ct);
            if (fetch.Kind == FetchKind.NotFound && page > 1)
                break; // the category shrank while we were reading it

            ListingPage? listing = null;
            if (fetch.Kind == FetchKind.Ok)
            {
                listing = TryParse(fetch.Html!, categorySlug, url);
                if (listing is null or { Items.Count: 0 })
                    problem = $"No products found on {url}; the page layout may have changed.";
            }
            else
            {
                problem = $"{url}: {fetch.Kind} {fetch.Detail}";
            }

            if (listing is null or { Items.Count: 0 })
            {
                // One bad page is skipped; a push-back, a bad first page or two bad pages in a row end the category.
                errorsInARow++;
                if (page == 1 || errorsInARow >= 2 || fetch.Kind is not (FetchKind.Ok or FetchKind.Error))
                    break;
                continue;
            }

            errorsInARow = 0;
            pageCount = listing.PageCount;
            lastPage = Math.Min(Math.Min(pageCount, listing.LastPage ?? pageCount), options.Value.MaxPagesPerCategory);
            if (listing.Items.All(i => seen.Contains(i.Id)))
            {
                lastPage = page - 1; // the shop repeats itself instead of serving more pages
                break;
            }
            var kept = 0;
            foreach (var item in listing.Items)
            {
                // Lists reorder while we page through them, so the same product can show up twice.
                if (!seen.Add(item.Id) || ListingSpecs.Read(categorySlug, item) is not { } attributes)
                    continue;
                kept++;
                yield return ToProduct(item, attributes);
            }
            logger.LogInformation("{Store} {Category} page {Page}/{Pages}: {Items} products, {Kept} kept",
                store.Name, categorySlug, page, pageCount, listing.Items.Count, kept);
        }

        if (problem is not null)
            throw new DiscoveryIncompleteException(problem);
        if (lastPage < pageCount)
            throw new DiscoveryIncompleteException($"Read {lastPage} of {pageCount} pages: limited by the shop or by Sources:Listings:MaxPagesPerCategory.", isFailure: false);
    }

    private ListingPage? TryParse(string html, string categorySlug, Uri url)
    {
        try
        {
            return store.Parse(html, categorySlug);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Parsing {Url} failed", url);
            return null;
        }
    }

    private SourceProduct ToProduct(ListingItem item, Dictionary<string, string> attributes) => new(
        ExternalId: item.Id,
        Brand: Truncate(item.Brand, 100),
        Model: Truncate(ModelName(item), 200),
        Name: Truncate(item.Name, 400),
        Ean: item.Ean is { Length: >= 8 and <= 14 } ean ? ean : null,
        Mpn: item.Mpn is { Length: <= 100 } mpn ? mpn : null,
        attributes,
        [new SourceOffer(item.Id, store.Name, store.Domain, item.Url, decimal.Round(item.Price, 2), "PLN", item.InStock, item.Seller)]);

    /// <summary>The name without the category word, brand and bracketed manufacturer code.</summary>
    public static string ModelName(ListingItem item)
    {
        var s = CategoryWord().Replace(item.Name.Trim(), "");
        if (item.Mpn is { } mpn)
            s = s.Replace($"({mpn})", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (item.Brand.Length > 0 && s.StartsWith(item.Brand, StringComparison.OrdinalIgnoreCase))
            s = s[item.Brand.Length..].Trim();
        s = Marketing().Replace(s, "").Trim();
        return s.Length > 0 ? s : item.Name;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>Shops disagree on this suffix for the same card.</summary>
    [GeneratedRegex("""\s+DLSS\s?\d(\.\d)?\b""", RegexOptions.IgnoreCase)]
    private static partial Regex Marketing();

    [GeneratedRegex("""^(karta graficzna|procesor|pamięć( ram)?|dysk ssd( \(wewnętrzny\))?|płyta główna|zasilacz( komputera)?)\s+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CategoryWord();
}
