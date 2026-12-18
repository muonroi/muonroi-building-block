namespace Muonroi.Core.Tests;

public class MGenericTypeExtensionsTests
{
    [Fact]
    public void GetGenericTypeName_NonGeneric_Type_Returns_TypeName()
    {
        typeof(string).GetGenericTypeName().Should().Be("String");
        typeof(int).GetGenericTypeName().Should().Be("Int32");
    }

    [Fact]
    public void GetGenericTypeName_Generic_Type_Returns_Formatted_Name()
    {
        typeof(List<int>).GetGenericTypeName().Should().Be("List<Int32>");
        typeof(Dictionary<string, int>).GetGenericTypeName().Should().Be("Dictionary<String,Int32>");
    }

    [Fact]
    public void GetGenericTypeName_Object_Overload_Returns_Formatted_Name()
    {
        "hello".GetGenericTypeName().Should().Be("String");
        new List<string>().GetGenericTypeName().Should().Be("List<String>");
        new Dictionary<string, DateTime>().GetGenericTypeName().Should().Be("Dictionary<String,DateTime>");
    }
}
