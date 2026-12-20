namespace Muonroi.Core.Tests;

public class MSequentialGuidGeneratorTests
{
    [Fact]
    public void Instance_Create_Uses_DatabaseType_And_Returns_NonEmpty_Guid()
    {
        MSequentialGuidGenerator generator = MSequentialGuidGenerator.Instance;
        MSequentialGuidGenerator.SequentialGuidDatabaseType original = generator.DatabaseType;

        try
        {
            generator.DatabaseType = MSequentialGuidGenerator.SequentialGuidDatabaseType.PostgreSql;
            generator.DatabaseType.Should().Be(MSequentialGuidGenerator.SequentialGuidDatabaseType.PostgreSql);

            Guid id = generator.Create();
            id.Should().NotBe(Guid.Empty);
        }
        finally
        {
            generator.DatabaseType = original;
        }
    }

    [Theory]
    [InlineData(MSequentialGuidGenerator.SequentialGuidDatabaseType.SqlServer)]
    [InlineData(MSequentialGuidGenerator.SequentialGuidDatabaseType.Oracle)]
    [InlineData(MSequentialGuidGenerator.SequentialGuidDatabaseType.MySql)]
    [InlineData(MSequentialGuidGenerator.SequentialGuidDatabaseType.PostgreSql)]
    public void Create_By_DatabaseType_Returns_Unique_NonEmpty_Guids(
        MSequentialGuidGenerator.SequentialGuidDatabaseType databaseType)
    {
        Guid first = MSequentialGuidGenerator.Create(databaseType);
        Guid second = MSequentialGuidGenerator.Create(databaseType);

        first.Should().NotBe(Guid.Empty);
        second.Should().NotBe(Guid.Empty);
        first.Should().NotBe(second);
    }

    [Fact]
    public void Create_By_Unsupported_DatabaseType_Throws_MInternalException()
    {
        Action act = () => MSequentialGuidGenerator.Create((MSequentialGuidGenerator.SequentialGuidDatabaseType)999);

        act.Should().Throw<MInternalException>()
            .WithMessage("*Unsupported database type*");
    }

    [Theory]
    [InlineData(MSequentialGuidGenerator.SequentialGuidType.SequentialAsString)]
    [InlineData(MSequentialGuidGenerator.SequentialGuidType.SequentialAsBinary)]
    [InlineData(MSequentialGuidGenerator.SequentialGuidType.SequentialAtEnd)]
    public void Create_By_GuidType_Returns_Unique_NonEmpty_Guids(
        MSequentialGuidGenerator.SequentialGuidType guidType)
    {
        Guid first = MSequentialGuidGenerator.Create(guidType);
        Guid second = MSequentialGuidGenerator.Create(guidType);

        first.Should().NotBe(Guid.Empty);
        second.Should().NotBe(Guid.Empty);
        first.Should().NotBe(second);
    }

    [Fact]
    public void Create_By_Unknown_GuidType_Returns_Empty_Guid()
    {
        Guid result = MSequentialGuidGenerator.Create((MSequentialGuidGenerator.SequentialGuidType)999);

        result.Should().Be(Guid.Empty);
    }
}
