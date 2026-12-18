using Muonroi.Templating.Abstractions;

namespace Muonroi.RuleEngine.Runtime.Tests;

public class ScribanTemplatingTests
{
    private sealed class CustomFunctionProvider : IScribanFunctionProvider
    {
        public void Register(ScriptObject scriptObject)
        {
            scriptObject.Import("shout", new Func<string, string>(s => s.ToUpperInvariant() + "!"));
        }
    }

    private sealed class DeepPoco
    {
        public string Name { get; set; } = string.Empty;
        public int Count { get; set; }
        public bool Flag { get; set; }
        public long BigNum { get; set; }
        public float FloatVal { get; set; }
        public double DoubleVal { get; set; }
        public decimal DecimalVal { get; set; }
        public string? NullableProp { get; set; }
        public JsonElement JsonProp { get; set; }
        public IDictionary<string, object?>? DictProp { get; set; }
        public IReadOnlyDictionary<string, object?>? RoDictProp { get; set; }
        public IEnumerable<object?>? ListProp { get; set; }
        public DeepPoco? Child { get; set; }
        public string ThrowingProp => throw new InvalidOperationException("Inaccessible property");
    }

    private sealed class ReadOnlyOnlyDict : IReadOnlyDictionary<string, object?>
    {
        private readonly Dictionary<string, object?> _inner;

        public ReadOnlyOnlyDict(Dictionary<string, object?> inner) => _inner = inner;

        public object? this[string key] => _inner[key];
        public IEnumerable<string> Keys => _inner.Keys;
        public IEnumerable<object?> Values => _inner.Values;
        public int Count => _inner.Count;
        public bool ContainsKey(string key) => _inner.ContainsKey(key);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _inner.GetEnumerator();
        public bool TryGetValue(string key, out object? value) => _inner.TryGetValue(key, out value);
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _inner.GetEnumerator();
    }

    [Fact]
    public void AddScribanTemplating_RegistersITemplateEngineAsSingleton()
    {
        ServiceCollection services = new();
        IServiceCollection returned = services.AddScribanTemplating();

        returned.Should().BeSameAs(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        ITemplateEngine engine1 = provider.GetRequiredService<ITemplateEngine>();
        ITemplateEngine engine2 = provider.GetRequiredService<ITemplateEngine>();
        engine1.Should().BeOfType<ScribanTemplateEngine>();
        engine1.Should().BeSameAs(engine2);
    }

    [Fact]
    public async Task RenderAsync_WithParseError_ThrowsMException()
    {
        ScribanTemplateEngine engine = new();
        Func<Task> act = () => engine.RenderAsync("{{ if unclosed", new Dictionary<string, object?>());
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task RenderAsync_WithCustomFunctionProviders_InvokesRegisteredFunctions()
    {
        ScribanTemplateEngine engine = new([new CustomFunctionProvider()]);
        string result = await engine.RenderAsync(
            "{{ shout name }}",
            new Dictionary<string, object?> { ["Name"] = "world" });

        result.Should().Be("WORLD!");
    }

    [Fact]
    public void Render_Sync_RendersTemplate()
    {
        ScribanTemplateEngine engine = new();
        string result = engine.Render(
            "Hello {{ user.firstName }} {{ user.lastName }}!",
            new Dictionary<string, object?>
            {
                ["User.firstName"] = "Jane",
                ["user.lastName"] = "Doe"
            });

        result.Should().Be("Hello Jane Doe!");
    }

    [Fact]
    public async Task RenderAsync_DottedKeysAndInternalKeysAndPrimitives_WorkCorrectly()
    {
        ScribanTemplateEngine engine = new();
        Dictionary<string, object?> vars = new()
        {
            ["container.inner.totalCount"] = 42,
            ["container.inner.label"] = "items",
            ["__internal.key"] = "hidden",
            ["NullVal"] = null,
            ["BoolVal"] = true,
            ["IntVal"] = 7,
            ["LongVal"] = 100L,
            ["FloatVal"] = 1.5f,
            ["DoubleVal"] = 2.5d,
            ["DecVal"] = 3.25m,
            ["StrVal"] = "abc"
        };

        string template = "{{ container.inner.totalCount }}-{{ container.inner.label }}-{{ boolval }}-{{ intval }}-{{ longval }}-{{ floatval }}-{{ doubleval }}-{{ decval }}-{{ strval }}-{{ nullval == null }}";
        string rendered = await engine.RenderAsync(template, vars);

        rendered.Should().Be("42-items-true-7-100-1.5-2.5-3.25-abc-true");
    }

    [Fact]
    public async Task RenderAsync_JsonElementVariants_ConvertedProperly()
    {
        using JsonDocument doc = JsonDocument.Parse(
            """
            {
              "str": "hello",
              "intNum": 123,
              "dblNum": 12.75,
              "t": true,
              "f": false,
              "n": null,
              "arr": [1, "two", true, false, null, {"nested": 9}],
              "obj": {"camelKey": "val"}
            }
            """);

        ScribanTemplateEngine engine = new();
        Dictionary<string, object?> vars = new()
        {
            ["data"] = doc.RootElement.Clone(),
            ["undef"] = default(JsonElement)
        };

        string template = "{{ data.str }}|{{ data.intNum }}|{{ data.dblNum }}|{{ data.t }}|{{ data.f }}|{{ data.n == null }}|{{ data.arr[0] }},{{ data.arr[1] }},{{ data.arr[5].nested }}|{{ data.obj.camelKey }}|{{ undef == null }}";
        string rendered = await engine.RenderAsync(template, vars);

        rendered.Should().Be("hello|123|12.75|true|false|true|1,two,9|val|true");
    }

    [Fact]
    public async Task RenderAsync_DictionariesReadOnlyDictionariesListsAndNestedPocos_ConvertedProperly()
    {
        using JsonDocument jsonDoc = JsonDocument.Parse("\"embedded\"");

        DeepPoco level4 = new() { Name = "L4" };
        DeepPoco level3 = new() { Name = "L3", Child = level4 };
        DeepPoco level2 = new() { Name = "L2", Child = level3 };
        DeepPoco level1 = new()
        {
            Name = "L1",
            Count = 5,
            Flag = true,
            BigNum = 99L,
            FloatVal = 1.25f,
            DoubleVal = 2.75d,
            DecimalVal = 9.5m,
            NullableProp = null,
            JsonProp = jsonDoc.RootElement.Clone(),
            DictProp = new Dictionary<string, object?> { ["k"] = "v" },
            RoDictProp = new ReadOnlyOnlyDict(new Dictionary<string, object?> { ["rk"] = "rv" }),
            ListProp = new object?[] { "a", 2 },
            Child = level2
        };

        Dictionary<string, object?> vars = new()
        {
            ["dict"] = new Dictionary<string, object?> { ["myKey"] = "dictVal" },
            ["rodict"] = new ReadOnlyOnlyDict(new Dictionary<string, object?> { ["roKey"] = "roVal" }),
            ["items"] = new List<object?> { "first", "second" },
            ["poco"] = level1
        };

        ScribanTemplateEngine engine = new();
        string template = "{{ dict.myKey }}|{{ rodict.roKey }}|{{ items[0] }},{{ items[1] }}|{{ poco.name }}|{{ poco.count }}|{{ poco.flag }}|{{ poco.bignum }}|{{ poco.jsonprop }}|{{ poco.dictprop.k }}|{{ poco.rodictprop.rk }}|{{ poco.listprop[0] }}|{{ poco.child.name }}|{{ poco.child.child.name }}|{{ poco.child.child.child.name }}";
        string rendered = await engine.RenderAsync(template, vars);

        rendered.Should().Contain("dictVal|roVal|first,second|L1|5|true|99|embedded|v|rv|a|L2|L3|");
    }
}
