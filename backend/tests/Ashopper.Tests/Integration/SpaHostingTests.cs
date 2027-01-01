using System.Net;
using Microsoft.AspNetCore.Hosting;

namespace Ashopper.Tests.Integration;

/// <summary>The all-in-one image: the API serves the UI from wwwroot.</summary>
[Collection(ApiCollection.Name)]
public sealed class SpaHostingTests(ApiFactory api) : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ashopper-spa");

    public void Dispose() => _root.Delete(recursive: true);

    private HttpClient Client()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "index.html"), "<html>the app</html>");
        Directory.CreateDirectory(Path.Combine(_root.FullName, "assets"));
        File.WriteAllText(Path.Combine(_root.FullName, "assets", "index-abc.js"), "1");
        return api.WithWebHostBuilder(b => b.UseWebRoot(_root.FullName)).CreateClient();
    }

    [Fact]
    public async Task Serves_the_ui_and_keeps_api_errors_as_errors()
    {
        var client = Client();

        foreach (var path in new[] { "/", "/lists/123" })
        {
            var page = await client.GetAsync(path);
            Assert.Equal("<html>the app</html>", await page.Content.ReadAsStringAsync());
            Assert.Equal("no-cache", page.Headers.CacheControl!.ToString());
            Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        }

        var asset = await client.GetAsync("/assets/index-abc.js");
        Assert.Contains("immutable", asset.Headers.CacheControl!.ToString());

        foreach (var path in new[] { "/api/nope", "/auth/nope", "/assets/old-hash.js" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/lists")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/markets")).StatusCode);
    }
}
