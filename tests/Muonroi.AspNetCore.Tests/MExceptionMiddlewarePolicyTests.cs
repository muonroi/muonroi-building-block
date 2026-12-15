namespace Muonroi.AspNetCore.Tests;

using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Muonroi.AspNetCore.Middleware;
using Muonroi.AspNetCore.Tests.Filters;
using Muonroi.Core.Abstractions.Exceptions;

public class MExceptionMiddlewarePolicyTests
{
    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private static async Task<(DefaultHttpContext Context, GlobalExceptionFilterPolicyTests.LevelCapture Capture, Exception? Thrown)> Run(
        Func<IMLog<MExceptionMiddleware>, HttpContext, Task> next, Action<DefaultHttpContext>? arrange = null)
    {
        (ServiceProvider provider, GlobalExceptionFilterPolicyTests.LevelCapture capture) = GlobalExceptionFilterPolicyTests.BuildLogging();
        IMLog<MExceptionMiddleware> logger = provider.GetRequiredService<IMLog<MExceptionMiddleware>>();
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        arrange?.Invoke(context);
        var middleware = new MExceptionMiddleware(ctx => next(logger, ctx));
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns("Production");

        Exception? thrown = await Record.ExceptionAsync(() => middleware.InvokeAsync(
            context, logger, new MJsonSerializeService(), new MAuthenticateInfoContext(false), env));
        return (context, capture, thrown);
    }

    [Fact]
    public async Task Middleware_ClientAbort_Is499_Information()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel();

        var (context, capture, thrown) = await Run(
            (_, ctx) => throw new OperationCanceledException(ctx.RequestAborted),
            ctx => ctx.RequestAborted = cts.Token);

        thrown.Should().BeNull();
        context.Response.StatusCode.Should().Be(499);
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Information);
        context.Response.Body.Length.Should().Be(0);
    }

    [Fact]
    public async Task Middleware_ClientResetAsIOException_Is499_Information()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel();

        var (context, capture, thrown) = await Run(
            (_, _) => throw new IOException("The client reset the request stream."),
            ctx => ctx.RequestAborted = cts.Token);

        thrown.Should().BeNull();
        context.Response.StatusCode.Should().Be(499);
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Information);
    }

    [Fact]
    public async Task Middleware_ResponseStarted_ReportsAndRethrows()
    {
        var boom = new InvalidOperationException("mid-stream");

        var (_, capture, thrown) = await Run(
            (_, _) => throw boom,
            ctx => ctx.Features.Set<IHttpResponseFeature>(new StartedResponseFeature()));

        thrown.Should().BeSameAs(boom);
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Error);
    }

    [Fact]
    public async Task Middleware_ExceptionAlreadyReportedInner_NoSecondRecord()
    {
        var boom = new InvalidOperationException("boom");

        var (context, capture, _) = await Run((log, _) =>
        {
            log.Error(boom, "inner");
            throw boom;
        });

        context.Response.StatusCode.Should().Be(500);
        capture.Records.Where(r => r.Exception != null).Select(r => r.Message).Should().Equal("inner");
    }

    [Fact]
    public async Task Middleware_Validation_IsWarning_400()
    {
        var (context, capture, _) = await Run((_, _) => throw new MValidationException([new MValidationError("Name", "required")]));

        context.Response.StatusCode.Should().Be(400);
        capture.Records.Should().ContainSingle(r => r.Exception != null).Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task ExceptionHandler_MException_UsesMappedStatus()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var feature = Substitute.For<IExceptionHandlerPathFeature>();
        feature.Error.Returns(new MConflictException("dup"));
        context.Features.Set(feature);

        await Muonroi.AspNetCore.Extensions.InfrastructureExtensions.WriteExceptionHandlerResponseAsync(context);

        context.Response.StatusCode.Should().Be(409);
        context.Response.Body.Position = 0;
        new StreamReader(context.Response.Body).ReadToEnd().Should().Contain("CONFLICT");
    }

    [Fact]
    public async Task ExceptionHandler_PlainException_KeepsExistingMapping()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var feature = Substitute.For<IExceptionHandlerPathFeature>();
        feature.Error.Returns(new KeyNotFoundException("missing"));
        context.Features.Set(feature);

        await Muonroi.AspNetCore.Extensions.InfrastructureExtensions.WriteExceptionHandlerResponseAsync(context);

        context.Response.StatusCode.Should().Be(404);
    }
}
