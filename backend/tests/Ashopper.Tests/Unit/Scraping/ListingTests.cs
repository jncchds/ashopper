using System.Net;
using Ashopper.Infrastructure.Scraping;
using Ashopper.Infrastructure.Sources;
using Ashopper.Infrastructure.Sources.Listings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ashopper.Tests.Unit.Scraping;

public class ListingTests
{
    private static ListingPage Parse(ListingStore store, string fixture, string category) =>
        store.Parse(StructuredDataTests.Fixture(fixture), category);

    private static ListingItem Item(string name, string brand = "", params (string, string)[] features) =>
        new("1", brand, name, "https://shop.example/1", 1, true, null, null, null, null, features.ToDictionary(f => f.Item1, f => f.Item2));

    [Fact]
    public void Reads_x_kom_and_skips_recommended_and_laptop_products()
    {
        var page = Parse(new XKomListing(), "listing-x-kom-ram.html", "pc-ram");

        Assert.Equal(22, page.PageCount);
        Assert.Equal(3, page.Items.Count); // the "recommended" one has no specs
        Assert.All(page.Items, i => Assert.True(i.InStock && i.Price > 0 && i.Mpn is not null && i.Url.StartsWith("https://www.x-kom.pl/p/")));

        var desktop = page.Items.Select(i => ListingSpecs.Read("pc-ram", i)).Where(a => a is not null).ToList();
        Assert.Equal(2, desktop.Count);
        Assert.All(desktop, a =>
        {
            Assert.Equal("DDR5", a!["memory_type"]);
            Assert.True(int.Parse(a["capacity_gb"]) >= 8);
            Assert.Contains("cas_latency", a.Keys);
        });
    }

    [Fact]
    public void Reads_morele_with_specs_from_the_cards()
    {
        var page = Parse(new MoreleListing(), "listing-morele-gpu.html", "pc-gpu");

        Assert.Equal(17, page.PageCount);
        Assert.Equal(3, page.Items.Count);
        var first = page.Items[0];
        Assert.Equal(("600077015", 3799m, "Gigabyte", "GV-R907GREGAMING OC-12GD", null), (first.Id, first.Price, first.Brand, first.Mpn, first.Seller));
        Assert.Equal("Radeon RX 9070 GRE Gaming OC 12GB GDDR6", ListingPriceSource.ModelName(first));
        Assert.Equal(MoreleListing.UnnamedSeller, page.Items[2].Seller);

        var specs = ListingSpecs.Read("pc-gpu", page.Items[2])!;
        Assert.Equal(("NVIDIA", "RTX 5070", "12", "282"), (specs["gpu_vendor"], specs["gpu_model"], specs["vram_gb"], specs["length_mm"]));
    }

    [Fact]
    public void Reads_mediamarkt_with_ean_and_seller_and_drops_ups_units()
    {
        var page = Parse(new MediaMarktListing(), "listing-mediamarkt-psu.html", "pc-psu");

        Assert.Equal((46, 30), (page.PageCount, page.LastPage));
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, i => Assert.True(i.Ean is { Length: >= 12 } && i.InStock && i.Price > 0));
        Assert.Contains(page.Items, i => i.Seller is not null);

        var specs = Assert.Single(page.Items.Select(i => ListingSpecs.Read("pc-psu", i)), a => a is not null)!;
        Assert.Equal(("750", "80+ Bronze", "3.1"), (specs["wattage"], specs["efficiency"], specs["atx_version"]));
        Assert.DoesNotContain("modular", specs.Keys); // the page doesn't say
    }

    [Theory]
    [InlineData("GeForce RTX 5070 Ti", "RTX 5070 Ti")]
    [InlineData("Radeon™ RX 9070 XT", "RX 9070 XT")]
    [InlineData("90-GA6TZZ-00UANZ RX9070GRE CL 12G", "RX 9070 GRE")]
    [InlineData("GeForce RTX 4070 Ti SUPER 16GB", "RTX 4070 Ti SUPER")]
    [InlineData("Intel Arc B580 12GB", "Arc B580")]
    [InlineData("RTX PRO 6000 Blackwell", null)]
    public void Normalizes_gpu_models(string text, string? expected) => Assert.Equal(expected, ListingSpecs.GpuModel(text));

    [Theory]
    [InlineData("Procesor AMD Ryzen77800X3D Wielokolorowy", "AM5")]
    [InlineData("Procesor AMD Ryzen95950X", "AM4")]
    [InlineData("Procesor AMD Ryzen 5 5600", "AM4")]
    [InlineData("Procesor Intel Core i5-12400F", "LGA1700")]
    [InlineData("Procesor Intel Core Ultra 7 265K", "LGA1851")]
    [InlineData("Procesor Intel Core i9-10900K", null)]
    [InlineData("Procesor AMD Ryzen Threadripper 7960X", null)]
    public void Derives_cpu_socket_from_the_model(string name, string? socket) =>
        Assert.Equal(socket, ListingSpecs.Read("pc-cpu", Item(name))!.GetValueOrDefault("socket"));

    [Theory]
    [InlineData("32GB (2x16GB) 6000MHz CL30 DDR5", "32")]
    [InlineData("DDR5 2x16GB 6000MHz", "32")]
    public void Reads_ram_kits_from_titles(string name, string capacity)
    {
        var a = ListingSpecs.Read("pc-ram", Item(name))!;
        Assert.Equal((capacity, "2", "6000"), (a["capacity_gb"], a["modules"], a["speed_mts"]));
    }

    [Theory]
    [InlineData("Dysk SSD Kingston 1TB M.2 2280 PCI-E x4 Gen4 NVMe", "1000", "PCIe 4.0", "M.2 2280")]
    [InlineData("Dysk SSD WD 2TB M.2 2230 PCIe Gen 4.0 NVMe", "2000", "PCIe 4.0", null)]
    [InlineData("Dysk SSD GOODRAM 512GB SATA III 2,5", "512", "SATA", "2.5\"")]
    public void Reads_ssd_titles(string name, string capacity, string link, string? format)
    {
        var a = ListingSpecs.Read("pc-ssd", Item(name))!;
        Assert.Equal((capacity, link, format), (a["capacity_gb"], a["interface"], a.GetValueOrDefault("form_factor")));
    }

    [Fact]
    public void Pages_follow_each_shops_url_scheme()
    {
        Assert.Equal("https://www.x-kom.pl/g-5/c/345-karty-graficzne.html?page=2", new XKomListing().PageUrl("pc-gpu", 2).ToString());
        Assert.Equal("https://www.morele.net/kategoria/karty-graficzne-12/,,,,,,,,0,,,,/2/", new MoreleListing().PageUrl("pc-gpu", 2).ToString());
        Assert.Equal("https://mediamarkt.pl/pl/category/karty-graficzne-26505.html", new MediaMarktListing().PageUrl("pc-gpu", 1).ToString());
    }

    // --- paging ---

    private sealed class Shop(Func<Uri, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<string> Pages { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/robots.txt")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(""), RequestMessage = request });
            Pages.Add(url.PathAndQuery);
            var (status, body) = answer(url);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body), RequestMessage = request });
        }
    }

    private static async Task<(List<SourceProduct> Products, DiscoveryIncompleteException? Incomplete)> Sweep(Shop shop, int maxPages = 3)
    {
        var fetcher = new PoliteFetcher(new HttpClient(shop), new InMemoryHostStateStore(TimeProvider.System),
            Options.Create(new ScraperOptions { MinDelaySeconds = 0, JitterSeconds = 0 }), TimeProvider.System, NullLogger<PoliteFetcher>.Instance);
        var source = new ListingPriceSource(new MoreleListing(), fetcher, Options.Create(new ListingOptions { MaxPagesPerCategory = maxPages }),
            new MemoryProgress(), TimeProvider.System, NullLogger<ListingPriceSource>.Instance);
        var products = new List<SourceProduct>();
        try
        {
            await foreach (var p in source.DiscoverAsync("PL", "pc-gpu", CancellationToken.None))
                products.Add(p);
            return (products, null);
        }
        catch (DiscoveryIncompleteException ex)
        {
            return (products, ex);
        }
    }

    private sealed class MemoryProgress : IListingProgressStore
    {
        public ListingProgress Saved { get; private set; } = new() { SourceKey = "slow-listing" };
        public Task<ListingProgress> GetAsync(string sourceKey, CancellationToken ct) => Task.FromResult(Copy(Saved));
        public Task SaveAsync(ListingProgress p, CancellationToken ct)
        {
            Saved = Copy(p);
            return Task.CompletedTask;
        }
        private static ListingProgress Copy(ListingProgress p) => new()
        {
            SourceKey = p.SourceKey, CategorySlug = p.CategorySlug, NextPage = p.NextPage, WindowStart = p.WindowStart, PagesInWindow = p.PagesInWindow,
        };
    }

    /// <summary>A shop with five pages per category that may be read two pages a day.</summary>
    private sealed class SlowStore : ListingStore
    {
        public override string Key => "slow";
        public override string Name => "Slow";
        public override string Domain => "slow.test";
        public override ListingPace? Pace { get; } = new(2, TimeSpan.Zero, 21);
        public override IReadOnlyDictionary<string, string> Categories { get; } = new Dictionary<string, string> { ["pc-cpu"] = "cpu", ["pc-gpu"] = "gpu" };
        public override Uri PageUrl(string categorySlug, int page) => new($"https://slow.test/{categorySlug}/{page}");
        public override ListingPage Parse(string html, string categorySlug) => new(html == "" ? [] : [Item(html + " RTX 5070") with { Id = html }], 5);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Paced_shop_is_read_a_few_pages_a_day_and_continues_where_it_stopped()
    {
        var blocked = false;
        var read = new List<string>();
        var shop = new Shop(u => blocked ? (HttpStatusCode.TooManyRequests, "") : (HttpStatusCode.OK, u.AbsolutePath));
        var clock = new Clock();
        var progress = new MemoryProgress();
        var fetcher = new PoliteFetcher(new HttpClient(shop), new InMemoryHostStateStore(clock),
            Options.Create(new ScraperOptions { MinDelaySeconds = 0, JitterSeconds = 0, RateLimitBackoffHours = 1 }), clock, NullLogger<PoliteFetcher>.Instance);

        // A new source every time: nothing may depend on what the process remembers.
        async Task<DiscoveryIncompleteException?> Run(string category)
        {
            shop.Pages.Clear();
            var source = new ListingPriceSource(new SlowStore(), fetcher, Options.Create(new ListingOptions()), progress, clock, NullLogger<ListingPriceSource>.Instance);
            try
            {
                await foreach (var p in source.DiscoverAsync("PL", category, CancellationToken.None))
                {
                    Assert.Equal(21, p.Offers.Single().PriceDays);
                    read.Add(p.ExternalId);
                }
                return null;
            }
            catch (DiscoveryIncompleteException ex)
            {
                return ex;
            }
        }

        Assert.False((await Run("pc-cpu"))!.IsFailure);
        Assert.Equal(["/pc-cpu/1", "/pc-cpu/2"], shop.Pages);
        Assert.Equal(("pc-cpu", 3), (progress.Saved.CategorySlug!, progress.Saved.NextPage));

        // Same day, e.g. after a restart: nothing is sent and the place is kept.
        await Run("pc-cpu");
        await Run("pc-gpu");
        Assert.Empty(shop.Pages);
        Assert.Equal("pc-cpu", progress.Saved.CategorySlug);

        // A block keeps the place too.
        clock.Now += TimeSpan.FromHours(24);
        blocked = true;
        Assert.True((await Run("pc-cpu"))!.IsFailure);
        Assert.Equal(3, progress.Saved.NextPage);

        clock.Now += TimeSpan.FromHours(24);
        blocked = false;
        await Run("pc-cpu");
        Assert.Equal(["/pc-cpu/3", "/pc-cpu/4"], shop.Pages);

        // The pass ends, and the rest of the day's pages go to the next category. The early pages aren't reported as gone.
        clock.Now += TimeSpan.FromHours(24);
        Assert.False((await Run("pc-cpu"))!.IsFailure);
        Assert.Equal(["/pc-cpu/5"], shop.Pages);
        Assert.Null(progress.Saved.CategorySlug);
        await Run("pc-gpu");
        Assert.Equal(["/pc-gpu/1"], shop.Pages);
        Assert.Equal(("pc-gpu", 2), (progress.Saved.CategorySlug!, progress.Saved.NextPage));
        Assert.Equal(["/pc-cpu/1", "/pc-cpu/2", "/pc-cpu/3", "/pc-cpu/4", "/pc-cpu/5", "/pc-gpu/1"], read);
    }

    private static readonly string MorelePage = StructuredDataTests.Fixture("listing-morele-gpu.html");

    [Fact]
    public async Task Sweep_stops_at_the_page_limit()
    {
        // Every page lists other products.
        var shop = new Shop(u => (HttpStatusCode.OK, MorelePage.Replace("14691409", "9" + Math.Abs(u.AbsolutePath.GetHashCode()))));
        var (products, incomplete) = await Sweep(shop);

        Assert.Equal(3, shop.Pages.Count);
        Assert.Equal(2 + 3, products.Count); // two are on every page, listed once
        Assert.False(incomplete!.IsFailure);
    }

    [Fact]
    public async Task Sweep_stops_when_the_shop_repeats_a_page()
    {
        var shop = new Shop(_ => (HttpStatusCode.OK, MorelePage));
        var (products, incomplete) = await Sweep(shop, maxPages: 17);

        Assert.Equal(2, shop.Pages.Count);
        Assert.Equal(3, products.Count);
        Assert.False(incomplete!.IsFailure);
    }

    [Fact]
    public async Task Blocked_halfway_keeps_what_was_read_and_sends_nothing_more()
    {
        var shop = new Shop(u => u.AbsolutePath.EndsWith("/2/") ? (HttpStatusCode.TooManyRequests, "") : (HttpStatusCode.OK, MorelePage));
        var (products, incomplete) = await Sweep(shop, maxPages: 17);

        Assert.Equal(2, shop.Pages.Count);
        Assert.Equal(3, products.Count);
        Assert.True(incomplete!.IsFailure);
    }

    [Fact]
    public async Task Changed_layout_is_reported_not_taken_for_an_empty_category()
    {
        var (products, incomplete) = await Sweep(new Shop(_ => (HttpStatusCode.OK, "<html>new design</html>")));

        Assert.Empty(products);
        Assert.True(incomplete!.IsFailure);
    }
}
