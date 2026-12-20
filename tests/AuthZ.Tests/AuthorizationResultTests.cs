using FluentAssertions;

namespace Muonroi.AuthZ.Tests;

public class AuthorizationResultTests
{
    [Fact]
    public void Allow_CreatesAuthorizedResultWithNoDeniedReason()
    {
        AuthorizationResult result = AuthorizationResult.Allow();

        result.IsAuthorized.Should().BeTrue();
        result.DeniedReason.Should().BeNull();
    }

    [Fact]
    public void Deny_CreatesUnauthorizedResultWithReason()
    {
        AuthorizationResult result = AuthorizationResult.Deny("Insufficient permissions");

        result.IsAuthorized.Should().BeFalse();
        result.DeniedReason.Should().Be("Insufficient permissions");
    }

    [Fact]
    public void MuonroiAuthorizationRequirement_StoresResourceAndAction()
    {
        MuonroiAuthorizationRequirement requirement = new("orders", "approve");

        requirement.Resource.Should().Be("orders");
        requirement.Action.Should().Be("approve");
    }

    [Fact]
    public void AuthorizationRuleContext_DefaultAndInitializedProperties_WorkAsExpected()
    {
        AuthorizationRuleContext defaultContext = new();
        defaultContext.UserId.Should().BeEmpty();
        defaultContext.TenantId.Should().BeEmpty();
        defaultContext.Resource.Should().BeEmpty();
        defaultContext.Action.Should().BeEmpty();
        defaultContext.Roles.Should().BeEmpty();
        defaultContext.Claims.Should().BeEmpty();
        defaultContext.IsHalted.Should().BeFalse();

        AuthorizationRuleContext populated = new()
        {
            UserId = "u-1",
            TenantId = "t-1",
            Resource = "invoices",
            Action = "read",
            Roles = ["admin", "auditor"],
            Claims = new Dictionary<string, object?> { ["department"] = "finance" }
        };

        populated.UserId.Should().Be("u-1");
        populated.TenantId.Should().Be("t-1");
        populated.Resource.Should().Be("invoices");
        populated.Action.Should().Be("read");
        populated.Roles.Should().BeEquivalentTo(["admin", "auditor"]);
        populated.Claims.Should().ContainKey("department").WhoseValue.Should().Be("finance");
    }
}
