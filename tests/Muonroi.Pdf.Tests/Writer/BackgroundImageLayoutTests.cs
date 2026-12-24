using Muonroi.Pdf.Internal.Layout.Geometry;

namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// CSS Backgrounds 3 placement of a background image inside its padding box. The signature
/// case mirrors the TCIS <c>.siged-container</c> rule: a 75px-wide check mark pinned
/// <c>right 8px center</c>, <c>no-repeat</c> — before the fix the image was stretched across
/// the whole box (or, for a leading <c>url(</c>, not drawn at all).
/// </summary>
public sealed class BackgroundImageLayoutTests
{
    private static readonly Rect Area = new(100f, 200f, 300f, 60f);

    [Fact]
    public void Signature_RightOffsetCenter_NoRepeat_SizedByWidth()
    {
        var tiles = BackgroundImageLayout.Tiles(Area, naturalWidth: 56.25f, naturalHeight: 56.25f,
            size: "75px auto", position: "right 8px center", repeat: "no-repeat");

        tiles.Should().ContainSingle();
        Rect t = tiles[0];
        t.Width.Should().BeApproximately(56.25f, 0.01f, "75px = 56.25pt");
        t.Height.Should().BeApproximately(56.25f, 0.01f, "auto height keeps the 1:1 ratio");
        t.X.Should().BeApproximately(100f + 300f - 56.25f - 6f, 0.01f, "8px (6pt) from the right edge");
        t.Y.Should().BeApproximately(200f + (60f - 56.25f) / 2f, 0.01f, "vertically centred");
    }

    [Fact]
    public void DefaultsToIntrinsicSize_TopLeft_Tiled()
    {
        var tiles = BackgroundImageLayout.Tiles(Area, naturalWidth: 100f, naturalHeight: 30f,
            size: null, position: null, repeat: null);

        tiles.Should().HaveCount(3 * 2, "a 100x30 tile covers 300x60 three times across, twice down");
        tiles[0].X.Should().Be(100f);
        tiles[0].Y.Should().Be(200f);
    }

    [Theory]
    [InlineData("contain", 60f, 60f)]
    [InlineData("cover", 300f, 300f)]
    [InlineData("50% 100%", 150f, 60f)]
    public void Size_Keywords_And_Percentages(string size, float expectedW, float expectedH)
    {
        var tiles = BackgroundImageLayout.Tiles(Area, 10f, 10f, size, "center", "no-repeat");

        tiles.Should().ContainSingle();
        tiles[0].Width.Should().BeApproximately(expectedW, 0.01f);
        tiles[0].Height.Should().BeApproximately(expectedH, 0.01f);
    }

    [Theory]
    [InlineData("center", 100f + 145f, 200f + 25f)]
    [InlineData("bottom right", 100f + 290f, 200f + 50f)]
    [InlineData("100% 0%", 100f + 290f, 200f)]
    [InlineData("10px 5px", 100f + 7.5f, 200f + 3.75f)]
    public void Position_Keywords_Lengths_Percentages(string position, float expectedX, float expectedY)
    {
        var tiles = BackgroundImageLayout.Tiles(Area, 10f, 10f, null, position, "no-repeat");

        tiles.Should().ContainSingle();
        tiles[0].X.Should().BeApproximately(expectedX, 0.01f);
        tiles[0].Y.Should().BeApproximately(expectedY, 0.01f);
    }

    [Fact]
    public void TinyPatternOverLargeArea_PaintsOneStretchedCopy()
    {
        var tiles = BackgroundImageLayout.Tiles(Area, 0.75f, 0.75f, null, null, null);

        tiles.Should().ContainSingle().Which.Should().Be(Area);
    }

    [Fact]
    public void RepeatX_TilesOneRowOnly()
    {
        var tiles = BackgroundImageLayout.Tiles(Area, 100f, 30f, null, null, "repeat-x");

        tiles.Should().HaveCount(3);
        tiles.Select(t => t.Y).Distinct().Should().ContainSingle();
    }
}
