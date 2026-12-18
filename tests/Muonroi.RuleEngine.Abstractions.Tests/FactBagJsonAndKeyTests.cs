using System.Text.Json;

namespace Muonroi.RuleEngine.Abstractions.Tests;

public class FactBagJsonAndKeyTests
{
    [Fact]
    public void Get_JsonElement_Number_ConvertsToIntLongDoubleDecimal()
    {
        var bag = new FactBag();
        using var intDoc = JsonDocument.Parse("42");
        using var longDoc = JsonDocument.Parse("9000000000");
        using var doubleDoc = JsonDocument.Parse("3.14");
        using var decimalDoc = JsonDocument.Parse("123.45");

        bag.Set("intVal", intDoc.RootElement.Clone());
        bag.Set("longVal", longDoc.RootElement.Clone());
        bag.Set("doubleVal", doubleDoc.RootElement.Clone());
        bag.Set("decimalVal", decimalDoc.RootElement.Clone());

        Assert.Equal(42, bag.Get<int>("intVal"));
        Assert.Equal(9000000000L, bag.Get<long>("longVal"));
        Assert.Equal(3.14, bag.Get<double>("doubleVal"), precision: 5);
        Assert.Equal(123.45m, bag.Get<decimal>("decimalVal"));
    }

    [Fact]
    public void Get_JsonElement_StringAndBooleans_ConvertCorrectly()
    {
        var bag = new FactBag();
        using var strDoc = JsonDocument.Parse("\"hello\"");
        using var trueDoc = JsonDocument.Parse("true");
        using var falseDoc = JsonDocument.Parse("false");

        bag.Set("str", strDoc.RootElement.Clone());
        bag.Set("t", trueDoc.RootElement.Clone());
        bag.Set("f", falseDoc.RootElement.Clone());

        Assert.Equal("hello", bag.Get<string>("str"));
        Assert.True(bag.Get<bool>("t"));
        Assert.False(bag.Get<bool>("f"));
    }

    [Fact]
    public void Get_JsonElement_UnsupportedKindsOrMismatchedTargetType_ReturnsDefault()
    {
        var bag = new FactBag();
        using var objDoc = JsonDocument.Parse("{\"a\":1}");
        using var arrDoc = JsonDocument.Parse("[1,2]");
        using var nullDoc = JsonDocument.Parse("null");
        using var strDoc = JsonDocument.Parse("\"text\"");
        using var numDoc = JsonDocument.Parse("10");
        using var boolDoc = JsonDocument.Parse("true");

        bag.Set("obj", objDoc.RootElement.Clone());
        bag.Set("arr", arrDoc.RootElement.Clone());
        bag.Set("nil", nullDoc.RootElement.Clone());
        bag.Set("str", strDoc.RootElement.Clone());
        bag.Set("num", numDoc.RootElement.Clone());
        bag.Set("bool", boolDoc.RootElement.Clone());

        Assert.Null(bag.Get<string>("obj"));
        Assert.Equal(0, bag.Get<int>("arr"));
        Assert.Null(bag.Get<string>("nil"));
        Assert.Equal(0, bag.Get<int>("str"));
        Assert.Equal((short)0, bag.Get<short>("num"));
        Assert.Null(bag.Get<string>("bool"));
    }

    [Fact]
    public void Get_JsonElement_NumberConversionThrows_CatchesAndReturnsDefault()
    {
        var bag = new FactBag();
        using var overflowDoc = JsonDocument.Parse("99999999999999999999999999999999");
        using var fracDoc = JsonDocument.Parse("12.75");

        bag.Set("overflow", overflowDoc.RootElement.Clone());
        bag.Set("frac", fracDoc.RootElement.Clone());

        Assert.Equal(0, bag.Get<int>("overflow"));
        Assert.Equal(0L, bag.Get<long>("overflow"));
        Assert.Equal(0m, bag.Get<decimal>("overflow"));
        Assert.Equal(0, bag.Get<int>("frac"));
    }

    [Fact]
    public void FactKey_ImplicitConversionAndToString_ReturnUnderlyingKey()
    {
        var key = new FactKey<string>("mapped.BookingNo");
        string raw = key;

        Assert.Equal("mapped.BookingNo", key.Key);
        Assert.Equal("mapped.BookingNo", raw);
        Assert.Equal("mapped.BookingNo", key.ToString());
        Assert.Equal(new FactKey<string>("mapped.BookingNo"), key);
    }

    [Fact]
    public void FactKeyExtensions_SetGetTryGetRemove_WorkWithTypedKey()
    {
        var bag = new FactBag();
        var bookingKey = new FactKey<string>("order.booking");
        var amountKey = new FactKey<int>("order.amount");

        FactKeyExtensions.Set(bag, bookingKey, "BK-001");
        FactKeyExtensions.Set(bag, amountKey, 250);

        Assert.Equal("BK-001", FactKeyExtensions.Get(bag, bookingKey));
        Assert.Equal(250, bag.Get(amountKey));

        Assert.True(FactKeyExtensions.TryGet(bag, bookingKey, out string? booking));
        Assert.Equal("BK-001", booking);

        Assert.True(FactKeyExtensions.Remove(bag, bookingKey));
        Assert.False(FactKeyExtensions.Remove(bag, bookingKey));
        Assert.False(FactKeyExtensions.TryGet(bag, bookingKey, out string? missing));
        Assert.Null(missing);
        Assert.Null(FactKeyExtensions.Get(bag, bookingKey));
    }
}
