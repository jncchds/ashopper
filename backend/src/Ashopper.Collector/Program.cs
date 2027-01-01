using System.Globalization;
using Ashopper.Infrastructure;
using Ashopper.Infrastructure.Collecting;
using Ashopper.Infrastructure.Persistence;
using Ashopper.Infrastructure.Scraping;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Run-once console app. On Azure it's a Container Apps Job: "migrate" once per deploy, "collect" on a cron.
//
//   collect [--source fake] [--source x-kom-listing] [--backfill-days 180] [--every-hours 24]
//                                         --every-hours keeps running and repeats; a restart doesn't repeat early
//   scrape [--watch] [--interval 60]      check tracked product pages that are due (the polite scraper)
//   migrate
var command = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "collect";
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args.Where(a => a != command).ToArray(),
    ContentRootPath = AppContext.BaseDirectory, // find appsettings*.json regardless of the working directory
});
builder.Services.AddAshopperData(builder.Configuration);
builder.Services.AddAshopperCollector(builder.Configuration);
builder.Services.AddAshopperScraper();
using var host = builder.Build();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

switch (command)
{
    case "migrate":
        await DatabaseMigrator.MigrateAndSeedAsync(host.Services, cts.Token);
        Console.WriteLine("Database migrated and reference data seeded.");
        return 0;

    case "collect":
        var options = new CollectorOptions
        {
            Sources = ReadAll(args, "--source"),
            BackfillDays = int.TryParse(ReadAll(args, "--backfill-days").LastOrDefault(), out var days) ? days : 0,
        };
        if (!double.TryParse(ReadAll(args, "--every-hours").LastOrDefault(), CultureInfo.InvariantCulture, out var everyHours))
        {
            await using var scope = host.Services.CreateAsyncScope();
            var run = await scope.ServiceProvider.GetRequiredService<CollectorService>().RunAsync(options, cts.Token);
            return run.Succeeded ? 0 : 1;
        }

        var every = TimeSpan.FromHours(Math.Max(everyHours, 1));
        try
        {
            while (true)
            {
                await using (var scope = host.Services.CreateAsyncScope())
                {
                    var collector = scope.ServiceProvider.GetRequiredService<CollectorService>();
                    var wait = await collector.NextDueAsync(options, every, cts.Token) - DateTimeOffset.UtcNow;
                    if (wait > TimeSpan.Zero)
                    {
                        Console.WriteLine($"Next collection in {wait:d\\.hh\\:mm\\:ss}.");
                        await Task.Delay(wait, cts.Token);
                    }
                }
                try
                {
                    await using var scope = host.Services.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<CollectorService>().RunAsync(options, cts.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Console.Error.WriteLine($"Collection failed: {ex.Message}");
                    await Task.Delay(TimeSpan.FromMinutes(30), cts.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return 0;
        }

    case "scrape":
        // --watch keeps looking for due pages, so locally a newly added link gets its first price within a minute.
        // Without it: one pass, which suits a cron job.
        var watch = args.Contains("--watch");
        var interval = TimeSpan.FromSeconds(int.TryParse(ReadAll(args, "--interval").LastOrDefault(), out var seconds) ? Math.Max(seconds, 10) : 60);
        var scraper = host.Services.GetRequiredService<ScrapeService>();
        do
        {
            try
            {
                await scraper.RunAsync(cts.Token);
            }
            catch (Exception ex) when (watch && ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"Scrape pass failed: {ex.Message}");
            }
            if (!watch)
                break;
            try
            {
                await Task.Delay(interval, cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        while (!cts.IsCancellationRequested);
        return 0;

    default:
        Console.Error.WriteLine($"Unknown command '{command}'. Use 'collect', 'scrape' or 'migrate'.");
        return 2;
}

static List<string> ReadAll(string[] args, string name) =>
    args.Select((a, i) => (a, i)).Where(x => x.a == name && x.i + 1 < args.Length).Select(x => args[x.i + 1]).ToList();
