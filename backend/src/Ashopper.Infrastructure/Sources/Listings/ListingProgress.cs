using Ashopper.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ashopper.Infrastructure.Sources.Listings;

/// <summary>
/// For a shop that pushes back on a full daily sweep: read a few pages a day, far apart, and continue the next day where
/// the last one stopped.
/// </summary>
/// <param name="PagesPerDay">Category pages per day, over all categories and restarts.</param>
/// <param name="BetweenPages">Must stay below the five minutes PoliteFetcher is willing to wait for a slot.</param>
/// <param name="PriceDays">How long a price counts; should cover one pass over all categories.</param>
public sealed record ListingPace(int PagesPerDay, TimeSpan BetweenPages, int PriceDays);

/// <summary>Where a paced source stopped, and how much of its daily budget is used. One row per source.</summary>
public sealed class ListingProgress
{
    /// <summary>A bit less than a day, so a daily run that starts slightly earlier still gets its full budget.</summary>
    public static readonly TimeSpan BudgetWindow = TimeSpan.FromHours(20);

    public required string SourceKey { get; init; }
    /// <summary>The category being read; null between two categories.</summary>
    public string? CategorySlug { get; set; }
    public int NextPage { get; set; } = 1;
    public DateTimeOffset WindowStart { get; set; }
    public int PagesInWindow { get; set; }

    public int PagesUsed(DateTimeOffset now) => now - WindowStart < BudgetWindow ? PagesInWindow : 0;

    public void CountPage(DateTimeOffset now)
    {
        if (now - WindowStart >= BudgetWindow)
            (WindowStart, PagesInWindow) = (now, 0);
        PagesInWindow++;
    }
}

public interface IListingProgressStore
{
    Task<ListingProgress> GetAsync(string sourceKey, CancellationToken ct);
    Task SaveAsync(ListingProgress progress, CancellationToken ct);
}

public sealed class DbListingProgressStore(IServiceScopeFactory scopes) : IListingProgressStore
{
    public async Task<ListingProgress> GetAsync(string sourceKey, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ListingProgress.AsNoTracking().SingleOrDefaultAsync(p => p.SourceKey == sourceKey, ct)
            ?? new ListingProgress { SourceKey = sourceKey };
    }

    public async Task SaveAsync(ListingProgress progress, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var exists = await db.ListingProgress.AnyAsync(p => p.SourceKey == progress.SourceKey, ct);
        db.Entry(progress).State = exists ? EntityState.Modified : EntityState.Added;
        await db.SaveChangesAsync(ct);
    }
}
