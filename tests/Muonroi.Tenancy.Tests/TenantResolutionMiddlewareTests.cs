using System.Diagnostics;

namespace Muonroi.Tenancy.Tests;

public class TenantResolutionMiddlewareTests
{
    [Fact]
    public async Task Invoke_Uses_Header_Tenant_And_Clears_After_Request()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, "tenant-header");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "tenant-header")
        ], "test"));

        bool nextCalled = false;
        TenantResolutionMiddleware middleware = new(async _ =>
        {
            nextCalled = true;
            Muonroi.Tenancy.Core.TenantContext.CurrentTenantId.Should().Be("tenant-header");
            await Task.CompletedTask;
        });

        await middleware.Invoke(context);

        nextCalled.Should().BeTrue();
        Muonroi.Tenancy.Core.TenantContext.CurrentTenantId.Should().BeNull();
    }

    [Fact]
    public async Task Invoke_Returns_401_When_Claim_Mismatches_Resolved_Tenant()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, "tenant-header");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "tenant-claim")
        ], "test"));

        TenantResolutionMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.Invoke(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task Invoke_Uses_Path_Segment_When_Header_Is_Missing()
    {
        DefaultHttpContext context = new();
        context.Request.Path = "/tenant-a/orders";
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "tenant-a")
        ], "test"));

        string? captured = null;
        TenantResolutionMiddleware middleware = new(_ =>
        {
            captured = Muonroi.Tenancy.Core.TenantContext.CurrentTenantId;
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        captured.Should().Be("tenant-a");
    }

    [Fact]
    public async Task Invoke_Returns_400_When_Header_Contains_Injection_Characters()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, "tenant'; DROP TABLE MRoles;--");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "valid-tenant")
        ], "test"));

        TenantResolutionMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.Invoke(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task Invoke_Returns_400_When_Path_Contains_Injection_Characters()
    {
        DefaultHttpContext context = new();
        // Path segment with traversal characters
        context.Request.Path = "/../../etc/passwd";
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "valid-tenant")
        ], "test"));

        TenantResolutionMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.Invoke(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task Invoke_Accepts_Valid_Tenant_Id_With_Dots_Hyphens()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, "org-123.prod");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "org-123.prod")
        ], "test"));

        bool nextCalled = false;
        TenantResolutionMiddleware middleware = new(async _ =>
        {
            nextCalled = true;
            await Task.CompletedTask;
        });

        await middleware.Invoke(context);

        nextCalled.Should().BeTrue();
    }

    [Fact]
    public async Task Invoke_Returns_400_When_Tenant_Id_Exceeds_64_Chars()
    {
        // 65 alphanumeric characters — exceeds max of 64
        string longId = new('a', 65);
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, longId);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, longId)
        ], "test"));

        TenantResolutionMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.Invoke(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task Invoke_Returns_401_When_Tenant_Claim_Is_Missing()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, "tenant-header");
        context.User = new ClaimsPrincipal(new ClaimsIdentity([], "test"));

        bool nextCalled = false;
        TenantResolutionMiddleware middleware = new(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        Muonroi.Tenancy.Core.TenantContext.CurrentTenantId.Should().BeNull();
    }

    [Fact]
    public async Task Invoke_Returns_401_When_Tenant_Claim_Is_Whitespace()
    {
        DefaultHttpContext context = new();
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "   ")
        ], "test"));

        bool nextCalled = false;
        TenantResolutionMiddleware middleware = new(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task Invoke_Falls_Back_To_Claim_When_No_Header_Path_Or_Subdomain()
    {
        DefaultHttpContext context = new();
        context.Request.Path = "/";
        context.Request.Host = new HostString("example.com");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "tenant-claim")
        ], "test"));

        string? captured = null;
        TenantResolutionMiddleware middleware = new(_ =>
        {
            captured = Muonroi.Tenancy.Core.TenantContext.CurrentTenantId;
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        captured.Should().Be("tenant-claim");
        Muonroi.Tenancy.Core.TenantContext.CurrentTenantId.Should().BeNull();
    }

    [Fact]
    public async Task Invoke_Uses_Subdomain_When_Header_And_Path_Are_Missing()
    {
        DefaultHttpContext context = new();
        context.Request.Host = new HostString("tenant-sub.example.com");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "tenant-sub")
        ], "test"));

        string? captured = null;
        TenantResolutionMiddleware middleware = new(_ =>
        {
            captured = Muonroi.Tenancy.Core.TenantContext.CurrentTenantId;
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        captured.Should().Be("tenant-sub");
        Muonroi.Tenancy.Core.TenantContext.CurrentTenantId.Should().BeNull();
    }

    [Fact]
    public async Task Invoke_Returns_400_When_Subdomain_Is_Invalid()
    {
        DefaultHttpContext context = new();
        context.Request.Host = new HostString("-bad-sub.example.com");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "valid-tenant")
        ], "test"));

        bool nextCalled = false;
        TenantResolutionMiddleware middleware = new(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task Invoke_Returns_400_When_Subdomain_First_Segment_Is_Empty()
    {
        DefaultHttpContext context = new();
        context.Request.Host = new HostString(".example.com");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "valid-tenant")
        ], "test"));

        bool nextCalled = false;
        TenantResolutionMiddleware middleware = new(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task Invoke_Sets_Activity_Tag_And_Baggage_When_Activity_Is_Active()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, "tenant-act");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "tenant-act")
        ], "test"));

        using Activity activity = new("tenant-resolution-test");
        activity.Start();

        object? capturedTag = null;
        string? capturedBaggage = null;

        TenantResolutionMiddleware middleware = new(_ =>
        {
            capturedTag = Activity.Current?.GetTagItem("tenant.id");
            capturedBaggage = Activity.Current?.GetBaggageItem("tenant.id");
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        capturedTag.Should().Be("tenant-act");
        capturedBaggage.Should().Be("tenant-act");
        Muonroi.Tenancy.Core.TenantContext.CurrentTenantId.Should().BeNull();
    }

    [Fact]
    public async Task Invoke_Clears_TenantContext_When_Next_Throws()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, "tenant-err");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "tenant-err")
        ], "test"));

        TenantResolutionMiddleware middleware = new(_ => throw new InvalidOperationException("boom"));

        Func<Task> act = () => middleware.Invoke(context);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        Muonroi.Tenancy.Core.TenantContext.CurrentTenantId.Should().BeNull();
    }

    [Fact]
    public async Task Invoke_Ignores_Whitespace_Header_And_Root_Path_And_Uses_Subdomain()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, "   ");
        context.Request.Path = "/";
        context.Request.Host = new HostString("sub1.example.com");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "sub1")
        ], "test"));

        string? captured = null;
        TenantResolutionMiddleware middleware = new(_ =>
        {
            captured = Muonroi.Tenancy.Core.TenantContext.CurrentTenantId;
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        captured.Should().Be("sub1");
    }

    [Theory]
    [InlineData("a")]
    [InlineData("Z")]
    [InlineData("0")]
    [InlineData("A9_b.c-0")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Invoke_Accepts_Valid_Boundary_Tenant_Ids(string tenantId)
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, tenantId);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, tenantId)
        ], "test"));

        string? captured = null;
        TenantResolutionMiddleware middleware = new(_ =>
        {
            captured = Muonroi.Tenancy.Core.TenantContext.CurrentTenantId;
            return Task.CompletedTask;
        });

        await middleware.Invoke(context);

        captured.Should().Be(tenantId);
    }

    [Theory]
    [InlineData("-leading-hyphen")]
    [InlineData(".leading-dot")]
    [InlineData("_leading-underscore")]
    [InlineData("bad$char")]
    [InlineData("bad space")]
    public async Task Invoke_Returns_400_For_Invalid_Header_Formats(string invalidTenantId)
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, invalidTenantId);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimConstants.TenantId, "valid-tenant")
        ], "test"));

        TenantResolutionMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.Invoke(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }
}
