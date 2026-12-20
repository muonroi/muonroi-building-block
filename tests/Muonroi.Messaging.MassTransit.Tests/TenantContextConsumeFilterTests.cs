namespace Muonroi.Messaging.MassTransit.Tests;

public class TenantContextConsumeFilterTests
{
    public sealed record SampleMessage(string Value);

    private static Headers CreateHeaders(IReadOnlyDictionary<string, object?> values)
    {
        Headers headers = Substitute.For<Headers>();
        headers.TryGetHeader(Arg.Any<string>(), out Arg.Any<object?>())
            .Returns(callInfo =>
            {
                string key = (string)callInfo[0]!;
                if (values.TryGetValue(key, out object? value))
                {
                    callInfo[1] = value;
                    return true;
                }

                callInfo[1] = null;
                return false;
            });
        return headers;
    }

    [Fact]
    public async Task Send_ResolvesTenantFromHeader_AppliesScopeAndMirror_ThenRestores()
    {
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "original-tenant",
            userId: "user-1",
            username: "alice",
            correlationId: "corr-1",
            accessToken: "tok-1",
            apiKey: "key-1",
            isAuthenticated: true,
            permissions: ["p1"],
            sourceType: "http"));

        ITenantContextPolicy policy = Substitute.For<ITenantContextPolicy>();
        policy.ResolveAndValidate(Arg.Any<ISystemExecutionContext>())
            .Returns(callInfo => callInfo.Arg<ISystemExecutionContext>());

        ILogScopeFactory scopeFactory = Substitute.For<ILogScopeFactory>();
        IDisposable logScope = Substitute.For<IDisposable>();
        scopeFactory.BeginScope(Arg.Any<IReadOnlyDictionary<string, object?>>()).Returns(logScope);

        TenantContextConsumeFilter<SampleMessage> filter = new(accessor, policy, scopeFactory);

        Headers headers = CreateHeaders(new Dictionary<string, object?>
        {
            [CustomHeader.TenantId] = "  header-tenant  "
        });
        ConsumeContext<SampleMessage> context = Substitute.For<ConsumeContext<SampleMessage>>();
        context.Headers.Returns(headers);

        ISystemExecutionContext? capturedDuringNext = null;
        IPipe<ConsumeContext<SampleMessage>> next = Substitute.For<IPipe<ConsumeContext<SampleMessage>>>();
        next.Send(context).Returns(_ =>
        {
            capturedDuringNext = accessor.Get();
            return Task.CompletedTask;
        });

        await filter.Send(context, next);

        capturedDuringNext.Should().NotBeNull();
        capturedDuringNext!.TenantId.Should().Be("header-tenant");
        capturedDuringNext.UserId.Should().Be("user-1");
        capturedDuringNext.Username.Should().Be("alice");
        capturedDuringNext.CorrelationId.Should().Be("corr-1");
        capturedDuringNext.SourceType.Should().Be("message-consume");
        accessor.Get().TenantId.Should().Be("original-tenant");
        scopeFactory.Received(1).BeginScope(Arg.Any<IReadOnlyDictionary<string, object?>>());
        logScope.Received(1).Dispose();
    }

    [Fact]
    public async Task Send_WhenHeadersNullOrTenantMissing_FallsBackToCurrentTenant()
    {
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            tenantId: "fallback-tenant",
            userId: null,
            username: null,
            correlationId: "corr-2",
            accessToken: null,
            apiKey: null,
            isAuthenticated: false,
            permissions: [],
            sourceType: "worker"));

        ITenantContextPolicy policy = Substitute.For<ITenantContextPolicy>();
        policy.ResolveAndValidate(Arg.Any<ISystemExecutionContext>())
            .Returns(callInfo => callInfo.Arg<ISystemExecutionContext>());

        TenantContextConsumeFilter<SampleMessage> filter = new(accessor, policy);

        // Null headers
        ConsumeContext<SampleMessage> nullHeadersContext = Substitute.For<ConsumeContext<SampleMessage>>();
        nullHeadersContext.Headers.Returns((Headers)null!);

        ISystemExecutionContext? capturedNullHeaders = null;
        IPipe<ConsumeContext<SampleMessage>> next1 = Substitute.For<IPipe<ConsumeContext<SampleMessage>>>();
        next1.Send(nullHeadersContext).Returns(_ =>
        {
            capturedNullHeaders = accessor.Get();
            return Task.CompletedTask;
        });

        await filter.Send(nullHeadersContext, next1);
        capturedNullHeaders!.TenantId.Should().Be("fallback-tenant");

        // Header present with null value
        Headers nullValHeaders = CreateHeaders(new Dictionary<string, object?>
        {
            [CustomHeader.TenantId] = null
        });
        ConsumeContext<SampleMessage> nullValueContext = Substitute.For<ConsumeContext<SampleMessage>>();
        nullValueContext.Headers.Returns(nullValHeaders);

        ISystemExecutionContext? capturedNullValue = null;
        IPipe<ConsumeContext<SampleMessage>> next2 = Substitute.For<IPipe<ConsumeContext<SampleMessage>>>();
        next2.Send(nullValueContext).Returns(_ =>
        {
            capturedNullValue = accessor.Get();
            return Task.CompletedTask;
        });

        await filter.Send(nullValueContext, next2);
        capturedNullValue!.TenantId.Should().Be("fallback-tenant");
    }

    [Fact]
    public void Probe_DoesNotThrow()
    {
        TenantContextConsumeFilter<SampleMessage> filter = new(
            new SystemExecutionContextAccessor(),
            Substitute.For<ITenantContextPolicy>());

        Exception? ex = Record.Exception(() => filter.Probe(Substitute.For<ProbeContext>()));

        ex.Should().BeNull();
    }
}
