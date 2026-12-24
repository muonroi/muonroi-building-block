using System.Reflection;
using FluentAssertions;
using Muonroi.Mapper;
using Muonroi.Mapper.Mapper;

namespace Muonroi.Mapper.SourceGenerators.Tests;

public partial class MapperSourceGeneratorTests
{
    private readonly SampleOrderMapper _mapper = new();

    [Fact]
    public void MuonroiMapperAssembly_ShouldHaveZeroThirdPartyAndZeroNonMapperMuonroiReferences()
    {
        Assembly mapperAssembly = typeof(SimpleMapper).Assembly;
        string[] referencedNames = mapperAssembly
            .GetReferencedAssemblies()
            .Select(static a => a.Name ?? string.Empty)
            .ToArray();

        referencedNames.Should().NotContain(
            static name => name.StartsWith("Muonroi.", StringComparison.OrdinalIgnoreCase),
            "Muonroi.Mapper must have zero dependencies on other Muonroi.* assemblies");

        referencedNames.Should().OnlyContain(
            static name =>
                name == "System"
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name == "Microsoft.Extensions.DependencyInjection.Abstractions"
                || name == "netstandard"
                || name == "mscorlib",
            "Muonroi.Mapper must have zero third-party dependencies");
    }

    [Fact]
    public void FlatDtoMapping_ShouldMapMatchingAndCaseInsensitiveProperties()
    {
        Guid id = Guid.NewGuid();
        CustomerSource source = new()
        {
            Id = id,
            FullName = "Ada Lovelace",
            Email = "ada@example.com",
            age = 36,
            IsActive = true,
            SecretToken = "must-not-copy"
        };

        CustomerDto dto = _mapper.Map(source);

        dto.Id.Should().Be(id);
        dto.DisplayName.Should().Be("Ada Lovelace");
        dto.Email.Should().Be("ada@example.com");
        dto.Age.Should().Be(36);
        dto.IsActive.Should().BeTrue();
        dto.SecretToken.Should().Be("untouched-default");
    }

    [Fact]
    public void MapPropertyAndMapIgnore_ShouldHonorExplicitOverridesAndExclusions()
    {
        CustomerSource source = new()
        {
            Id = Guid.NewGuid(),
            FullName = "Grace Hopper",
            Email = "grace@example.com",
            SecretToken = "top-secret"
        };

        CustomerDto dto = _mapper.Map(source);

        dto.DisplayName.Should().Be("Grace Hopper");
        dto.SecretToken.Should().Be("untouched-default");
    }

    [Fact]
    public void NestedObjectMapping_ShouldMapNonNullAndNullNestedObjects()
    {
        OrderSource withBilling = new()
        {
            OrderNumber = "ORD-1001",
            ShippingAddress = new AddressSource { Street = "123 Main St", City = "Hanoi", ZipCode = "100000" },
            BillingAddress = new AddressSource { Street = "456 Billing Ave", City = "HCMC", ZipCode = "700000" },
            Status = SampleOrderStatus.Shipped,
            StatusCode = SampleOrderStatus.Shipped
        };

        OrderDto dtoWithBilling = _mapper.Map(withBilling);

        dtoWithBilling.ShippingAddress.Should().NotBeNull();
        dtoWithBilling.ShippingAddress.Street.Should().Be("123 Main St");
        dtoWithBilling.ShippingAddress.City.Should().Be("Hanoi");
        dtoWithBilling.ShippingAddress.ZipCode.Should().Be("100000");

        dtoWithBilling.BillingAddress.Should().NotBeNull();
        dtoWithBilling.BillingAddress!.Street.Should().Be("456 Billing Ave");
        dtoWithBilling.BillingAddress.City.Should().Be("HCMC");

        OrderSource withoutBilling = new()
        {
            OrderNumber = "ORD-1002",
            ShippingAddress = new AddressSource { Street = "789 Oak Rd", City = "Da Nang", ZipCode = "550000" },
            BillingAddress = null,
            Status = SampleOrderStatus.Pending,
            StatusCode = SampleOrderStatus.Pending
        };

        OrderDto dtoWithoutBilling = _mapper.Map(withoutBilling);
        dtoWithoutBilling.BillingAddress.Should().BeNull();
    }

    [Fact]
    public void CollectionMapping_ShouldMapListReadOnlyListArrayAndEnumerable()
    {
        OrderSource source = new()
        {
            OrderNumber = "ORD-2001",
            ShippingAddress = new AddressSource { Street = "1 Way", City = "Hue", ZipCode = "530000" },
            Lines =
            [
                new OrderLineSource { Sku = "SKU-A", Quantity = 2, UnitPrice = 10.5m },
                new OrderLineSource { Sku = "SKU-B", Quantity = 5, UnitPrice = 3.25m }
            ],
            ReadOnlyLines =
            [
                new OrderLineSource { Sku = "SKU-RO", Quantity = 1, UnitPrice = 99.0m }
            ],
            ArrayLines =
            [
                new OrderLineSource { Sku = "SKU-ARR-1", Quantity = 3, UnitPrice = 7.0m },
                new OrderLineSource { Sku = "SKU-ARR-2", Quantity = 4, UnitPrice = 8.0m }
            ],
            Tags = ["priority", "fragile"]
        };

        OrderDto dto = _mapper.Map(source);

        dto.Lines.Should().HaveCount(2);
        dto.Lines[0].Sku.Should().Be("SKU-A");
        dto.Lines[0].Quantity.Should().Be(2);
        dto.Lines[0].UnitPrice.Should().Be(10.5m);
        dto.Lines[1].Sku.Should().Be("SKU-B");

        dto.ReadOnlyLines.Should().HaveCount(1);
        dto.ReadOnlyLines[0].Sku.Should().Be("SKU-RO");
        dto.ReadOnlyLines[0].UnitPrice.Should().Be(99.0m);

        dto.ArrayLines.Should().HaveCount(2);
        dto.ArrayLines[0].Sku.Should().Be("SKU-ARR-1");
        dto.ArrayLines[1].Quantity.Should().Be(4);

        dto.Tags.Should().Equal("priority", "fragile");
    }

    [Fact]
    public void EnumAndNullableValueTypeMapping_ShouldConvertCorrectly()
    {
        DateTime shippedAt = new(2026, 6, 15, 10, 30, 0, DateTimeKind.Utc);
        OrderSource withValues = new()
        {
            OrderNumber = "ORD-3001",
            ShippingAddress = new AddressSource { Street = "10 St", City = "Can Tho", ZipCode = "900000" },
            Status = SampleOrderStatus.Delivered,
            StatusCode = SampleOrderStatus.Delivered,
            DiscountPercent = 15,
            ShippedAt = shippedAt
        };

        OrderDto dtoWithValues = _mapper.Map(withValues);

        dtoWithValues.Status.Should().Be("Delivered");
        dtoWithValues.StatusCode.Should().Be((int)SampleOrderStatus.Delivered);
        dtoWithValues.DiscountPercent.Should().Be(15);
        dtoWithValues.ShippedAt.Should().Be(shippedAt);

        OrderSource withNulls = new()
        {
            OrderNumber = "ORD-3002",
            ShippingAddress = new AddressSource { Street = "11 St", City = "Can Tho", ZipCode = "900000" },
            Status = SampleOrderStatus.Pending,
            StatusCode = SampleOrderStatus.Pending,
            DiscountPercent = null,
            ShippedAt = null
        };

        OrderDto dtoWithNulls = _mapper.Map(withNulls);

        dtoWithNulls.Status.Should().Be("Pending");
        dtoWithNulls.StatusCode.Should().Be((int)SampleOrderStatus.Pending);
        dtoWithNulls.DiscountPercent.Should().Be(0);
        dtoWithNulls.ShippedAt.Should().Be(default(DateTime));
    }

    [Fact]
    public void NullSource_ShouldThrowArgumentNullException()
    {
        Action mapCustomer = () => _mapper.Map((CustomerSource)null!);
        Action mapOrder = () => _mapper.Map((OrderSource)null!);

        mapCustomer.Should().Throw<ArgumentNullException>().WithParameterName("source");
        mapOrder.Should().Throw<ArgumentNullException>().WithParameterName("source");
    }

    [Fact]
    public void NestedStaticMapperClass_ShouldGenerateAndMapCorrectly()
    {
        AddressSource source = new() { Street = "99 Nested Way", City = "Hai Phong", ZipCode = "180000" };

        AddressDto dto = NestedStaticMapper.MapAddress(source);

        dto.Street.Should().Be("99 Nested Way");
        dto.City.Should().Be("Hai Phong");
        dto.ZipCode.Should().Be("180000");
    }

    [MMapper]
    public sealed partial class NestedStaticMapper
    {
        public static partial AddressDto MapAddress(AddressSource source);
    }
}

public enum SampleOrderStatus
{
    Pending = 0,
    Processing = 1,
    Shipped = 2,
    Delivered = 3
}

public sealed class CustomerSource
{
    public Guid Id { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public int age { get; set; }
    public bool IsActive { get; set; }
    public string SecretToken { get; set; } = string.Empty;
}

public sealed class CustomerDto
{
    public Guid Id { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public int Age { get; set; }
    public bool IsActive { get; set; }

    [MMapIgnore]
    public string SecretToken { get; set; } = "untouched-default";
}

public sealed class AddressSource
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public sealed class AddressDto
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public sealed class OrderLineSource
{
    public string Sku { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

public sealed class OrderLineDto
{
    public string Sku { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

public sealed class OrderSource
{
    public string OrderNumber { get; set; } = string.Empty;
    public AddressSource ShippingAddress { get; set; } = new();
    public AddressSource? BillingAddress { get; set; }
    public List<OrderLineSource> Lines { get; set; } = [];
    public IReadOnlyList<OrderLineSource> ReadOnlyLines { get; set; } = [];
    public OrderLineSource[] ArrayLines { get; set; } = [];
    public IEnumerable<string> Tags { get; set; } = [];
    public SampleOrderStatus Status { get; set; }
    public SampleOrderStatus StatusCode { get; set; }
    public int? DiscountPercent { get; set; }
    public DateTime? ShippedAt { get; set; }
}

public sealed class OrderDto
{
    public string OrderNumber { get; set; } = string.Empty;
    public AddressDto ShippingAddress { get; set; } = new();
    public AddressDto? BillingAddress { get; set; }
    public List<OrderLineDto> Lines { get; set; } = [];
    public IReadOnlyList<OrderLineDto> ReadOnlyLines { get; set; } = [];
    public OrderLineDto[] ArrayLines { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public string Status { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public int DiscountPercent { get; set; }
    public DateTime ShippedAt { get; set; }
}

[MMapper]
public sealed partial class SampleOrderMapper
{
    [MMapProperty("FullName", "DisplayName")]
    public partial CustomerDto Map(CustomerSource source);

    public partial OrderDto Map(OrderSource source);

    public partial AddressDto Map(AddressSource source);

    public partial OrderLineDto Map(OrderLineSource source);
}
