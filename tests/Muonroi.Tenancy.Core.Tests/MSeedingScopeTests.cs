namespace Muonroi.Tenancy.Core.Tests;

public class MSeedingScopeTests
{
    [Fact]
    public void Constructor_Enables_AllowCrossTenantAccess_And_Dispose_Restores_False()
    {
        TenantContext.AllowCrossTenantAccess = false;

        using (new MSeedingScope())
        {
            TenantContext.AllowCrossTenantAccess.Should().BeTrue();
        }

        TenantContext.AllowCrossTenantAccess.Should().BeFalse();
    }

    [Fact]
    public void Nested_Scope_Restores_Previous_True_Value()
    {
        TenantContext.AllowCrossTenantAccess = false;

        using (new MSeedingScope())
        {
            TenantContext.AllowCrossTenantAccess.Should().BeTrue();

            using (new MSeedingScope())
            {
                TenantContext.AllowCrossTenantAccess.Should().BeTrue();
            }

            TenantContext.AllowCrossTenantAccess.Should().BeTrue();
        }

        TenantContext.AllowCrossTenantAccess.Should().BeFalse();
    }

    [Fact]
    public void Dispose_Called_Multiple_Times_Is_Idempotent()
    {
        TenantContext.AllowCrossTenantAccess = false;

        MSeedingScope scope = new();
        TenantContext.AllowCrossTenantAccess.Should().BeTrue();

        scope.Dispose();
        TenantContext.AllowCrossTenantAccess.Should().BeFalse();

        // Change state externally and ensure second Dispose does not overwrite it.
        TenantContext.AllowCrossTenantAccess = true;
        scope.Dispose();
        TenantContext.AllowCrossTenantAccess.Should().BeTrue();

        // Reset clean state
        TenantContext.AllowCrossTenantAccess = false;
    }
}
