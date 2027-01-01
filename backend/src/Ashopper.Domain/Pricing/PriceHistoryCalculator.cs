namespace Ashopper.Domain.Pricing;

public sealed record RequirementQuantity(Guid RequirementId, int Quantity);

/// <summary>The lowest price of one offer on one day, for an offer that matches the requirement.</summary>
/// <param name="PriceDays">
/// If the offer has no reading on a day, this one is reused for up to this many days, so a missed collector run or a shop
/// that is read slowly doesn't punch a hole in the chart.
/// </param>
public sealed record OfferDayPrice(
    Guid RequirementId, Guid OfferId, Guid ShopId, DateOnly Day, decimal Price, bool InStock, int PriceDays = Offer.DefaultPriceDays);

/// <summary>Cheapest choice for one requirement on one day. Prices are null when nothing matched.</summary>
public sealed record RequirementDayPrice(Guid RequirementId, decimal? UnitPrice, decimal? LinePrice, Guid? OfferId, Guid? ShopId);

/// <param name="Total">Sum of the cheapest line prices that were found.</param>
/// <param name="Complete">True when every requirement had a price that day.</param>
public sealed record HistoryPoint(DateOnly Day, decimal Total, bool Complete, IReadOnlyList<RequirementDayPrice> Items);

public static class PriceHistoryCalculator
{
    /// <summary>
    /// For each day in [from, to]: the cheapest in-stock offer per requirement (after the user's shop
    /// discounts) times quantity, and the list total.
    /// </summary>
    public static IReadOnlyList<HistoryPoint> Calculate(
        IReadOnlyList<RequirementQuantity> requirements,
        IEnumerable<OfferDayPrice> prices,
        IReadOnlyDictionary<Guid, decimal> discountPercentByShop,
        DateOnly from,
        DateOnly to)
    {
        // requirement → offer → day → price. Out-of-stock readings are kept: they must override older
        // in-stock readings during carry-forward, not be skipped over.
        var byRequirement = prices
            .GroupBy(p => p.RequirementId)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(p => p.OfferId).Select(o => o.ToDictionary(p => p.Day)).ToList());

        var points = new List<HistoryPoint>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var items = new List<RequirementDayPrice>(requirements.Count);
            decimal total = 0;
            var complete = true;

            foreach (var req in requirements)
            {
                OfferDayPrice? best = null;
                decimal bestPrice = 0;

                if (byRequirement.TryGetValue(req.RequirementId, out var offers))
                {
                    foreach (var offerDays in offers)
                    {
                        if (FindReading(offerDays, day) is not { InStock: true } reading)
                            continue;
                        var effective = Discount.Apply(reading.Price, discountPercentByShop.GetValueOrDefault(reading.ShopId));
                        if (best is null || effective < bestPrice)
                        {
                            best = reading;
                            bestPrice = effective;
                        }
                    }
                }

                if (best is null)
                {
                    complete = false;
                    items.Add(new RequirementDayPrice(req.RequirementId, null, null, null, null));
                }
                else
                {
                    var line = bestPrice * req.Quantity;
                    total += line;
                    items.Add(new RequirementDayPrice(req.RequirementId, bestPrice, line, best.OfferId, best.ShopId));
                }
            }

            points.Add(new HistoryPoint(day, total, complete && requirements.Count > 0, items));
        }

        return points;
    }

    private static OfferDayPrice? FindReading(Dictionary<DateOnly, OfferDayPrice> days, DateOnly day)
    {
        var priceDays = days.Values.Max(r => r.PriceDays);
        for (var back = 0; back <= priceDays; back++)
        {
            if (days.TryGetValue(day.AddDays(-back), out var reading))
                return reading;
        }
        return null;
    }
}

public static class Discount
{
    public static decimal Apply(decimal price, decimal percent) =>
        percent <= 0 ? price : Math.Round(price * (1 - Math.Min(percent, 100) / 100m), 2, MidpointRounding.AwayFromZero);
}
