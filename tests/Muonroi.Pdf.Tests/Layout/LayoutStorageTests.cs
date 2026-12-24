namespace Muonroi.Pdf.Tests.Layout;

public sealed class LayoutStorageTests
{
    [Fact]
    public void OptionalPropertiesAndChildrenAreLocalToEachBox()
    {
        var first = new TableCellBox { FlexGrow = 0, Order = 3, GridRowRaw = "span 2", Position = "relative" };
        var second = new TableCellBox();
        first.Children.Add(new InlineBox { Text = "first" });
        second.Children.Should().BeEmpty();
        second.FlexGrow.Should().BeNull();
        second.Order.Should().BeNull();
        second.GridRowRaw.Should().BeNull();
        second.Position.Should().BeNull();
        second.BackgroundImageNaturalHeight.Should().Be(0);
        second.BackgroundImageNaturalHeight = 10;
        first.BackgroundImageNaturalHeight.Should().Be(0);
        first.FlexGrow.Should().Be(0);
        first.GridRowRaw.Should().Be("span 2");
        first.Order = null;
        first.Order.Should().BeNull();
        first.Position.Should().Be("relative");
    }

    [Fact]
    public void LazyCollectionsOnlyShareExplicitlyPassedParentLists()
    {
        var parent = new LayoutContext();
        var cell = new LayoutContext { TableHeaders = parent.TableHeaders, RepeatRows = parent.RepeatRows };
        cell.TableHeaders.Should().BeSameAs(parent.TableHeaders);
        cell.RepeatRows.Should().BeSameAs(parent.RepeatRows);
        cell.Exclusions.Should().NotBeSameAs(parent.Exclusions);
        var other = new LayoutContext();
        other.RepeatRows.Should().NotBeSameAs(cell.RepeatRows);
        other.TableHeaders.Should().NotBeSameAs(cell.TableHeaders);
    }
}
