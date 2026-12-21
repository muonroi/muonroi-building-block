# Muonroi.Mapper.SourceGenerators

> Roslyn incremental source generator (`IIncrementalGenerator`) for `Muonroi.Mapper` — emits zero-reflection, zero-LINQ, NativeAOT-compatible object mapping implementations for `[MMapper]`-decorated `partial` classes.

[![License](https://img.shields.io/badge/license-Apache%202.0-green.svg)](../../LICENSE-APACHE)

## Usage

Install alongside `Muonroi.Mapper`:

```bash
dotnet add package Muonroi.Mapper
dotnet add package Muonroi.Mapper.SourceGenerators
```

Decorate a `partial` class with `[MMapper]` and declare `partial` mapping methods:

```csharp
using Muonroi.Mapper;

[MMapper]
public sealed partial class UserMapper
{
    [MMapProperty("FullName", "DisplayName")]
    public partial UserDto Map(UserEntity source);
}
```

## License

Apache 2.0 — see [LICENSE-APACHE](../../LICENSE-APACHE).
