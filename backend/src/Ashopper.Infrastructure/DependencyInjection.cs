using System.Net;
using Ashopper.Infrastructure.Collecting;
using Ashopper.Infrastructure.Scraping;
using Ashopper.Infrastructure.Scraping.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Ashopper.Infrastructure.Persistence;
using Ashopper.Infrastructure.Queries;
using Ashopper.Infrastructure.Sources;
using Ashopper.Infrastructure.Sources.Fake;
using Ashopper.Infrastructure.Sources.Listings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ashopper.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Database, queries and matching. Used by both the API and the collector.</summary>
    public static IServiceCollection AddAshopperData(this IServiceCollection services, IConfiguration config)
    {
        // Resolved lazily, so tooling that only builds the host (OpenAPI generation) needs no database.
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(
            config.GetConnectionString("Sql") is { Length: > 0 } connectionString
                ? connectionString
                : throw new InvalidOperationException("Connection string 'Sql' is not configured (ConnectionStrings__Sql)."),
            sql =>
        {
            // Rides out a database that is starting or restarting.
            sql.EnableRetryOnFailure(maxRetryCount: 8, maxRetryDelay: TimeSpan.FromSeconds(15), errorCodesToAdd: null);
            sql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
        }));

        services.AddSingleton(TimeProvider.System);
        services.AddScoped<MatchRebuilder>();
        services.AddScoped<ListPricingQuery>();

        // Store adapters are pure (URL rules + parsing); the API uses them to validate and canonicalize tracked URLs.
        services.AddOptions<ScraperOptions>().BindConfiguration(ScraperOptions.Section);
        services.AddSingleton(new StoreRegistry(StoreRegistry.Default));
        // Also used by the API to save a reading the user sent from their own browser.
        services.AddScoped<ScrapeRecorder>();
        return services;
    }

    /// <summary>The polite scraper: fetches tracked product pages. Only the collector needs it.</summary>
    public static IServiceCollection AddAshopperScraper(this IServiceCollection services)
    {
        services.AddHttpClient<PoliteFetcher>(PoliteFetcher.HttpClientName, (sp, http) =>
            {
                http.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<ScraperOptions>>().Value.TimeoutSeconds);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 3,
                UseCookies = false, // stateless: no sessions, nothing that looks like a returning browser
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        // No resilience handler on purpose: retries would multiply requests to shops. Failed pages wait for a later run.
        services.TryAddSingleton<IHostStateStore, DbHostStateStore>();
        services.AddTransient<ScrapeService>();
        services.AddTransient<RepeatingScraper>();
        return services;
    }

    /// <summary>Price sources and the collection pipeline. Only the collector needs these.</summary>
    public static IServiceCollection AddAshopperCollector(this IServiceCollection services, IConfiguration config)
    {
        if (config.GetValue("Sources:Fake:Enabled", true))
            services.AddSingleton<IPriceSource, FakePriceSource>();

        // Category pages of shops. Needs AddAshopperScraper for the polite fetcher.
        services.AddOptions<ListingOptions>().BindConfiguration(ListingOptions.Section);
        if (config.GetValue($"{ListingOptions.Section}:Enabled", false))
        {
            services.TryAddSingleton<IListingProgressStore, DbListingProgressStore>();
            foreach (var store in ListingStore.All.Where(s => config.GetValue($"{ScraperOptions.Section}:Stores:{s.Key}:Enabled", true)))
                services.AddSingleton<IPriceSource>(sp => new ListingPriceSource(
                    store, sp.GetRequiredService<PoliteFetcher>(), sp.GetRequiredService<IOptions<ListingOptions>>(),
                    sp.GetRequiredService<IListingProgressStore>(), sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<ILogger<ListingPriceSource>>()));
        }
        // Real sources (Ceneo, Allegro, ...) register here, each behind its own "Sources:<Name>:Enabled" flag,
        // with AddHttpClient(...).AddStandardResilienceHandler() for retries and rate limiting.

        services.AddScoped<CatalogIngestor>();
        services.AddScoped<CollectorService>();
        services.AddSingleton<IWorkDispatcher, InProcessWorkDispatcher>();
        services.AddSingleton<RepeatingCollector>();
        return services;
    }

    /// <summary>Collector and scraper as background services of this process, when "Workers:Enabled" is set.</summary>
    public static IServiceCollection AddAshopperWorkers(this IServiceCollection services, IConfiguration config)
    {
        if (!config.GetValue($"{WorkerOptions.Section}:Enabled", false))
            return services;
        services.AddOptions<WorkerOptions>().BindConfiguration(WorkerOptions.Section);
        services.AddAshopperCollector(config).AddAshopperScraper();
        services.AddHostedService<CollectWorker>();
        services.AddHostedService<ScrapeWorker>();
        return services;
    }
}
