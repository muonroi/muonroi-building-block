using Muonroi.RuleEngine.Core.Tests.Events;

namespace Muonroi.RuleEngine.Core.Tests;

public sealed class WorkflowAndFlagsEdgeTests
{
    private sealed class FakeFlagClient(bool enabled) : IFeatureFlagClient
    {
        public bool IsEnabled(string flag, FeatureContext context) => enabled;
    }

    private sealed class CancelingHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(cancellationToken);
        }
    }

    [Fact]
    public void WorkflowExecutionContext_StateOperations_CoverAllBranches()
    {
        IMRuleExecutionRouter<string> router = Substitute.For<IMRuleExecutionRouter<string>>();
        FactBag facts = new();
        MRuleWorkflowExecutionContext<string> ctx = new("business-ctx", facts, router);

        Assert.Equal("business-ctx", ctx.Context);
        Assert.Same(facts, ctx.Facts);
        Assert.Same(router, ctx.RuleRouter);
        Assert.Equal(string.Empty, ctx.CurrentStepId);
        Assert.Empty(ctx.State);

        // Missing key -> default
        Assert.Equal(0, ctx.GetState<int>("missing"));
        Assert.Null(ctx.GetState<string>("missing"));

        // Null stored value -> default
        ctx.SetState("nullKey", null);
        Assert.Null(ctx.GetState<string>("nullKey"));
        Assert.Equal(0, ctx.GetState<int>("nullKey"));

        // Exact type match
        ctx.SetState("intKey", 42);
        Assert.Equal(42, ctx.GetState<int>("intKey"));

        // Convertible via Convert.ChangeType
        ctx.SetState("strNum", "123");
        Assert.Equal(123, ctx.GetState<int>("strNum"));
        Assert.Equal(42L, ctx.GetState<long>("intKey"));

        // Unconvertible -> catch -> default
        ctx.SetState("badNum", "not-a-number");
        Assert.Equal(0, ctx.GetState<int>("badNum"));
    }

    [Fact]
    public async Task WorkflowRunner_EdgeCases_UnknownStepDefaultMaxStepsLoggerNullWorkflowAndNullNextStep()
    {
        IMRuleExecutionRouter<int> router = Substitute.For<IMRuleExecutionRouter<int>>();
        IMLog<MRuleWorkflowRunner<int>> logger = Substitute.For<IMLog<MRuleWorkflowRunner<int>>>();

        // 1. Null options (fallback new MRuleWorkflowOptions()) + non-null logger + custom whitespace step name
        MRuleWorkflowRunner<int> runnerWithLogger = new(router, options: null, logger: logger);

        MRuleWorkflowDefinition<int> validWf = new(
            "wf-valid",
            "start",
            [
                MRuleWorkflowStep<int>.Start("start", "svc", name: "   "),
                MRuleWorkflowStep<int>.ServiceTask("svc", string.Empty, (c, _) =>
                {
                    Assert.Equal("svc", c.CurrentStepId);
                    c.SetState("done", true);
                    return Task.CompletedTask;
                }, name: "CustomSvc"),
                MRuleWorkflowStep<int>.End("end", name: "Finish")
            ]);

        // Verify Name fallback for whitespace name vs explicit name
        Assert.Equal("start", validWf.Steps["start"].Name);
        Assert.Equal("CustomSvc", validWf.Steps["svc"].Name);
        Assert.Equal("Finish", validWf.Steps["end"].Name);

        MRuleWorkflowResult<int> result = await runnerWithLogger.ExecuteAsync(10, validWf);
        Assert.Equal(["start", "svc"], result.ExecutedSteps);
        Assert.True((bool)result.State["done"]!);
        logger.Received(2).Debug(Arg.Any<string>(), Arg.Any<object?[]>());

        // 2. Null workflow throws MArgumentException
        await Assert.ThrowsAsync<MArgumentException>(() => runnerWithLogger.ExecuteAsync(1, null!));

        // 3. MaxSteps <= 0 falls back to 256
        MRuleWorkflowRunner<int> zeroMaxRunner = new(router, Options.Create(new MRuleWorkflowOptions { MaxSteps = 0 }), null);
        MRuleWorkflowResult<int> zeroMaxResult = await zeroMaxRunner.ExecuteAsync(1, validWf);
        Assert.Equal(2, zeroMaxResult.ExecutedSteps.Count);

        // 4. Unknown step throws MInternalException
        MRuleWorkflowDefinition<int> unknownWf = new(
            "wf-unknown",
            "start",
            [
                MRuleWorkflowStep<int>.Start("start", "does-not-exist")
            ]);
        await Assert.ThrowsAsync<MInternalException>(() => runnerWithLogger.ExecuteAsync(1, unknownWf));

        // 5. Cancelled token throws OperationCanceledException
        using CancellationTokenSource cts = new();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => runnerWithLogger.ExecuteAsync(1, validWf, cts.Token));
    }

    [Fact]
    public void FeatureFlagEvaluator_CoversAllShadowDiffBranches()
    {
        IMLog<FeatureFlagEvaluator> logger = Substitute.For<IMLog<FeatureFlagEvaluator>>();
        FeatureFlagEvaluator evaluator = new(new FakeFlagClient(false), logger);

        // Same results -> no log
        string? same = evaluator.Evaluate("f1", new FeatureContext("t1", "seg-a"), () => "ok", () => "ok");
        Assert.Equal("ok", same);
        logger.DidNotReceive().Info(Arg.Any<string>(), Arg.Any<object?[]>());

        // current null vs shadow non-null, with explicit segment
        string? nullCurrent = evaluator.Evaluate<string?>("f2", new FeatureContext("t1", "seg-a"), () => null, () => "new");
        Assert.Null(nullCurrent);
        logger.Received(1).Info(Arg.Any<string>(), Arg.Any<object?[]>());

        // current non-null vs shadow null, with null segment
        string? nullShadow = evaluator.Evaluate<string?>("f3", new FeatureContext("t1"), () => "old", () => null);
        Assert.Equal("old", nullShadow);
        logger.Received(2).Info(Arg.Any<string>(), Arg.Any<object?[]>());

        // Null logger when diff occurs
        FeatureFlagEvaluator nullLogEval = new(new FakeFlagClient(false), null!);
        int res = nullLogEval.Evaluate("f4", new FeatureContext("t1"), () => 1, () => 2);
        Assert.Equal(1, res);
    }

    [Fact]
    public async Task HttpRuleWebhookNotifier_CoversLoggerHeaders3xxAndSendCancellation()
    {
        IMLog<HttpRuleWebhookNotifier> logger = Substitute.For<IMLog<HttpRuleWebhookNotifier>>();
        CloudEvent evt = new() { Type = RuleCloudEventTypes.RuleSetChanged, Source = "/test" };

        // 1. Success with custom headers & non-null logger
        MockHttpMessageHandler okHandler = new(HttpStatusCode.OK);
        WebhookOptions headerOpts = new()
        {
            Url = "https://example.com/hook",
            MaxRetries = 1,
            InitialRetryDelay = TimeSpan.FromMilliseconds(1),
            Headers = new Dictionary<string, string> { ["X-Custom-Token"] = "secret-123" }
        };
        HttpRuleWebhookNotifier okNotifier = new(new SingleClientFactory(okHandler), Options.Create(headerOpts), logger);
        WebhookResult okRes = await okNotifier.NotifyAsync(evt);
        Assert.True(okRes.Success);
        Assert.True(okHandler.LastRequest!.Headers.Contains("X-Custom-Token"));
        logger.Received(1).Info(Arg.Any<string>(), Arg.Any<object?[]>());

        // 2. SSRF error with non-null logger
        WebhookOptions ssrfOpts = new() { Url = "http://127.0.0.1/hook" };
        HttpRuleWebhookNotifier ssrfNotifier = new(new SingleClientFactory(okHandler), Options.Create(ssrfOpts), logger);
        WebhookResult ssrfRes = await ssrfNotifier.NotifyAsync(evt);
        Assert.False(ssrfRes.Success);
        logger.Received(1).Error(Arg.Any<Exception?>(), Arg.Is<string>(s => s.Contains("SSRF")), Arg.Any<object?[]>());

        // 3. 4xx permanent failure with non-null logger
        MockHttpMessageHandler badReqHandler = new(HttpStatusCode.BadRequest);
        HttpRuleWebhookNotifier badReqNotifier = new(new SingleClientFactory(badReqHandler), Options.Create(headerOpts), logger);
        WebhookResult badReqRes = await badReqNotifier.NotifyAsync(evt);
        Assert.False(badReqRes.Success);
        logger.Received(1).Error(null, Arg.Is<string>(s => s.Contains("permanent failure")), Arg.Any<object?[]>());

        // 4. 3xx (e.g. 302 Redirect -> not success, < 400 so not 4xx) retries and exhausts with Warn + Error logs
        MockHttpMessageHandler redirectHandler = new(HttpStatusCode.Found, HttpStatusCode.Found);
        HttpRuleWebhookNotifier redirectNotifier = new(new SingleClientFactory(redirectHandler), Options.Create(headerOpts), logger);
        WebhookResult redirectRes = await redirectNotifier.NotifyAsync(evt);
        Assert.False(redirectRes.Success);
        Assert.Equal(2, redirectRes.Attempts);
        logger.Received().Warn(Arg.Any<string>(), Arg.Any<object?[]>());
        logger.Received().Error(null, Arg.Is<string>(s => s.Contains("delivery failed after")), Arg.Any<object?[]>());

        // 5. Cancellation during SendAsync (catch OperationCanceledException when ct.IsCancellationRequested)
        CancelingHttpMessageHandler cancelHandler = new();
        HttpRuleWebhookNotifier cancelNotifier = new(new SingleClientFactory(cancelHandler), Options.Create(headerOpts), logger);
        using CancellationTokenSource cts = new();
        cts.Cancel();
        WebhookResult cancelRes = await cancelNotifier.NotifyAsync(evt, cts.Token);
        Assert.False(cancelRes.Success);
        Assert.Equal("Operation was cancelled.", cancelRes.ErrorMessage);
    }
}
