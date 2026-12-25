using System.Net;
using Aiursoft.BadgeProxy.Handlers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Aiursoft.BadgeProxy.Tests;

[TestClass]
public class BadgeProxyAppTests
{
    private static readonly HttpClient SharedClient = new();

    [TestMethod]
    [DataRow("not-a-valid-url")]
    [DataRow("ftp://gitlab.local")]
    [DataRow("http://user:pass@gitlab.local")]
    [DataRow("http://gitlab.local?foo=bar")]
    [DataRow("http://gitlab.local#fragment")]
    [DataRow("http://gitlab.local/subpath")]
    public void BuildApp_InvalidGitLabUrl_ThrowsInvalidOperationException(string badUrl)
    {
        var threw = false;
        try
        {
            BadgeProxyHandler.BuildApp(badUrl, "token", 0);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Assert.IsTrue(threw);
    }

    [TestMethod]
    public async Task BuildApp_EndToEnd_BadgesHeadersAndErrors()
    {
        string? observedToken = null;
        string? observedUserAgent = null;

        var fakeBuilder = WebApplication.CreateBuilder();
        fakeBuilder.Logging.ClearProviders();
        fakeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var fakeGitLab = fakeBuilder.Build();

        fakeGitLab.MapGet("/api/v4/projects/{id}", (HttpRequest req, string id) =>
        {
            observedToken = req.Headers["PRIVATE-TOKEN"].ToString();
            observedUserAgent = req.Headers.UserAgent.ToString();

            var decoded = Uri.UnescapeDataString(id);
            return decoded switch
            {
                "aiursoft/demo" => Results.Content(
                    """{"path_with_namespace":"aiursoft/demo","default_branch":"master"}""",
                    "application/json"),
                "aiursoft/nocov" => Results.Content(
                    """{"path_with_namespace":"aiursoft/nocov","default_branch":"master"}""",
                    "application/json"),
                "aiursoft/nested" => Results.Content(
                    """{"path_with_namespace":"aiursoft/nested","default_branch":"release/v1"}""",
                    "application/json"),
                _ => Results.NotFound()
            };
        });

        fakeGitLab.MapGet("/api/v4/projects/{id}/pipelines", (string id) =>
        {
            var decoded = Uri.UnescapeDataString(id);
            return decoded switch
            {
                "aiursoft/demo" => Results.Content("""[{"id":101}]""", "application/json"),
                "aiursoft/nocov" => Results.Content("""[{"id":102}]""", "application/json"),
                "aiursoft/nested" => Results.Content("""[{"id":103}]""", "application/json"),
                _ => Results.Content("[]", "application/json")
            };
        });

        fakeGitLab.MapGet("/api/v4/projects/{id}/pipelines/{pipelineId:long}", (long pipelineId) =>
        {
            return pipelineId switch
            {
                101 => Results.Content(
                    """{"id":101,"ref":"master","status":"success","coverage":"92.50"}""",
                    "application/json"),
                102 => Results.Content(
                    """{"id":102,"ref":"master","status":"success","coverage":null}""",
                    "application/json"),
                103 => Results.Content(
                    """{"id":103,"ref":"release/v1","status":"running","coverage":null}""",
                    "application/json"),
                _ => Results.NotFound()
            };
        });

        await fakeGitLab.StartAsync();
        var fakeGitLabUrl = fakeGitLab.Urls.First();

        await using var proxyApp = BadgeProxyHandler.BuildApp(fakeGitLabUrl, "secret-token-123", 0);
        await proxyApp.StartAsync();

        try
        {
            var proxyPort = new Uri(proxyApp.Urls.First()).Port;
            var baseUrl = $"http://127.0.0.1:{proxyPort}";

            // Health endpoint + CheckHealthAsync
            var healthResp = await SharedClient.GetAsync($"{baseUrl}/health");
            Assert.AreEqual(HttpStatusCode.OK, healthResp.StatusCode);
            Assert.AreEqual("healthy", await healthResp.Content.ReadAsStringAsync());
            Assert.IsTrue(await BadgeProxyHandler.CheckHealthAsync(proxyPort));

            // Pipeline badge (GET)
            var pipelineResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/Demo/badges/master/pipeline.svg");
            Assert.AreEqual(HttpStatusCode.OK, pipelineResp.StatusCode);
            Assert.AreEqual("image/svg+xml", pipelineResp.Content.Headers.ContentType?.MediaType);
            Assert.AreEqual("no-store", pipelineResp.Headers.CacheControl?.ToString());
            Assert.AreEqual("nosniff", pipelineResp.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.AreEqual("default-src 'none'; sandbox", pipelineResp.Headers.GetValues("Content-Security-Policy").Single());
            var pipelineSvg = await pipelineResp.Content.ReadAsStringAsync();
            Assert.IsTrue(pipelineSvg.Contains("pipeline"));
            Assert.IsTrue(pipelineSvg.Contains("passed"));

            // Verify upstream headers sent by BadgeProxy
            Assert.AreEqual("secret-token-123", observedToken);
            Assert.AreEqual("Aiursoft-BadgeProxy/1.0", observedUserAgent);

            // Pipeline badge (HEAD)
            using var headReq = new HttpRequestMessage(HttpMethod.Head, $"{baseUrl}/aiursoft/demo/badges/master/pipeline.svg");
            var headResp = await SharedClient.SendAsync(headReq);
            Assert.AreEqual(HttpStatusCode.OK, headResp.StatusCode);

            // Coverage badge with numeric coverage
            var covResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/demo/badges/master/coverage.svg");
            Assert.AreEqual(HttpStatusCode.OK, covResp.StatusCode);
            var covSvg = await covResp.Content.ReadAsStringAsync();
            Assert.IsTrue(covSvg.Contains("coverage"));
            Assert.IsTrue(covSvg.Contains("92.5%"));

            // Coverage badge with null coverage -> unknown
            var noCovResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/nocov/badges/master/coverage.svg");
            Assert.AreEqual(HttpStatusCode.OK, noCovResp.StatusCode);
            var noCovSvg = await noCovResp.Content.ReadAsStringAsync();
            Assert.IsTrue(noCovSvg.Contains("coverage"));
            Assert.IsTrue(noCovSvg.Contains("unknown"));

            // Nested branch name (contains slash)
            var nestedResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/nested/badges/release/v1/pipeline.svg");
            Assert.AreEqual(HttpStatusCode.OK, nestedResp.StatusCode);
            var nestedSvg = await nestedResp.Content.ReadAsStringAsync();
            Assert.IsTrue(nestedSvg.Contains("running"));

            // Validation & error responses
            // 1. Invalid project name (starts with dash)
            var badProjResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/-bad/badges/master/pipeline.svg");
            Assert.AreEqual(HttpStatusCode.NotFound, badProjResp.StatusCode);
            Assert.AreEqual("no-store", badProjResp.Headers.CacheControl?.ToString());

            // 2. Project name > 128 chars
            var longProject = new string('a', 129);
            var longProjResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/{longProject}/badges/master/pipeline.svg");
            Assert.AreEqual(HttpStatusCode.NotFound, longProjResp.StatusCode);

            // 3. Badge path without slash
            var noSlashResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/demo/badges/pipeline.svg");
            Assert.AreEqual(HttpStatusCode.NotFound, noSlashResp.StatusCode);

            // 4. Unsupported badge file
            var badFileResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/demo/badges/master/other.svg");
            Assert.AreEqual(HttpStatusCode.NotFound, badFileResp.StatusCode);

            // 5. Query string rejected with 400 Bad Request
            var queryResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/demo/badges/master/pipeline.svg?style=flat");
            Assert.AreEqual(HttpStatusCode.BadRequest, queryResp.StatusCode);

            // 6. Non-existent project -> 404
            var missingResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/does-not-exist/badges/master/pipeline.svg");
            Assert.AreEqual(HttpStatusCode.NotFound, missingResp.StatusCode);

            // 7. Wrong branch (not default_branch) -> 404
            var wrongBranchResp = await SharedClient.GetAsync($"{baseUrl}/aiursoft/demo/badges/develop/pipeline.svg");
            Assert.AreEqual(HttpStatusCode.NotFound, wrongBranchResp.StatusCode);
        }
        finally
        {
            await proxyApp.StopAsync();
            await fakeGitLab.StopAsync();
        }
    }
}
