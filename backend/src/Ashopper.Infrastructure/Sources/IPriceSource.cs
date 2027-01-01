namespace Ashopper.Infrastructure.Sources;

/// <summary>
/// A plugin that knows where to get products and prices for some markets: an aggregator API,
/// a shop feed, a fake generator... Each source maps its own categories and spec names to the
/// canonical category slugs and attribute keys, so the rest of the app never sees source formats.
/// </summary>
public interface IPriceSource
{
    /// <summary>Short stable key stored with offers, e.g. "fake", "ceneo".</summary>
    string Key { get; }

    /// <summary>Market codes this source covers, e.g. {"PL"}.</summary>
    IReadOnlySet<string> Markets { get; }

    /// <summary>Canonical category slugs this source can discover products for.</summary>
    IReadOnlySet<string> CategorySlugs { get; }

    /// <summary>
    /// Current products with their offers in one market and category. May end with a
    /// <see cref="DiscoveryIncompleteException"/>: what was yielded before it is still used.
    /// </summary>
    IAsyncEnumerable<SourceProduct> DiscoverAsync(string marketCode, string categorySlug, CancellationToken ct);
}

/// <summary>Optional: a source that spreads one pass over several runs.</summary>
public interface IResumableSource
{
    /// <summary>The category it stopped in, which the next run should start with; null when there is none.</summary>
    Task<string?> GetUnfinishedCategoryAsync(CancellationToken ct);
}

/// <summary>Optional: a source that can also return past prices (used to backfill new offers).</summary>
public interface IHistoricalPriceSource
{
    IEnumerable<SourcePricePoint> GetHistory(string offerExternalId, DateOnly from, DateOnly to);
}

/// <summary>The source couldn't list everything. Products already yielded are good, but missing ones aren't gone.</summary>
/// <param name="message">What is missing and why.</param>
/// <param name="isFailure">False when it is expected, e.g. a configured page limit.</param>
public sealed class DiscoveryIncompleteException(string message, bool isFailure = true) : Exception(message)
{
    public bool IsFailure { get; } = isFailure;
}

/// <param name="ExternalId">The product's id in the source.</param>
/// <param name="Attributes">Already mapped to canonical keys and invariant-culture values.</param>
public sealed record SourceProduct(
    string ExternalId,
    string Brand,
    string Model,
    string Name,
    string? Ean,
    string? Mpn,
    IReadOnlyDictionary<string, string> Attributes,
    IReadOnlyList<SourceOffer> Offers);

/// <param name="ShopDomain">Host name used to identify the shop across sources.</param>
/// <param name="Seller">The marketplace seller, when the shop itself isn't the seller.</param>
/// <param name="PriceDays">See <see cref="Ashopper.Domain.Pricing.Offer.PriceDays"/>.</param>
public sealed record SourceOffer(
    string ExternalId,
    string ShopName,
    string ShopDomain,
    string Url,
    decimal Price,
    string Currency,
    bool InStock,
    string? Seller = null,
    int PriceDays = Ashopper.Domain.Pricing.Offer.DefaultPriceDays);

public sealed record SourcePricePoint(DateTimeOffset ObservedAt, decimal Price, string Currency, bool InStock);
