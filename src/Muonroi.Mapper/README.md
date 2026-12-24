# Muonroi.Mapper

> Standalone, zero-dependency, NativeAOT-compatible object mapper for .NET with compile-time Roslyn source generation (`[MMapper]`) and lightweight runtime expression-tree mapping (`SimpleMapper`).

[![NuGet](https://img.shields.io/nuget/v/Muonroi.Mapper.svg)](https://www.nuget.org/packages/Muonroi.Mapper/)
[![License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

## Highlights

- **Zero Third-Party Dependencies**: References only `Microsoft.Extensions.DependencyInjection.Abstractions` and the .NET BCL.
- **NativeAOT Compile-Time Mapping**: Pair with `Muonroi.Mapper.SourceGenerators` and decorate a `partial` class with `[MMapper]` to generate zero-reflection, zero-LINQ mapping methods at build time.
- **Explicit Overrides & Ignores**: Use `[MMapProperty("SourceProp", "TargetProp")]` for renamed properties and `[MMapIgnore]` to exclude destination properties.
- **Nested Objects, Collections & Enums**: Automatically wires nested `partial` mapping methods on the same `[MMapper]` class, maps `List<T>`, `IReadOnlyList<T>`, `IEnumerable<T>`, and `T[]`, converts `T? -> T`, and converts enums to `string` or `int`.
- **Backward-Compatible Runtime Fallback**: Retains `IMapper`, `SimpleMapper`, `MappingConfiguration`, and `ConfigureMapper` (including reflection-based `IMapFrom<T>` discovery) without coupling to `Muonroi.Core.Abstractions`.

## Installation

```bash
dotnet add package Muonroi.Mapper
dotnet add package Muonroi.Mapper.SourceGenerators
```

## Compile-Time Source Generator (`[MMapper]`) — NativeAOT Recommended

```csharp
using Muonroi.Mapper;

public enum OrderStatus { Pending, Shipped }

public sealed class Order
{
    public Guid Id { get; set; }
    public string FullName { get; set; } = string.Empty;
    public int? DiscountPercent { get; set; }
    public OrderStatus Status { get; set; }
    public Address? ShippingAddress { get; set; }
    public List<OrderLine> Lines { get; set; } = [];
}

public sealed class OrderDto
{
    public Guid Id { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public int DiscountPercent { get; set; }
    public string Status { get; set; } = string.Empty;
    public AddressDto? ShippingAddress { get; set; }
    public IReadOnlyList<OrderLineDto> Lines { get; set; } = [];

    [MMapIgnore]
    public string InternalAuditToken { get; set; } = "untouched";
}

[MMapper]
public sealed partial class OrderMapper
{
    [MMapProperty("FullName", "DisplayName")]
    public partial OrderDto Map(Order source);

    public partial AddressDto Map(Address source);
    public partial OrderLineDto Map(OrderLine source);
}
```

At compile time, `Muonroi.Mapper.SourceGenerators` generates direct property-initializer assignments, null checks (`ArgumentNullException`), nested `Map(...)` calls, and allocation-minimal collection loops with zero runtime reflection.

## Runtime Mapper (`SimpleMapper`)

For dynamic scenarios where compile-time generation is not required:

```csharp
using Muonroi.Mapper.Mapper;

builder.Services.ConfigureMapper(typeof(Program).Assembly);
```

Inject `IMapper` and call `mapper.Map<TDestination>(source)` or `mapper.Map(source, destination)`.

## License

Apache 2.0 — see [LICENSE-APACHE](../../LICENSE-APACHE).
