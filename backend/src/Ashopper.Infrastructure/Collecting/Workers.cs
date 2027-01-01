using Ashopper.Infrastructure.Scraping;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Ashopper.Infrastructure.Collecting;

/// <summary>Bound from "Workers": price collection inside the API process, for the all-in-one image.</summary>
public sealed class WorkerOptions
{
    public const string Section = "Workers";

    public bool Enabled { get; set; }
    /// <summary>Rest between two collector runs.</summary>
    public double CollectEveryHours { get; set; } = 24;
    /// <summary>How often to look for tracked links that are due.</summary>
    public int ScrapeIntervalSeconds { get; set; } = 60;
    /// <summary>See <see cref="CollectorOptions.BackfillDays"/>.</summary>
    public int BackfillDays { get; set; }
}

/// <summary>Collects prices over and over. Used by the API's worker and by the collector's --every-hours.</summary>
public sealed class RepeatingCollector(IServiceScopeFactory scopes, TimeProvider time, ILogger<RepeatingCollector> logger)
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(30);

    public async Task RunAsync(CollectorOptions options, TimeSpan every, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                TimeSpan wait;
                await using (var scope = scopes.CreateAsyncScope())
                    wait = await scope.ServiceProvider.GetRequiredService<CollectorService>().NextDueAsync(options, every, ct) - time.GetUtcNow();
                if (wait > TimeSpan.Zero)
                {
                    logger.LogInformation("Next collection in {Wait}", TimeSpan.FromSeconds(Math.Ceiling(wait.TotalSeconds)));
                    await Task.Delay(wait, time, ct);
                }
                await using (var scope = scopes.CreateAsyncScope())
                    await scope.ServiceProvider.GetRequiredService<CollectorService>().RunAsync(options, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Collection failed; trying again in {Delay}", RetryDelay);
                await Task.Delay(RetryDelay, time, ct);
            }
        }
    }
}

/// <summary>Checks due tracked links over and over. Used by the API's worker and by the collector's scrape --watch.</summary>
public sealed class RepeatingScraper(ScrapeService scraper, TimeProvider time, ILogger<RepeatingScraper> logger)
{
    public async Task RunAsync(TimeSpan interval, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await scraper.RunAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Scrape pass failed");
            }
            await Task.Delay(interval, time, ct);
        }
    }
}

internal sealed class CollectWorker(RepeatingCollector collector, IOptions<WorkerOptions> options) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct) => collector.RunAsync(
        new CollectorOptions { BackfillDays = options.Value.BackfillDays }, TimeSpan.FromHours(Math.Max(options.Value.CollectEveryHours, 1)), ct);
}

internal sealed class ScrapeWorker(RepeatingScraper scraper, IOptions<WorkerOptions> options) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct) =>
        scraper.RunAsync(TimeSpan.FromSeconds(Math.Max(options.Value.ScrapeIntervalSeconds, 10)), ct);
}
