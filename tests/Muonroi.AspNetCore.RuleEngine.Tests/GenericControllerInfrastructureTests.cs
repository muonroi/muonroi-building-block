namespace Muonroi.AspNetCore.RuleEngine.Tests;

public abstract class AbstractSampleEntity : MEntity { }
public class SampleProduct : MEntity { }
public abstract class AbstractSampleDbContext(DbContextOptions options) : MDbContext(options) { }

public class GenericControllerInfrastructureTests
{
    private class TestEntity : MEntity { }
    private class NonEntityController : ControllerBase { }
    private class OtherGenericController<T> : ControllerBase { }

    [Fact]
    public void GenericControllerRouteConvention_ShouldStripEntitySuffix()
    {
        // Arrange
        var convention = new GenericControllerRouteConvention();
        var controllerType = typeof(MGenericController<TestEntity, MDbContext>).GetTypeInfo();
        var controllerModel = new ControllerModel(controllerType, [])
        {
            ControllerName = "MGeneric"
        };

        // Act
        convention.Apply(controllerModel);

        // Assert
        controllerModel.ControllerName.Should().Be("Test");
    }

    [Fact]
    public void GenericControllerRouteConvention_ShouldKeepName_WhenNotEndingWithEntity()
    {
        // Arrange
        var convention = new GenericControllerRouteConvention();
        var controllerType = typeof(MGenericController<SampleProduct, MDbContext>).GetTypeInfo();
        var controllerModel = new ControllerModel(controllerType, [])
        {
            ControllerName = "MGeneric"
        };

        // Act
        convention.Apply(controllerModel);

        // Assert
        controllerModel.ControllerName.Should().Be("SampleProduct");
    }

    [Fact]
    public void GenericControllerRouteConvention_ShouldIgnoreNonGenericController()
    {
        // Arrange
        var convention = new GenericControllerRouteConvention();
        var controllerType = typeof(NonEntityController).GetTypeInfo();
        var controllerModel = new ControllerModel(controllerType, [])
        {
            ControllerName = "NonEntity"
        };

        // Act
        convention.Apply(controllerModel);

        // Assert
        controllerModel.ControllerName.Should().Be("NonEntity");
    }

    [Fact]
    public void GenericControllerRouteConvention_ShouldIgnoreOtherGenericController()
    {
        // Arrange
        var convention = new GenericControllerRouteConvention();
        var controllerType = typeof(OtherGenericController<TestEntity>).GetTypeInfo();
        var controllerModel = new ControllerModel(controllerType, [])
        {
            ControllerName = "OtherGeneric"
        };

        // Act
        convention.Apply(controllerModel);

        // Assert
        controllerModel.ControllerName.Should().Be("OtherGeneric");
    }

    [Fact]
    public void GenericControllerFeatureProvider_DefaultConstructor_ShouldNotThrow()
    {
        // Arrange
        var provider = new GenericControllerFeatureProvider();
        var feature = new ControllerFeature();

        // Act
        provider.PopulateFeature([], feature);

        // Assert
        feature.Controllers.Should().NotBeNull();
    }

    [Fact]
    public void GenericControllerFeatureProvider_WithTestAssembly_ShouldDiscoverDbContextAndEntities()
    {
        // Arrange
        var provider = new GenericControllerFeatureProvider([typeof(GenericControllerInfrastructureTests).Assembly]);
        var feature = new ControllerFeature();

        // Act
        provider.PopulateFeature([], feature);

        // Assert
        feature.Controllers.Should().Contain(
            c => c.IsGenericType
                 && c.GetGenericTypeDefinition() == typeof(MGenericController<,>)
                 && c.GenericTypeArguments[0] == typeof(SampleProduct)
                 && c.GenericTypeArguments[1].IsSubclassOf(typeof(MDbContext)));
        feature.Controllers.Should().NotContain(
            c => c.GenericTypeArguments.Length > 0 && c.GenericTypeArguments[0] == typeof(AbstractSampleEntity));
    }

    [Fact]
    public void GenericControllerFeatureProvider_WithAssemblyWithoutDbContext_ShouldFallbackToBaseMDbContext()
    {
        // Arrange
        var provider = new GenericControllerFeatureProvider([typeof(MUser).Assembly]);
        var feature = new ControllerFeature();

        // Act
        provider.PopulateFeature([], feature);

        // Assert
        feature.Controllers.Should().NotBeEmpty();
        feature.Controllers.Should().OnlyContain(
            c => c.IsGenericType && c.GetGenericTypeDefinition() == typeof(MGenericController<,>));
    }
}
