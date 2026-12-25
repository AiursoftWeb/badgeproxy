using Aiursoft.BadgeProxy.Handlers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Aiursoft.BadgeProxy.Tests;

[TestClass]
public class HealthCheckTests
{
    [TestMethod]
    public async Task TestCheckHealthWhenNotRunning()
    {
        // Port 59999 should not have a badgeproxy server running
        var healthy = await BadgeProxyHandler.CheckHealthAsync(59999);
        Assert.IsFalse(healthy);
    }

    [TestMethod]
    public async Task TestCheckHealthWhenHealthy()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/health", () => Results.Text("healthy"));
        await app.StartAsync();

        try
        {
            var port = new Uri(app.Urls.First()).Port;
            var healthy = await BadgeProxyHandler.CheckHealthAsync(port);
            Assert.IsTrue(healthy);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [TestMethod]
    public async Task TestCheckHealthWhenServerReturnsError()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/health", () => Results.StatusCode(StatusCodes.Status500InternalServerError));
        await app.StartAsync();

        try
        {
            var port = new Uri(app.Urls.First()).Port;
            var healthy = await BadgeProxyHandler.CheckHealthAsync(port);
            Assert.IsFalse(healthy);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
