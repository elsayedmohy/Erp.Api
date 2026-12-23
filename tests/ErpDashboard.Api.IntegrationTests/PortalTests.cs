using System.Net;
using Microsoft.AspNetCore.Hosting;

namespace ErpDashboard.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public class PortalTests(ApiFactory factory)
{
    [Fact]
    public async Task WithAPortalInWwwroot_ServesIt_AndLeavesTheApiAlone()
    {
        var root = Directory.CreateTempSubdirectory("erp-portal-").FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "index.html"), "<app-root></app-root>");
        await File.WriteAllTextAsync(Path.Combine(root, "main-ABCD1234.js"), "1");
        await using var app = factory.WithWebHostBuilder(b => b.UseWebRoot(root));
        var client = app.CreateClient();

        foreach (var page in new[] { "/", "/orders/42", "/swagger" })
        {
            var response = await client.GetAsync(page);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("<app-root", await response.Content.ReadAsStringAsync());
            Assert.Contains("script-src 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.True(response.Headers.CacheControl?.NoCache);
        }

        var script = await client.GetAsync("/main-ABCD1234.js");
        Assert.Contains("immutable", script.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/main-GONE0000.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/swagger/v1/swagger.json")).StatusCode);

        var api = await client.GetAsync("/api/orders");
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", api.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }
}
