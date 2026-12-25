using Aiursoft.BadgeProxy.Handlers;
using Aiursoft.CommandFramework;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Aiursoft.BadgeProxy.Tests;

[TestClass]
public class CliTests
{
    private readonly SingleCommandApp<BadgeProxyHandler> _program = new();

    [TestMethod]
    public async Task InvokeHelp()
    {
        var result = await _program.TestRunAsync(["--help"]);
        Assert.AreEqual(0, result.ProgramReturn);
    }

    [TestMethod]
    public async Task InvokeVersion()
    {
        var result = await _program.TestRunAsync(["--version"]);
        Assert.AreEqual(0, result.ProgramReturn);
    }

    [TestMethod]
    public async Task InvokeUnknown()
    {
        var result = await _program.TestRunAsync(["--unknown-arg"]);
        Assert.AreEqual(1, result.ProgramReturn);
    }

    [TestMethod]
    public async Task InvokeHealthCheckWhenUnhealthy()
    {
        var originalExitCode = Environment.ExitCode;
        try
        {
            await _program.TestRunAsync(["--healthcheck", "--port", "59999"]);
            Assert.AreEqual(1, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = originalExitCode;
        }
    }

    [TestMethod]
    public async Task InvokeHealthCheckWhenHealthy()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/health", () => Results.Text("healthy"));
        await app.StartAsync();

        var originalExitCode = Environment.ExitCode;
        try
        {
            var port = new Uri(app.Urls.First()).Port;
            var result = await _program.TestRunAsync(["--healthcheck", "--port", port.ToString()]);
            Assert.AreEqual(0, result.ProgramReturn);
            Assert.AreEqual(0, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = originalExitCode;
            await app.StopAsync();
        }
    }

    [TestMethod]
    public async Task InvokeWithoutTokenFails()
    {
        var origUrl = Environment.GetEnvironmentVariable("GITLAB_URL");
        var origToken = Environment.GetEnvironmentVariable("GITLAB_ACCESS_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("GITLAB_URL", null);
            Environment.SetEnvironmentVariable("GITLAB_ACCESS_TOKEN", null);

            var result = await _program.TestRunAsync([]);
            Assert.AreNotEqual(0, result.ProgramReturn);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITLAB_URL", origUrl);
            Environment.SetEnvironmentVariable("GITLAB_ACCESS_TOKEN", origToken);
        }
    }

    [TestMethod]
    public async Task InvokeWithEnvVarsAndInvalidUrlFails()
    {
        var origUrl = Environment.GetEnvironmentVariable("GITLAB_URL");
        var origToken = Environment.GetEnvironmentVariable("GITLAB_ACCESS_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("GITLAB_URL", "ftp://invalid.local");
            Environment.SetEnvironmentVariable("GITLAB_ACCESS_TOKEN", "test-token");

            var result = await _program.TestRunAsync([]);
            Assert.AreNotEqual(0, result.ProgramReturn);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITLAB_URL", origUrl);
            Environment.SetEnvironmentVariable("GITLAB_ACCESS_TOKEN", origToken);
        }
    }

    [TestMethod]
    public async Task InvokeWithCliArgsAndInvalidUrlFails()
    {
        var result = await _program.TestRunAsync(
            ["--gitlab-url", "ftp://invalid.local", "--gitlab-token", "test-token", "--port", "0"]);
        Assert.AreNotEqual(0, result.ProgramReturn);
    }
}
