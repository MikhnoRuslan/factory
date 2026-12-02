using System.Net;
using Microsoft.AspNetCore.Hosting;

namespace Factory.Api.Tests;

/// <summary>The built UI served by the API itself (T-022).</summary>
public sealed class WebUiTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("factory-web-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WebUiTests()
    {
        File.WriteAllText(Path.Combine(_root, "index.html"), "<!doctype html><div id=\"root\"></div>");
        Directory.CreateDirectory(Path.Combine(_root, "assets"));
        File.WriteAllText(Path.Combine(_root, "assets", "index-abc123.js"), "console.log(1)");
        Directory.CreateDirectory(Path.Combine(_root, "api"));
        File.WriteAllText(Path.Combine(_root, "api", "index.html"), "stray");
        File.WriteAllText(Path.Combine(_root, "api", "stray.js"), "stray");
    }

    [Fact]
    public async Task The_ui_and_its_routes_get_index_html_the_api_and_missing_files_do_not()
    {
        await using var app = Host(_root);
        using var client = app.CreateClient();

        foreach (var path in new[] { "/", "/tasks/42", "/projects/acme/settings" })
        {
            using var page = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("id=\"root\"", await page.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.Equal("no-store", page.Headers.CacheControl?.ToString());
            Assert.Null(page.Headers.ETag);
        }

        foreach (var path in new[] { "/api/", "/api/stray.js" })
        {
            using var stray = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.NotEqual("stray", await stray.Content.ReadAsStringAsync(Ct));
        }

        using var script = await client.GetAsync(new Uri("/assets/index-abc123.js", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("immutable", script.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);

        using var missing = await client.GetAsync(new Uri("/assets/gone.js", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var api = await client.GetAsync(new Uri("/api/nothing-here", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, api.StatusCode);
        using var health = await client.GetAsync(new Uri("/health", UriKind.Relative), Ct);
        Assert.Equal("Healthy", await health.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Without_a_built_ui_nothing_but_the_api_is_served()
    {
        await using var app = Host(Path.Combine(_root, "missing"));
        using var client = app.CreateClient();

        using var page = await client.GetAsync(new Uri("/", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host(string webRoot) =>
        new FactoryAppFactory("Host=127.0.0.1;Port=1;Timeout=1").WithWebHostBuilder(b => b.UseSetting("Factory:WebRoot", webRoot));
}
