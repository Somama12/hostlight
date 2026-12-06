using System.Net;

namespace Hostlight.IntegrationTests;

public sealed class WebUiTests(Databases db) : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("hostlight-web").FullName;
    private HostlightApp? _app;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "assets"));
        await File.WriteAllTextAsync(Path.Combine(_root, "index.html"), "<!doctype html><title>Hostlight</title>", Ct);
        await File.WriteAllTextAsync(Path.Combine(_root, "assets", "app-abc123.js"), "console.log(1)", Ct);
        _app = new HostlightApp(db, "hostlight_web", webRoot: _root);
    }

    public async ValueTask DisposeAsync()
    {
        await _app!.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/hosts")]
    [InlineData("/hosts/0b1f0000-0000-0000-0000-000000000000?range=6h")]
    public async Task Client_routes_return_the_app_without_caching(string path)
    {
        using var client = _app!.CreateClient();
        using var resp = await client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/html", resp.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<title>Hostlight</title>", await resp.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.True(resp.Headers.CacheControl?.NoCache);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/api/v1/hosts")]
    [InlineData("/healthz")]
    public async Task Responses_carry_security_headers(string path)
    {
        using var client = _app!.CreateClient();
        using var resp = await client.GetAsync(path, Ct);
        var csp = string.Join(";", resp.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval", csp, StringComparison.Ordinal);
        Assert.Equal("nosniff", resp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", resp.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("same-origin", resp.Headers.GetValues("Referrer-Policy").Single());
    }

    [Fact]
    public async Task Hashed_assets_are_cached_immutably()
    {
        using var client = _app!.CreateClient();
        using var resp = await client.GetAsync("/assets/app-abc123.js", Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("immutable", resp.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/v1/does-not-exist")]
    [InlineData("/assets/missing.js")]
    public async Task Unknown_api_paths_and_files_are_404_not_the_app(string path)
    {
        using var client = _app!.CreateClient();
        using var resp = await client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }
}
