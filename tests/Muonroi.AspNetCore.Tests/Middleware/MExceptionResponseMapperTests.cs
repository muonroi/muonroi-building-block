using FluentValidation;
using FluentValidation.Results;
using Muonroi.Core.Extensions;

namespace Muonroi.AspNetCore.Tests.Middleware;

public sealed class MExceptionResponseMapperTests
{
    [Fact]
    public void IsClientAbort_RequestAbortedWithOperationCanceled_ReturnsTrue()
    {
        using CancellationTokenSource cts = new();
        cts.Cancel();
        DefaultHttpContext ctx = new() { RequestAborted = cts.Token };

        MExceptionResponseMapper.IsClientAbort(ctx, new OperationCanceledException()).Should().BeTrue();
        MExceptionResponseMapper.IsClientAbort(ctx, new IOException("reset")).Should().BeTrue();
        MExceptionResponseMapper.IsClientAbort(ctx, new InvalidOperationException("bug")).Should().BeFalse();
    }

    [Fact]
    public void IsClientAbort_RequestNotAborted_ReturnsFalse()
    {
        DefaultHttpContext ctx = new();

        MExceptionResponseMapper.IsClientAbort(ctx, new OperationCanceledException()).Should().BeFalse();
    }

    [Fact]
    public void Map_NullException_ThrowsMArgumentException()
    {
        Action act = () => MExceptionResponseMapper.Map(null!, true, "trace-1");

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void Map_MException_IncludesDetailsOnlyInDevelopment()
    {
        MNotFoundException ex = new("Item", 42);

        MErrorResponse devResp = MExceptionResponseMapper.Map(ex, isDevelopment: true, "t1");
        MErrorResponse prodResp = MExceptionResponseMapper.Map(ex, isDevelopment: false, "t2");

        devResp.StatusCode.Should().Be(ex.HttpStatusCode);
        devResp.ErrorCode.Should().Be(ex.ErrorCode);
        devResp.TraceId.Should().Be("t1");
        devResp.Message.Should().Be(ex.Message);

        prodResp.Details.Should().BeNull();
        prodResp.TraceId.Should().Be("t2");
    }

    [Fact]
    public void Map_MValidationException_MapsErrorsAndAttemptedValues()
    {
        MValidationException ex = new(new[]
        {
            new MValidationError("Email", "Invalid email", "bad@")
        });

        MErrorResponse devResp = MExceptionResponseMapper.Map(ex, isDevelopment: true, "t1");
        MErrorResponse prodResp = MExceptionResponseMapper.Map(ex, isDevelopment: false, "t2");

        devResp.ErrorCode.Should().Be("VALIDATION_FAILED");
        devResp.Errors.Should().HaveCount(1);
        devResp.Errors![0].Field.Should().Be("Email");
        devResp.Errors[0].AttemptedValue.Should().Be("bad@");

        prodResp.Errors![0].AttemptedValue.Should().BeNull();
    }

    [Fact]
    public void Map_FluentValidationException_MapsErrorsAndAttemptedValues()
    {
        ValidationException ex = new(new[]
        {
            new FluentValidation.Results.ValidationFailure("Name", "Name is required", "")
        });

        MErrorResponse devResp = MExceptionResponseMapper.Map(ex, isDevelopment: true, "t1");
        MErrorResponse prodResp = MExceptionResponseMapper.Map(ex, isDevelopment: false, "t2");

        devResp.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        devResp.ErrorCode.Should().Be("VALIDATION_FAILED");
        devResp.Errors.Should().HaveCount(1);
        devResp.Errors![0].Field.Should().Be("Name");
        devResp.Errors[0].Message.Should().Be("Name is required");
        devResp.Errors[0].AttemptedValue.Should().Be("");

        prodResp.Errors![0].AttemptedValue.Should().BeNull();
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException), StatusCodes.Status401Unauthorized, "UNAUTHORIZED")]
    [InlineData(typeof(KeyNotFoundException), StatusCodes.Status404NotFound, "NOT_FOUND")]
    [InlineData(typeof(ArgumentException), StatusCodes.Status400BadRequest, "INVALID_ARGUMENT")]
    [InlineData(typeof(InvalidOperationException), StatusCodes.Status500InternalServerError, "UNHANDLED_EXCEPTION")]
    public void Map_FrameworkExceptions_MapsExpectedStatusAndCode(Type exType, int expectedStatus, string expectedCode)
    {
        Exception ex = (Exception)Activator.CreateInstance(exType, "boom message")!;

        MErrorResponse devResp = MExceptionResponseMapper.Map(ex, isDevelopment: true, "t-dev");
        MErrorResponse prodResp = MExceptionResponseMapper.Map(ex, isDevelopment: false, "t-prod");

        devResp.StatusCode.Should().Be(expectedStatus);
        devResp.ErrorCode.Should().Be(expectedCode);
        devResp.Message.Should().Be("boom message");

        prodResp.StatusCode.Should().Be(expectedStatus);
        prodResp.Message.Should().Be("An unexpected error occurred.");
    }

    [Fact]
    public async Task MCookieAuthMiddleware_ValidEncryptedCookie_SetsAuthorizationHeader()
    {
        IMLog<MCookieAuthMiddleware> logger = Substitute.For<IMLog<MCookieAuthMiddleware>>();
        bool nextCalled = false;
        MCookieAuthMiddleware middleware = new(_ => { nextCalled = true; return Task.CompletedTask; }, logger);

        const string secret = "test-key-123456789012345678901234";
        string encrypted = MCryptographyExtension.Encrypt(secret, "my-jwt-token");
        DefaultHttpContext ctx = new();
        ctx.Request.Headers.Append("Cookie", $"auth_token={Uri.EscapeDataString(encrypted)}");
        MTokenInfo tokenInfo = new() { CookieName = "auth_token", SymmetricSecretKey = secret };

        await middleware.InvokeAsync(ctx, tokenInfo);

        nextCalled.Should().BeTrue();
        ctx.Request.Headers.Authorization.ToString().Should().Be("Bearer my-jwt-token");
    }
}
