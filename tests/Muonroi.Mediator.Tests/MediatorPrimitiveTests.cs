namespace Muonroi.Mediator.Tests;

using MForbiddenException = Muonroi.Mediator.Exceptions.MForbiddenException;
using MUnauthorizedException = Muonroi.Mediator.Exceptions.MUnauthorizedException;

public sealed class MediatorPrimitiveTests
{
    [Fact]
    public void MUnauthorizedException_DefaultConstructor_UsesExpectedMessage()
    {
        MUnauthorizedException exception = new();

        exception.Message.Should().Be("Request requires an authenticated tenant context.");
    }

    [Fact]
    public void MUnauthorizedException_CustomConstructor_UsesCustomMessage()
    {
        MUnauthorizedException exception = new("custom");

        exception.Message.Should().Be("custom");
    }

    [Fact]
    public void MForbiddenException_ExposesRequiredRolesAndPermissions()
    {
        MForbiddenException both = new(["Admin"], ["orders.write"]);
        both.RequiredRoles.Should().Equal("Admin");
        both.RequiredPermissions.Should().Equal("orders.write");
        both.Message.Should().Contain("roles: [Admin]").And.Contain("permissions: [orders.write]");

        MForbiddenException rolesOnly = new(["Manager"], []);
        rolesOnly.RequiredRoles.Should().Equal("Manager");
        rolesOnly.RequiredPermissions.Should().BeEmpty();
        rolesOnly.Message.Should().Contain("roles: [Manager]").And.NotContain("permissions:");

        MForbiddenException permsOnly = new([], ["orders.read"]);
        permsOnly.RequiredRoles.Should().BeEmpty();
        permsOnly.RequiredPermissions.Should().Equal("orders.read");
        permsOnly.Message.Should().Contain("permissions: [orders.read]").And.NotContain("roles:");
    }

    [Fact]
    public void MRuleViolationException_ExposesRuleCodeAndErrors()
    {
        MRuleViolationException ex = new("RULE_01", ["err1", "err2"]);

        ex.RuleCode.Should().Be("RULE_01");
        ex.Errors.Should().Equal("err1", "err2");
        ex.Message.Should().Contain("RULE_01").And.Contain("err1; err2");
    }

    [Fact]
    public void IMRuleRequest_DefaultRuleExecutionMode_IsAllOrNothing()
    {
        IMRuleRequest<string, DefaultRuleCtx> request = new DefaultModeRuleRequest();

        request.RuleExecutionMode.Should().Be(ExecutionMode.AllOrNothing);
        request.BuildRuleContext().Should().NotBeNull();
    }

    private sealed class DefaultRuleCtx : IRuleContext
    {
        public void HaltGroup() { }
    }

    private sealed class DefaultModeRuleRequest : IMRuleRequest<string, DefaultRuleCtx>
    {
        public DefaultRuleCtx BuildRuleContext() => new();
    }
}
