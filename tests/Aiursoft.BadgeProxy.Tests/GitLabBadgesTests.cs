using System.Net;
using System.Text;
using Aiursoft.BadgeProxy.Services;
using Microsoft.Extensions.Logging;

namespace Aiursoft.BadgeProxy.Tests;

[TestClass]
public class GitLabBadgesTests
{
    private static readonly Uri FakeGitLabBase = new("http://gitlab.test/api/v4/");

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static (GitLabBadges Service, CapturingLogger<GitLabBadges> Logger) CreateService(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        var client = new HttpClient(new StubHttpMessageHandler(handler))
        {
            BaseAddress = FakeGitLabBase
        };
        var logger = new CapturingLogger<GitLabBadges>();
        return (new GitLabBadges(client, logger), logger);
    }

    [TestMethod]
    public async Task GetAsync_SuccessfulPipelineWithStringCoverage_ReturnsPassedAndCoverage()
    {
        var (service, logger) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fdemo" => JsonResponse("""{"path_with_namespace":"aiursoft/demo","default_branch":"master"}"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines?ref=master&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":42}]"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines/42" => JsonResponse("""{"id":42,"ref":"master","status":"success","coverage":"88.5"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var before = DateTimeOffset.UtcNow;
        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("passed", snapshot.Status);
        Assert.AreEqual(88.5, snapshot.Coverage);
        Assert.AreEqual("master", snapshot.DefaultBranch);
        Assert.IsTrue(snapshot.Expires > before.AddMinutes(25));
        Assert.AreEqual(0, logger.Entries.Count);
    }

    [TestMethod]
    public async Task GetAsync_SuccessfulPipelineWithNumericCoverage_ReturnsPassedAndCoverage()
    {
        var (service, _) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fnum" => JsonResponse("""{"path_with_namespace":"Aiursoft/Num","default_branch":"main"}"""),
                "/api/v4/projects/aiursoft%2Fnum/pipelines?ref=main&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":7}]"""),
                "/api/v4/projects/aiursoft%2Fnum/pipelines/7" => JsonResponse("""{"id":7,"ref":"main","status":"success","coverage":93.25}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var snapshot = await service.GetAsync("num", "main", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("passed", snapshot.Status);
        Assert.AreEqual(93.25, snapshot.Coverage);
        Assert.AreEqual("main", snapshot.DefaultBranch);
    }

    [TestMethod]
    public async Task GetAsync_NonDefaultBranch_SkipsPipelinesAndReturnsDefaultBranch()
    {
        var pipelineRequested = false;
        var (service, _) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains("/pipelines", StringComparison.Ordinal))
            {
                pipelineRequested = true;
            }

            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fdemo" => JsonResponse("""{"path_with_namespace":"aiursoft/demo","default_branch":"master"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var snapshot = await service.GetAsync("demo", "develop", CancellationToken.None);

        Assert.IsFalse(pipelineRequested);
        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("unknown", snapshot.Status);
        Assert.IsNull(snapshot.Coverage);
        Assert.AreEqual("master", snapshot.DefaultBranch);
    }

    [TestMethod]
    public async Task GetAsync_MissingDefaultBranch_FallsBackToRequestedBranch()
    {
        var (service, _) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fprivate-repo" => JsonResponse("""{"path_with_namespace":"aiursoft/private-repo"}"""),
                "/api/v4/projects/aiursoft%2Fprivate-repo/pipelines?ref=main&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":10}]"""),
                "/api/v4/projects/aiursoft%2Fprivate-repo/pipelines/10" => JsonResponse("""{"id":10,"ref":"main","status":"success","coverage":"91.2"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var snapshot = await service.GetAsync("private-repo", "main", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.IsNull(snapshot.DefaultBranch);
        Assert.AreEqual("passed", snapshot.Status);
        Assert.AreEqual(91.2, snapshot.Coverage);
    }

    [TestMethod]
    [DataRow("failed", "failed")]
    [DataRow("running", "running")]
    [DataRow("pending", "pending")]
    [DataRow("canceled", "canceled")]
    [DataRow("skipped", "skipped")]
    [DataRow("manual", "manual")]
    [DataRow("scheduled", "scheduled")]
    [DataRow("created", "created")]
    [DataRow("preparing", "preparing")]
    [DataRow("waiting_for_resource", "waiting_for_resource")]
    [DataRow("unexpected_state", "unknown")]
    public async Task GetAsync_NonSuccessPipeline_FallsBackToLatestSuccessfulCoverage(
        string gitlabStatus,
        string expectedStatus)
    {
        var (service, _) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fdemo" => JsonResponse("""{"path_with_namespace":"aiursoft/demo","default_branch":"master"}"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines?ref=master&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":20}]"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines/20" => JsonResponse($$"""{"id":20,"ref":"master","status":"{{gitlabStatus}}","coverage":null}"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines?ref=master&status=success&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":15}]"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines/15" => JsonResponse("""{"id":15,"ref":"master","status":"success","coverage":"77.4"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual(expectedStatus, snapshot.Status);
        Assert.AreEqual(77.4, snapshot.Coverage);
    }

    [TestMethod]
    public async Task GetAsync_NonSuccessPipelineWithNoPreviousSuccess_ReturnsNullCoverage()
    {
        var (service, _) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fdemo" => JsonResponse("""{"path_with_namespace":"aiursoft/demo","default_branch":"master"}"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines?ref=master&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":20}]"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines/20" => JsonResponse("""{"id":20,"ref":"master","status":"failed"}"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines?ref=master&status=success&order_by=id&sort=desc&per_page=1" => JsonResponse("[]"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var before = DateTimeOffset.UtcNow;
        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("failed", snapshot.Status);
        Assert.IsNull(snapshot.Coverage);
        Assert.IsTrue(snapshot.Expires <= before.AddMinutes(2));
    }

    [TestMethod]
    public async Task GetAsync_NonSuccessPipelineWithMismatchedSuccessDetail_LogsWarningAndClearsCoverage()
    {
        var (service, logger) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fdemo" => JsonResponse("""{"path_with_namespace":"aiursoft/demo","default_branch":"master"}"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines?ref=master&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":20}]"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines/20" => JsonResponse("""{"id":20,"ref":"master","status":"failed"}"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines?ref=master&status=success&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":15}]"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines/15" => JsonResponse("""{"id":15,"ref":"other","status":"success","coverage":"99.0"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("failed", snapshot.Status);
        Assert.IsNull(snapshot.Coverage);
        Assert.AreEqual(1, logger.Entries.Count);
        Assert.AreEqual(LogLevel.Warning, logger.Entries[0].Level);
    }

    [TestMethod]
    public async Task GetAsync_EmptyPipelineList_ReturnsUnknownWithNullCoverage()
    {
        var (service, _) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fempty" => JsonResponse("""{"path_with_namespace":"aiursoft/empty","default_branch":"master"}"""),
                "/api/v4/projects/aiursoft%2Fempty/pipelines?ref=master&order_by=id&sort=desc&per_page=1" => JsonResponse("[]"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var snapshot = await service.GetAsync("empty", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("unknown", snapshot.Status);
        Assert.IsNull(snapshot.Coverage);
        Assert.AreEqual("master", snapshot.DefaultBranch);
    }

    [TestMethod]
    [DataRow("0", 0.0)]
    [DataRow("100", 100.0)]
    [DataRow("\"42.75\"", 42.75)]
    [DataRow("null", null)]
    [DataRow("\"not-a-number\"", null)]
    [DataRow("-1", null)]
    [DataRow("100.5", null)]
    [DataRow("\"NaN\"", null)]
    [DataRow("\"Infinity\"", null)]
    public async Task GetAsync_CoverageEdgeCases_ParsedCorrectly(string coverageJson, double? expectedCoverage)
    {
        var (service, _) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fcov" => JsonResponse("""{"path_with_namespace":"aiursoft/cov","default_branch":"master"}"""),
                "/api/v4/projects/aiursoft%2Fcov/pipelines?ref=master&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":1}]"""),
                "/api/v4/projects/aiursoft%2Fcov/pipelines/1" => JsonResponse($$"""{"id":1,"ref":"master","status":"success","coverage":{{coverageJson}}}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var snapshot = await service.GetAsync("cov", "master", CancellationToken.None);

        Assert.AreEqual("passed", snapshot.Status);
        Assert.AreEqual(expectedCoverage, snapshot.Coverage);
    }

    [TestMethod]
    public async Task GetAsync_ProjectNotFound_ReturnsNotFoundSnapshotWithoutWarning()
    {
        var (service, logger) = CreateService((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));

        var snapshot = await service.GetAsync("missing", "master", CancellationToken.None);

        Assert.IsFalse(snapshot.Found);
        Assert.AreEqual("unknown", snapshot.Status);
        Assert.IsNull(snapshot.Coverage);
        Assert.AreEqual(0, logger.Entries.Count);
    }

    [TestMethod]
    public async Task GetAsync_PipelineEndpointNotFoundAfterProjectFound_LogsWarningAndKeepsFoundTrue()
    {
        var (service, logger) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fdemo" => JsonResponse("""{"path_with_namespace":"aiursoft/demo","default_branch":"master"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("unknown", snapshot.Status);
        Assert.IsNull(snapshot.Coverage);
        Assert.AreEqual(1, logger.Entries.Count);
    }

    [TestMethod]
    public async Task GetAsync_ServerError_LogsWarningAndReturnsUnknown()
    {
        var (service, logger) = CreateService((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("unknown", snapshot.Status);
        Assert.IsNull(snapshot.Coverage);
        Assert.AreEqual(1, logger.Entries.Count);
        Assert.AreEqual(LogLevel.Warning, logger.Entries[0].Level);
    }

    [TestMethod]
    public async Task GetAsync_UnexpectedProjectPath_LogsWarningAndReturnsUnknown()
    {
        var (service, logger) = CreateService((_, _) =>
            Task.FromResult(JsonResponse("""{"path_with_namespace":"other/demo","default_branch":"master"}""")));

        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("unknown", snapshot.Status);
        Assert.AreEqual(1, logger.Entries.Count);
    }

    [TestMethod]
    public async Task GetAsync_UnexpectedPipelineRef_LogsWarningAndReturnsUnknown()
    {
        var (service, logger) = CreateService((req, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            return Task.FromResult(path switch
            {
                "/api/v4/projects/aiursoft%2Fdemo" => JsonResponse("""{"path_with_namespace":"aiursoft/demo","default_branch":"master"}"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines?ref=master&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":1}]"""),
                "/api/v4/projects/aiursoft%2Fdemo/pipelines/1" => JsonResponse("""{"id":1,"ref":"wrong-branch","status":"success","coverage":"90"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
        });

        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("unknown", snapshot.Status);
        Assert.IsNull(snapshot.Coverage);
        Assert.AreEqual(1, logger.Entries.Count);
    }

    [TestMethod]
    public async Task GetAsync_ResponseBodyTooLarge_LogsWarningAndReturnsUnknown()
    {
        var oversized = "{\"pad\":\"" + new string('a', 140000) + "\"}";
        var (service, logger) = CreateService((_, _) => Task.FromResult(JsonResponse(oversized)));

        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("unknown", snapshot.Status);
        Assert.AreEqual(1, logger.Entries.Count);
    }

    [TestMethod]
    public async Task GetAsync_JsonDepthExceeded_LogsWarningAndReturnsUnknown()
    {
        var deepJson = new string('[', 20) + "1" + new string(']', 20);
        var (service, logger) = CreateService((_, _) => Task.FromResult(JsonResponse(deepJson)));

        var snapshot = await service.GetAsync("demo", "master", CancellationToken.None);

        Assert.IsTrue(snapshot.Found);
        Assert.AreEqual("unknown", snapshot.Status);
        Assert.AreEqual(1, logger.Entries.Count);
    }

    [TestMethod]
    public async Task GetAsync_CachesResultAndDeduplicatesConcurrentRequests()
    {
        var metadataCalls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (service, _) = CreateService(async (req, ct) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/api/v4/projects/aiursoft%2Fcached")
            {
                Interlocked.Increment(ref metadataCalls);
                await gate.Task.WaitAsync(ct);
                return JsonResponse("""{"path_with_namespace":"aiursoft/cached","default_branch":"master"}""");
            }

            if (path == "/api/v4/projects/aiursoft%2Fcached/pipelines?ref=master&order_by=id&sort=desc&per_page=1")
            {
                return JsonResponse("""[{"id":1}]""");
            }

            if (path == "/api/v4/projects/aiursoft%2Fcached/pipelines/1")
            {
                return JsonResponse("""{"id":1,"ref":"master","status":"success","coverage":"80"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var firstTask = service.GetAsync("cached", "master", CancellationToken.None);
        var secondTask = service.GetAsync("cached", "master", CancellationToken.None);
        gate.SetResult();

        var first = await firstTask;
        var second = await secondTask;
        var third = await service.GetAsync("cached", "master", CancellationToken.None);

        Assert.AreEqual(1, metadataCalls);
        Assert.AreSame(first, second);
        Assert.AreSame(first, third);
        Assert.AreEqual("passed", first.Status);
        Assert.AreEqual(80.0, first.Coverage);
    }

    [TestMethod]
    public async Task GetAsync_CallerCancellation_OnlyCancelsWaitingCaller()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (service, _) = CreateService(async (req, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            var path = req.RequestUri!.PathAndQuery;
            return path switch
            {
                "/api/v4/projects/aiursoft%2Fcancel" => JsonResponse("""{"path_with_namespace":"aiursoft/cancel","default_branch":"master"}"""),
                "/api/v4/projects/aiursoft%2Fcancel/pipelines?ref=master&order_by=id&sort=desc&per_page=1" => JsonResponse("""[{"id":1}]"""),
                "/api/v4/projects/aiursoft%2Fcancel/pipelines/1" => JsonResponse("""{"id":1,"ref":"master","status":"success","coverage":"95"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        using var cts = new CancellationTokenSource();
        var canceledTask = service.GetAsync("cancel", "master", cts.Token);
        await cts.CancelAsync();

        var threwCanceled = false;
        try
        {
            await canceledTask;
        }
        catch (OperationCanceledException)
        {
            threwCanceled = true;
        }

        Assert.IsTrue(threwCanceled);

        gate.SetResult();
        var snapshot = await service.GetAsync("cancel", "master", CancellationToken.None);
        Assert.AreEqual("passed", snapshot.Status);
        Assert.AreEqual(95.0, snapshot.Coverage);
    }

    [TestMethod]
    public async Task GetAsync_ExceedingRefreshRateLimit_ReturnsUnknownWithoutUpstreamCall()
    {
        var upstreamCalls = 0;
        var (service, _) = CreateService((_, _) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        for (var i = 0; i < 120; i++)
        {
            var s = await service.GetAsync($"proj-{i}", "master", CancellationToken.None);
            Assert.IsFalse(s.Found);
        }

        Assert.AreEqual(120, upstreamCalls);

        var rateLimited = await service.GetAsync("proj-overflow", "master", CancellationToken.None);
        Assert.AreEqual(120, upstreamCalls);
        Assert.AreEqual("unknown", rateLimited.Status);
        Assert.IsNull(rateLimited.Coverage);
    }
}
