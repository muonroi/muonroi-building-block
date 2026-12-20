namespace Muonroi.Tenancy.SiteProfile.SourceGenerators.Tests;

/// <summary>
/// Comprehensive unit tests for <see cref="SiteProfileScaffoldingGenerator"/> covering:
/// - Standard [GenerateSiteProfile] scaffolding (RegisterServices.g.cs)
/// - SkipDbContextRegistration = true vs false
/// - [SiteProfileBehavior] (0, 1, multiple, invalid args)
/// - [SiteEntityMap] -> OnModelCreating.g.cs (valid + invalid args, named + global namespace)
/// - Non-partial class -> MSP010 Info diagnostic + still emits file
/// - Invalid [GenerateSiteProfile] args & unrelated attributes -> skipped
/// </summary>
public sealed class SiteProfileScaffoldingGeneratorTests
{
    private const string AttributeStubs = """
        using System;

        namespace Muonroi.Tenancy.SiteProfile
        {
            [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
            public sealed class GenerateSiteProfileAttribute : Attribute
            {
                public string? SiteId { get; }
                public Type? DbContextType { get; }
                public bool SkipDbContextRegistration { get; set; }

                public GenerateSiteProfileAttribute(string siteId) { SiteId = siteId; }
                public GenerateSiteProfileAttribute(string? siteId, Type dbContextType)
                {
                    SiteId = siteId;
                    DbContextType = dbContextType;
                }
            }

            [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
            public sealed class SiteProfileBehaviorAttribute : Attribute
            {
                public SiteProfileBehaviorAttribute() { }
                public SiteProfileBehaviorAttribute(Type behaviorType) { }
            }

            [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
            public sealed class SiteEntityMapAttribute : Attribute
            {
                public SiteEntityMapAttribute(Type coreType) { }
                public SiteEntityMapAttribute(Type coreType, Type siteType, string? tableName) { }
            }
        }
        """;

    private static (ImmutableArray<Diagnostic> Diagnostics, GeneratorDriverRunResult RunResult) RunGenerator(params string[] sources)
    {
        var allSources = new List<string> { AttributeStubs };
        allSources.AddRange(sources);

        var syntaxTrees = allSources.Select(s => CSharpSyntaxTree.ParseText(s)).ToArray();

        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            syntaxTrees,
            OfflineTestReferences.BclReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new SiteProfileScaffoldingGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
        return (diagnostics, driver.GetRunResult());
    }

    [Fact]
    public void NoGenerateSiteProfileAttribute_EmitsNothing()
    {
        const string source = """
            using System;
            namespace TestApp
            {
                [Obsolete("other")]
                public class PlainClass { }
            }
            """;

        var (diagnostics, result) = RunGenerator(source);

        Assert.Empty(diagnostics);
        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void PartialClass_StandardGenerateSiteProfile_EmitsRegisterServicesOnly()
    {
        const string source = """
            using Muonroi.Tenancy.SiteProfile;

            namespace TestApp.Sites
            {
                public class OrderDbContext { }

                [GenerateSiteProfile("TCI", typeof(OrderDbContext))]
                public partial class TciSiteProfile { }
            }
            """;

        var (diagnostics, result) = RunGenerator(source);

        Assert.Empty(diagnostics);
        Assert.Single(result.GeneratedTrees);

        var tree = result.GeneratedTrees[0];
        Assert.EndsWith("TciSiteProfile.RegisterServices.g.cs", tree.FilePath, StringComparison.Ordinal);

        var text = tree.ToString();
        Assert.Contains("namespace TestApp.Sites;", text);
        Assert.Contains("public partial class TciSiteProfile", text);
        Assert.Contains("\"TCI\",", text);
        Assert.Contains("typeof(TestApp.Sites.OrderDbContext),", text);
        Assert.Contains("skipDbContext: false);", text);
        Assert.Contains("partial void RegisterAdditionalServices(", text);
    }

    [Fact]
    public void NonPartialClass_EmitsMSP010InfoAndStillGeneratesFile()
    {
        const string source = """
            using Muonroi.Tenancy.SiteProfile;

            namespace TestApp.Sites
            {
                public class OrderDbContext { }

                [GenerateSiteProfile("NP", typeof(OrderDbContext))]
                public class NonPartialSiteProfile { }
            }
            """;

        var (diagnostics, result) = RunGenerator(source);

        var msp010 = diagnostics.Where(d => d.Id == "MSP010").ToList();
        Assert.Single(msp010);
        Assert.Equal(DiagnosticSeverity.Info, msp010[0].Severity);
        Assert.Contains("NonPartialSiteProfile", msp010[0].GetMessage());

        Assert.Single(result.GeneratedTrees);
        Assert.EndsWith("NonPartialSiteProfile.RegisterServices.g.cs", result.GeneratedTrees[0].FilePath, StringComparison.Ordinal);
    }

    [Fact]
    public void SkipDbContext_Behaviors_AndEntityMaps_InGlobalAndNamedNamespaces()
    {
        const string source = """
            using System;
            using Muonroi.Tenancy.SiteProfile;

            public class GlobalDbContext { }
            public class BehaviorOne { }
            public class BehaviorTwo { }
            public class CoreOrder { }
            public class SiteOrder : CoreOrder { }

            [Obsolete("other")]
            [GenerateSiteProfile("SITE\"1\\2", typeof(GlobalDbContext), SkipDbContextRegistration = true)]
            [SiteProfileBehavior]
            [SiteProfileBehavior(typeof(BehaviorOne))]
            [SiteProfileBehaviorAttribute(typeof(BehaviorTwo))]
            [SiteEntityMap(typeof(CoreOrder))]
            [SiteEntityMap(typeof(int[]), typeof(SiteOrder), "BAD1")]
            [SiteEntityMap(typeof(CoreOrder), typeof(int[]), "BAD2")]
            [SiteEntityMap(typeof(CoreOrder), typeof(SiteOrder), null)]
            [SiteEntityMap(typeof(CoreOrder), typeof(SiteOrder), "GLOBAL_\"ORDERS\"")]
            public partial class GlobalSiteProfile { }

            namespace TestApp.Named
            {
                [GenerateSiteProfile("NAMED", typeof(GlobalDbContext))]
                [SiteEntityMapAttribute(typeof(CoreOrder), typeof(SiteOrder), "NAMED_ORDERS")]
                public partial class NamedEntityProfile { }
            }
            """;

        var (diagnostics, result) = RunGenerator(source);

        Assert.Empty(diagnostics);
        Assert.Equal(4, result.GeneratedTrees.Length);

        var globalReg = result.GeneratedTrees.Single(t => t.FilePath.EndsWith("GlobalSiteProfile.RegisterServices.g.cs", StringComparison.Ordinal)).ToString();
        Assert.DoesNotContain("namespace ", globalReg);
        Assert.Contains("\"SITE\\\"1\\\\2\",", globalReg);
        Assert.Contains("skipDbContext: true);", globalReg);
        Assert.Contains("new System.Type[] { typeof(BehaviorOne), typeof(BehaviorTwo) },", globalReg);

        var globalModel = result.GeneratedTrees.Single(t => t.FilePath.EndsWith("GlobalSiteProfile.OnModelCreating.g.cs", StringComparison.Ordinal)).ToString();
        Assert.DoesNotContain("namespace ", globalModel);
        Assert.Contains("modelBuilder.Ignore<CoreOrder>();", globalModel);
        Assert.Contains("modelBuilder.Entity<SiteOrder>().ToTable(\"GLOBAL_\\\"ORDERS\\\"\");", globalModel);
        Assert.DoesNotContain("BAD1", globalModel);
        Assert.DoesNotContain("BAD2", globalModel);

        var namedModel = result.GeneratedTrees.Single(t => t.FilePath.EndsWith("NamedEntityProfile.OnModelCreating.g.cs", StringComparison.Ordinal)).ToString();
        Assert.Contains("namespace TestApp.Named;", namedModel);
        Assert.Contains("modelBuilder.Entity<SiteOrder>().ToTable(\"NAMED_ORDERS\");", namedModel);
    }

    [Fact]
    public void InvalidGenerateSiteProfileArguments_AreSkipped()
    {
        const string source = """
            using Muonroi.Tenancy.SiteProfile;

            namespace TestApp
            {
                public class Db { }

                [GenerateSiteProfile("ONE_ARG")]
                public partial class OneArgProfile { }

                [GenerateSiteProfile(null, typeof(Db))]
                public partial class NullSiteIdProfile { }

                [GenerateSiteProfile("ARR", typeof(int[]))]
                public partial class ArrayDbContextProfile { }
            }
            """;

        var (diagnostics, result) = RunGenerator(source);

        Assert.Empty(diagnostics);
        Assert.Empty(result.GeneratedTrees);
    }
}
