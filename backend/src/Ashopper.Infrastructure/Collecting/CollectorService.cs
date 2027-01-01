using Ashopper.Infrastructure.Persistence;
using Ashopper.Infrastructure.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ashopper.Infrastructure.Collecting;

/// <summary>
/// One full collection run: fans out source × market × category work items, then refreshes
/// requirement matches and records the run (which invalidates cached price responses).
/// </summary>
public sealed class CollectorService(
    AppDbContext db,
    IEnumerable<IPriceSource> sources,
    IWorkDispatcher dispatcher,
    MatchRebuilder matches,
    TimeProvider time,
    ILogger<CollectorService> logger)
{
    /// <summary>
    /// When the next run is due if these sources rest for <paramref name="interval"/> between runs; survives restarts.
    /// Counted from the end of the last run, so a shop that blocked us for that long during it is free again.
    /// </summary>
    public async Task<DateTimeOffset> NextDueAsync(CollectorOptions options, TimeSpan interval, CancellationToken ct)
    {
        var key = SourcesKey(Select(options));
        var last = await db.CollectorRuns.Where(r => r.Sources == key && r.FinishedAt != null).MaxAsync(r => r.FinishedAt, ct);
        return last is { } at ? at + interval : time.GetUtcNow();
    }

    private List<IPriceSource> Select(CollectorOptions options) => sources
        .Where(s => options.Sources.Count == 0 || options.Sources.Contains(s.Key, StringComparer.OrdinalIgnoreCase))
        .ToList();

    private static string SourcesKey(IEnumerable<IPriceSource> selected) => string.Join(",", selected.Select(s => s.Key));

    public async Task<CollectorRun> RunAsync(CollectorOptions options, CancellationToken ct)
    {
        var selected = Select(options);
        if (selected.Count == 0)
            throw new InvalidOperationException($"No price sources match '{string.Join(",", options.Sources)}'. Registered: {string.Join(",", sources.Select(s => s.Key))}.");

        var run = new CollectorRun { StartedAt = time.GetUtcNow(), Sources = SourcesKey(selected) };
        db.CollectorRuns.Add(run);
        await db.SaveChangesAsync(ct);

        var markets = await db.Markets.Select(m => m.Code).ToListAsync(ct);
        var categories = await db.Categories.Select(c => c.Slug).ToListAsync(ct);

        // Longest-unseen categories first: when a shop cuts a run short, the next run starts with what was missed.
        var lastSeen = (await (
                    from o in db.Offers
                    join p in db.Products on o.ProductId equals p.Id
                    join c in db.Categories on p.CategoryId equals c.Id
                    group o.LastSeenAt by new { o.SourceKey, c.Slug } into g
                    select new { g.Key.SourceKey, g.Key.Slug, At = g.Max() })
                .ToListAsync(ct))
            .ToDictionary(x => (x.SourceKey, x.Slug), x => x.At);

        // A source that stopped halfway through a category finishes it before anything else.
        var unfinished = new HashSet<(string, string)>();
        foreach (var source in selected)
            if (source is IResumableSource resumable && await resumable.GetUnfinishedCategoryAsync(ct) is { } slug)
                unfinished.Add((source.Key, slug));

        var work = selected
            .SelectMany(s => s.Markets.Intersect(markets).SelectMany(m => s.CategorySlugs.Intersect(categories)
                .Select(c => new CollectorWorkItem(s.Key, m, c, options.BackfillDays))))
            .OrderByDescending(w => unfinished.Contains((w.SourceKey, w.CategorySlug)))
            .ThenBy(w => lastSeen.GetValueOrDefault((w.SourceKey, w.CategorySlug), DateTimeOffset.MinValue))
            .ToList();

        // Sources run side by side (shops read politely spend most of the time waiting); one source's items stay in order.
        int done = 0, failed = 0, observations = 0;
        await Parallel.ForEachAsync(work.GroupBy(w => w.SourceKey), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (sourceWork, token) =>
            {
                foreach (var item in sourceWork)
                {
                    try
                    {
                        var result = await dispatcher.DispatchAsync(item, token);
                        Interlocked.Add(ref observations, result.Observations);
                        if (result.Failure is not null)
                            Interlocked.Increment(ref failed);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // One broken source/category must not stop the rest of the run.
                        Interlocked.Increment(ref failed);
                        logger.LogError(ex, "Work item failed: {Item}", item);
                    }
                    Interlocked.Increment(ref done);
                }
            });
        (run.WorkItems, run.FailedWorkItems, run.Observations) = (done, failed, observations);

        var matchCount = await matches.RebuildAllAsync(ct);
        logger.LogInformation("Rebuilt requirement matches: {Count}", matchCount);

        // The rebuilder clears the change tracker, so re-attach the run before updating it.
        db.CollectorRuns.Attach(run);
        run.FinishedAt = time.GetUtcNow();
        run.Succeeded = run.FailedWorkItems < run.WorkItems || run.WorkItems == 0 || run.Observations > 0;
        db.Entry(run).State = EntityState.Modified;
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Collector run {Id}: {Items} work items, {Failed} failed, {Obs} observations",
            run.Id, run.WorkItems, run.FailedWorkItems, run.Observations);
        return run;
    }
}
