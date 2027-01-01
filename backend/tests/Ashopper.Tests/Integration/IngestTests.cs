using System.Net.Http.Json;
using Ashopper.Api.Endpoints;
using Ashopper.Infrastructure.Collecting;
using Ashopper.Infrastructure.Persistence;
using Ashopper.Infrastructure.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ashopper.Tests.Integration;

/// <summary>Merging shop listings into the catalog, on a category the fake source doesn't fill with these brands.</summary>
[Collection(ApiCollection.Name)]
public class IngestTests(ApiFactory api)
{
    private sealed class StubSource(string key, IEnumerable<SourceProduct> products, Exception? end = null) : IPriceSource
    {
        public string Key => key;
        public IReadOnlySet<string> Markets { get; } = new HashSet<string> { "PL" };
        public IReadOnlySet<string> CategorySlugs { get; } = new HashSet<string> { "pc-ram", "pc-ssd" };
        public async IAsyncEnumerable<SourceProduct> DiscoverAsync(string market, string category, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var p in products)
                yield return p;
            if (end is not null)
                throw end;
        }
    }

    private static SourceProduct Product(string id, string brand, string model, string? mpn, decimal price, string? seller = null) => new(
        id, brand, model, $"{brand} {model}", null, mpn, new Dictionary<string, string> { ["capacity_gb"] = "32" },
        [new SourceOffer(id, "Test shop", "ingest.test", $"https://ingest.test/{id}", price, "PLN", true, seller)]);

    private async Task<WorkItemResult> Ingest(IPriceSource source, string category = "pc-ram")
    {
        await using var scope = api.Services.CreateAsyncScope();
        var ingestor = new CatalogIngestor(scope.ServiceProvider.GetRequiredService<AppDbContext>(), [source], api.Time, NullLogger<CatalogIngestor>.Instance);
        return await ingestor.IngestAsync(new CollectorWorkItem(source.Key, "PL", category, 0), CancellationToken.None);
    }

    private async Task<T> Query<T>(Func<AppDbContext, Task<T>> query)
    {
        await using var scope = api.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    [Fact]
    public async Task Same_part_number_merges_across_shops_but_same_name_with_another_one_does_not()
    {
        await Ingest(new StubSource("ingest-a", [Product("a1", "Mergo", "Beast 32GB", "MX-100/32", 400), Product("a2", "Mergo", "Beast 32GB", "MX-200/32", 500)]));
        await Ingest(new StubSource("ingest-b", [Product("b1", "Mergo Fury", "Beast, 32 GB", "mx-100-32", 390, "Some seller")]));

        var products = await Query(db => db.Products.Where(p => p.Brand.StartsWith("Mergo")).ToListAsync());
        Assert.Equal(["MX-100/32", "MX-200/32"], products.Select(p => p.Mpn).Order());
        var offer = await Query(db => db.Offers.SingleAsync(o => o.SourceKey == "ingest-b"));
        Assert.Equal(products.Single(p => p.Mpn == "MX-100/32").Id, offer.ProductId);
        Assert.Equal("Some seller", offer.Seller);
    }

    [Fact]
    public async Task Incomplete_discovery_saves_prices_but_marks_nothing_as_gone()
    {
        SourceProduct one = Product("c1", "Partia", "One", "PA-0001", 100), two = Product("c2", "Partia", "Two", "PA-0002", 200);
        await Ingest(new StubSource("ingest-c", [one, two]));

        var result = await Ingest(new StubSource("ingest-c", [one], new DiscoveryIncompleteException("blocked")));
        Assert.Equal("blocked", result.Failure);
        Assert.Equal(1, result.Observations);
        Assert.Equal(2, await Query(db => db.Offers.CountAsync(o => o.SourceKey == "ingest-c" && o.IsActive)));

        await Ingest(new StubSource("ingest-c", [one]));
        Assert.Equal(1, await Query(db => db.Offers.CountAsync(o => o.SourceKey == "ingest-c" && o.IsActive)));
    }

    private sealed class RecordingDispatcher : IWorkDispatcher
    {
        public List<string> Categories { get; } = [];
        public Task<WorkItemResult> DispatchAsync(CollectorWorkItem item, CancellationToken ct)
        {
            Categories.Add(item.CategorySlug);
            return Task.FromResult(new WorkItemResult(0, 0, 0));
        }
    }

    [Fact]
    public async Task Next_run_starts_with_the_category_missed_last_time_and_is_due_after_the_last_one_ended()
    {
        // pc-ram was read, pc-ssd wasn't (say, the shop blocked us in between).
        var source = new StubSource("ingest-e", [Product("e1", "Kolejny", "Item", "KO-0001", 100)]);
        await Ingest(source, "pc-ram");

        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var dispatcher = new RecordingDispatcher();
        var collector = new CollectorService(db, [source], dispatcher, scope.ServiceProvider.GetRequiredService<MatchRebuilder>(), api.Time, NullLogger<CollectorService>.Instance);

        Assert.True(await collector.NextDueAsync(new CollectorOptions(), TimeSpan.FromHours(24), CancellationToken.None) <= api.Time.GetUtcNow());
        var run = await collector.RunAsync(new CollectorOptions(), CancellationToken.None);
        Assert.Equal(["pc-ssd", "pc-ram"], dispatcher.Categories);

        var due = await collector.NextDueAsync(new CollectorOptions(), TimeSpan.FromHours(24), CancellationToken.None);
        Assert.Equal(run.FinishedAt!.Value.AddHours(24), due, TimeSpan.FromMilliseconds(1));
    }

    private sealed class HalfReadSource : IPriceSource, IResumableSource
    {
        public string Key => "ingest-f";
        public IReadOnlySet<string> Markets { get; } = new HashSet<string> { "PL" };
        public IReadOnlySet<string> CategorySlugs { get; } = new HashSet<string> { "pc-ram", "pc-ssd" };
        public IAsyncEnumerable<SourceProduct> DiscoverAsync(string market, string category, CancellationToken ct) => AsyncEnumerable.Empty<SourceProduct>();
        public Task<string?> GetUnfinishedCategoryAsync(CancellationToken ct) => Task.FromResult<string?>("pc-ram");
    }

    [Fact]
    public async Task Half_read_category_goes_before_the_ones_not_seen_for_longer()
    {
        await Ingest(new StubSource("ingest-f", [Product("f1", "Polowa", "Item", "PO-0001", 100)]), "pc-ram");

        await using var scope = api.Services.CreateAsyncScope();
        var dispatcher = new RecordingDispatcher();
        var collector = new CollectorService(scope.ServiceProvider.GetRequiredService<AppDbContext>(), [new HalfReadSource()], dispatcher,
            scope.ServiceProvider.GetRequiredService<MatchRebuilder>(), api.Time, NullLogger<CollectorService>.Instance);
        await collector.RunAsync(new CollectorOptions(), CancellationToken.None);

        Assert.Equal(["pc-ram", "pc-ssd"], dispatcher.Categories);
    }

    [Fact]
    public async Task Price_from_a_slowly_read_shop_counts_for_longer()
    {
        SourceProduct slow = Product("g1", "Wolny", "Slow", "WO-0001", 100), normal = Product("g2", "Wolny", "Normal", "WO-0002", 90);
        slow = slow with { Offers = [slow.Offers[0] with { PriceDays = 21 }] };
        await Ingest(new StubSource("ingest-g", [slow, normal]));
        // Both were read ten days ago.
        await Query(db => db.Database.ExecuteSqlAsync($"""
            UPDATE "DailyPrices" SET "Day" = "Day" - 10 WHERE "OfferId" IN (SELECT "Id" FROM "Offers" WHERE "SourceKey" = 'ingest-g')
            """));

        var products = await Query(db => db.Products.Where(p => p.Brand == "Wolny").OrderByDescending(p => p.Model).ToListAsync());
        var (client, _) = await api.SignUpAsync();
        var created = await client.PostAsJsonAsync("/api/lists", new CreateListRequest("Slow shop", "PL", null), AshopperJson.Options);
        var list = (await created.Content.ReadFromJsonAsync<ListDto>(AshopperJson.Options))!;
        foreach (var p in products)
            (await client.PostAsJsonAsync($"/api/lists/{list.Id}/requirements",
                new RequirementRequest(p.Model, p.CategoryId, 1, [], p.Id), AshopperJson.Options)).EnsureSuccessStatusCode();

        // In the list: only the slow shop's price still counts.
        var today = DateOnly.FromDateTime(api.Time.GetUtcNow().UtcDateTime);
        var history = (await client.GetFromJsonAsync<HistoryDto>(
            $"/api/lists/{list.Id}/history?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}", AshopperJson.Options))!;
        Assert.Equal((100m, false), (history.Points.Single().Total, history.Points.Single().Complete));

        // And in the product search.
        var shop = await Query(db => db.Shops.SingleAsync(s => s.Domain == "ingest.test"));
        var response = await client.PostAsJsonAsync("/api/products/search",
            new ProductSearchRequest(products[0].CategoryId, "PL", null, [shop.Id], 200), AshopperJson.Options);
        var found = (await response.Content.ReadFromJsonAsync<ProductSearchResult>(AshopperJson.Options))!.Items;
        Assert.Equal([100m, null], products.Select(p => found.Single(i => i.Id == p.Id).LowestPrice));
    }

    [Fact]
    public async Task Product_listed_in_a_second_category_keeps_its_offer()
    {
        var p = Product("d1", "Dwukat", "Item", "DW-0001", 100);
        await Ingest(new StubSource("ingest-d", [p]));
        await Ingest(new StubSource("ingest-d", [p]), "pc-ssd");

        Assert.Equal(1, await Query(db => db.Offers.CountAsync(o => o.SourceKey == "ingest-d")));
        Assert.Equal(1, await Query(db => db.Products.CountAsync(x => x.Brand == "Dwukat")));
    }
}
