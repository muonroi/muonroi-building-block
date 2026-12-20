namespace Muonroi.Tenancy.SiteProfile.Web.Tests.Dapper;

public class SiteColumnMapExtraTests
{
    private sealed class MinimalColumnMap : ISiteColumnMap
    {
        public string Column(string propertyName) => propertyName.ToUpperInvariant();
    }

    [Fact]
    public void ISiteColumnMap_DefaultInterfaceMembers_DelegateAndReturnDefaults()
    {
        ISiteColumnMap map = new MinimalColumnMap();

        map.Column("OrderId", "ORDERS").Should().Be("ORDERID");
        map.HasColumn("OrderId").Should().BeTrue();
        map.ExtraColumns.Should().BeEmpty();
    }

    [Fact]
    public void SiteExtraColumn_RecordProperties_ExposeAllValues()
    {
        var col = new SiteExtraColumn("TrackingRef", "TRACKING_REF", typeof(string), IsNullable: false);

        col.PropertyName.Should().Be("TrackingRef");
        col.ColumnName.Should().Be("TRACKING_REF");
        col.ClrType.Should().Be(typeof(string));
        col.IsNullable.Should().BeFalse();

        var defaultNullable = new SiteExtraColumn("Opt", "OPT", typeof(int));
        defaultNullable.IsNullable.Should().BeTrue();
    }

    [Fact]
    public void ColumnNameValidator_NullWhitespaceValidAndInvalid_BehavesAsExpected()
    {
        ColumnNameValidator.IsValidIdentifier(null).Should().BeFalse();
        ColumnNameValidator.IsValidIdentifier("").Should().BeFalse();
        ColumnNameValidator.IsValidIdentifier("   ").Should().BeFalse();
        ColumnNameValidator.IsValidIdentifier("dbo.VALID_COL_1").Should().BeTrue();
        ColumnNameValidator.IsValidIdentifier("1BAD").Should().BeFalse();
        ColumnNameValidator.IsValidIdentifier("DROP TABLE;").Should().BeFalse();

        ColumnNameValidator.EnsureValidIdentifier("VALID_COL", "Prop");
        var act = () => ColumnNameValidator.EnsureValidIdentifier("bad;col", "Prop");
        act.Should().Throw<MException>();
    }
}
