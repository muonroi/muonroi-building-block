namespace Muonroi.Core.Tests;

public class UnspecifiedClockProviderTests
{
    [Fact]
    public void Now_Returns_Current_Local_Time()
    {
        UnspecifiedClockProvider provider = ClockProviders.Unspecified;
        DateTime before = DateTime.Now.AddSeconds(-1);
        DateTime value = provider.Now;
        DateTime after = DateTime.Now.AddSeconds(1);

        Assert.InRange(value, before, after);
        Assert.Equal(DateTimeKind.Local, value.Kind);
        Assert.Equal(DateTimeKind.Unspecified, provider.Kind);
    }

    [Fact]
    public void UtcNow_Returns_Current_Utc_Time()
    {
        UnspecifiedClockProvider provider = ClockProviders.Unspecified;
        DateTime before = DateTime.UtcNow.AddSeconds(-1);
        DateTime value = provider.UtcNow;
        DateTime after = DateTime.UtcNow.AddSeconds(1);

        Assert.InRange(value, before, after);
        Assert.Equal(DateTimeKind.Utc, value.Kind);
    }

    [Fact]
    public void Kind_Returns_Unspecified()
    {
        Assert.Equal(DateTimeKind.Unspecified, ClockProviders.Unspecified.Kind);
    }

    [Fact]
    public void SupportsMultipleTimezone_Is_False()
    {
        Assert.False(ClockProviders.Unspecified.SupportsMultipleTimezone);
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Normalize_Returns_Same_Value(DateTimeKind kind)
    {
        DateTime value = new(2024, 1, 1, 0, 0, 0, kind);

        DateTime result = ClockProviders.Unspecified.Normalize(value);

        Assert.Equal(value, result);
        Assert.Equal(kind, result.Kind);
    }
}
