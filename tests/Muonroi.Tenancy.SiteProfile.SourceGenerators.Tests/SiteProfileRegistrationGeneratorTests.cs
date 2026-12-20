namespace Muonroi.Tenancy.SiteProfile.SourceGenerators.Tests;

/// <summary>
/// Comprehensive unit tests for <see cref="SiteProfileRegistrationGenerator"/> covering all four pipelines:
/// 1. ISiteProfile discovery -> SiteProfileRegistrationExtensions.g.cs + SiteIds.g.cs
/// 2. [GenerateSiteProfile] DbContext discovery -> SiteDbContextTypeRegistry.g.cs
/// 3. [SiteGrpcService] discovery (local + referenced assemblies) -> SiteGrpcServiceRegistry.g.cs
/// 4. [SiteEntityMap] discovery -> SiteEntityTypeRegistry.g.cs
/// </summary>
public sealed class SiteProfileRegistrationGeneratorTests
{
    private const string CoreStubs = """
        using System;

        namespace Muonroi.Tenancy.SiteProfile
        {
            public interface ISiteProfile
            {
                string SiteId { get; }
            }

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
            public sealed class SiteEntityMapAttribute : Attribute
            {
                public SiteEntityMapAttribute(Type coreType) { }
                public SiteEntityMapAttribute(Type coreType, Type siteType, string? tableName) { }
            }
        }

        namespace Muonroi.Tenancy.SiteProfile.Grpc
        {
            [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
            public sealed class SiteGrpcServiceAttribute : Attribute
            {
                public string? SiteId { get; }
                public string? Reason { get; set; }
                public string? OtherProp { get; set; }

                public SiteGrpcServiceAttribute() { }
                public SiteGrpcServiceAttribute(string? siteId) { SiteId = siteId; }
            }
        }
        """;

    private static GeneratorDriverRunResult RunGenerator(
        IEnumerable<string> sources,
        IEnumerable<MetadataReference>? extraReferences = null)
    {
        var syntaxTrees = sources.Select(s => CSharpSyntaxTree.ParseText(s)).ToArray();
        var refs = new List<MetadataReference>(OfflineTestReferences.BclReferences);
        if (extraReferences is not null)
        {
            refs.AddRange(extraReferences);
        }

        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            syntaxTrees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new SiteProfileRegistrationGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult();
    }

    private static string GetGeneratedSource(GeneratorDriverRunResult result, string hintSuffix)
    {
        var tree = result.GeneratedTrees.FirstOrDefault(t => t.FilePath.EndsWith(hintSuffix, StringComparison.Ordinal));
        Assert.NotNull(tree);
        return tree!.ToString();
    }

    // -----------------------------------------------------------------------
    // Pipeline 1: Empty compilation -> empty manifests & registries
    // -----------------------------------------------------------------------

    [Fact]
    public void EmptyCompilation_EmitsEmptyExtensionsAndRegistries()
    {
        const string source = """
            namespace TestApp
            {
                public class PlainClass { }
            }
            """;

        var result = RunGenerator(new[] { source });

        var regSource = GetGeneratedSource(result, "SiteProfileRegistrationExtensions.g.cs");
        Assert.Contains("No ISiteProfile implementations found", regSource);
        Assert.Contains("AddGeneratedSiteProfiles", regSource);

        var siteIdsSource = GetGeneratedSource(result, "SiteIds.g.cs");
        Assert.Contains("internal static class SiteIds", siteIdsSource);

        var dbContextSource = GetGeneratedSource(result, "SiteDbContextTypeRegistry.g.cs");
        Assert.Contains("System.Array.Empty<System.Type>()", dbContextSource);

        var grpcSource = GetGeneratedSource(result, "SiteGrpcServiceRegistry.g.cs");
        Assert.Contains("System.Array.Empty<GeneratedSiteGrpcServiceDescriptor>()", grpcSource);

        var entitySource = GetGeneratedSource(result, "SiteEntityTypeRegistry.g.cs");
        Assert.Contains("System.Array.Empty<GeneratedSiteEntityDescriptor>()", entitySource);
    }

    // -----------------------------------------------------------------------
    // Pipeline 1: ISiteProfile discovery, SiteId extraction forms, sanitization
    // -----------------------------------------------------------------------

    [Fact]
    public void MultipleSiteProfiles_AllSiteIdPatterns_EmitsManifestAndConstants()
    {
        const string source = """
            using Muonroi.Tenancy.SiteProfile;

            namespace TestApp
            {
                public abstract class BaseSiteProfile : ISiteProfile
                {
                    public virtual string SiteId => "BASE";
                }

                public class ArrowProfile : ISiteProfile
                {
                    public string SiteId => "TCI";
                }

                public class InitProfile : ISiteProfile
                {
                    public string SiteId { get; } = "HICT";
                }

                public class GetterBlockProfile : ISiteProfile
                {
                    public string SiteId
                    {
                        get { return "123-site"; }
                    }
                }

                public class EmptySiteIdProfile : ISiteProfile
                {
                    public string SiteId => "";
                }

                public class EscapedSiteIdProfile : ISiteProfile
                {
                    public string SiteId => "A\"B\\C";
                }

                public class DynamicSiteIdProfile : ISiteProfile
                {
                    private static string Compute() => "DYN";
                    public string SiteId => Compute();
                }

                public class InheritedSiteIdProfile : BaseSiteProfile
                {
                }

                public partial class PartialProfile : ISiteProfile
                {
                    public string SiteId => "PARTIAL";
                }

                public partial class PartialProfile
                {
                    public int Extra => 1;
                }

                public class NonProfileClass { }
            }
            """;

        var result = RunGenerator(new[] { CoreStubs, source });

        var regSource = GetGeneratedSource(result, "SiteProfileRegistrationExtensions.g.cs");
        Assert.Contains("new TestApp.ArrowProfile(),", regSource);
        Assert.Contains("new TestApp.InitProfile(),", regSource);
        Assert.Contains("new TestApp.GetterBlockProfile(),", regSource);
        Assert.Contains("new TestApp.EmptySiteIdProfile(),", regSource);
        Assert.Contains("new TestApp.EscapedSiteIdProfile(),", regSource);
        Assert.Contains("new TestApp.DynamicSiteIdProfile(),", regSource);
        Assert.Contains("new TestApp.InheritedSiteIdProfile(),", regSource);
        Assert.Contains("new TestApp.PartialProfile(),", regSource);
        Assert.DoesNotContain("BaseSiteProfile", regSource);
        Assert.DoesNotContain("NonProfileClass", regSource);

        var siteIdsSource = GetGeneratedSource(result, "SiteIds.g.cs");
        Assert.Contains("internal const string TCI = \"TCI\";", siteIdsSource);
        Assert.Contains("internal const string HICT = \"HICT\";", siteIdsSource);
        Assert.Contains("internal const string _123_SITE = \"123-site\";", siteIdsSource);
        Assert.Contains("internal const string _EMPTY = \"\";", siteIdsSource);
        Assert.Contains("internal const string A_B_C = \"A\\\"B\\\\C\";", siteIdsSource);
        Assert.Contains("internal const string PARTIAL = \"PARTIAL\";", siteIdsSource);
        Assert.DoesNotContain("DYN", siteIdsSource);
    }

    // -----------------------------------------------------------------------
    // Pipeline 2: [GenerateSiteProfile] DbContext type discovery
    // -----------------------------------------------------------------------

    [Fact]
    public void GenerateSiteProfile_DbContextTypes_EmitsDeduplicatedRegistry()
    {
        const string source = """
            using System;
            using Muonroi.Tenancy.SiteProfile;

            namespace TestApp
            {
                public class OrderDbContext { }
                public class BillingDbContext { }

                [Obsolete("ignored")]
                public class OtherAttributedClass { }

                [GenerateSiteProfile("ONLY_ONE_ARG")]
                public class OneArgProfile { }

                [GenerateSiteProfile("ARRAY_ARG", typeof(int[]))]
                public class ArrayTypeArgProfile { }

                [GenerateSiteProfile("TCI", typeof(OrderDbContext))]
                public class TciProfile { }

                [GenerateSiteProfileAttribute("HICT", typeof(OrderDbContext))]
                public class HictProfile { }

                [GenerateSiteProfile("BILL", typeof(BillingDbContext))]
                public class BillingProfile { }
            }
            """;

        var result = RunGenerator(new[] { CoreStubs, source });

        var dbSource = GetGeneratedSource(result, "SiteDbContextTypeRegistry.g.cs");
        Assert.Contains("typeof(TestApp.OrderDbContext),", dbSource);
        Assert.Contains("typeof(TestApp.BillingDbContext),", dbSource);
        // OrderDbContext should appear once after deduplication
        Assert.Equal(1, dbSource.Split("typeof(TestApp.OrderDbContext)").Length - 1);
    }

    // -----------------------------------------------------------------------
    // Pipeline 3: [SiteGrpcService] local + referenced assembly discovery
    // -----------------------------------------------------------------------

    [Fact]
    public void SiteGrpcService_LocalSources_EmitsRegistryWithAndWithoutReason()
    {
        const string source = """
            using System;
            using Muonroi.Tenancy.SiteProfile.Grpc;

            namespace TestApp
            {
                [Obsolete("other")]
                public class NotAGrpcService { }

                [SiteGrpcService]
                public class ZeroArgGrpcService { }

                [SiteGrpcService(null)]
                public class NullSiteIdGrpcService { }

                [SiteGrpcService("TCI")]
                public partial class TciGrpcService { }

                [SiteGrpcService("TCI")]
                public partial class TciGrpcService { }

                [SiteGrpcServiceAttribute("HICT", Reason = "Custom \"override\"", OtherProp = "ignored")]
                public class HictGrpcService { }
            }
            """;

        var result = RunGenerator(new[] { CoreStubs, source });

        var grpcSource = GetGeneratedSource(result, "SiteGrpcServiceRegistry.g.cs");
        Assert.Contains("new GeneratedSiteGrpcServiceDescriptor(\"TCI\", typeof(TestApp.TciGrpcService)),", grpcSource);
        Assert.Contains("new GeneratedSiteGrpcServiceDescriptor(\"HICT\", typeof(TestApp.HictGrpcService), \"Custom \\\"override\\\"\"),", grpcSource);
        Assert.DoesNotContain("NotAGrpcService", grpcSource);
        Assert.DoesNotContain("ZeroArgGrpcService", grpcSource);
        Assert.DoesNotContain("NullSiteIdGrpcService", grpcSource);
    }

    [Fact]
    public void SiteGrpcService_ReferencedAssemblies_DiscoversConcreteServicesAndSkipsUnrelated()
    {
        const string grpcAttrAsmSource = """
            using System;

            namespace Muonroi.Tenancy.SiteProfile.Grpc
            {
                [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
                public sealed class SiteGrpcServiceAttribute : Attribute
                {
                    public string? SiteId { get; }
                    public string? Reason { get; set; }
                    public string? Other { get; set; }

                    public SiteGrpcServiceAttribute() { }
                    public SiteGrpcServiceAttribute(string? siteId) { SiteId = siteId; }
                }

                // Class inside the attribute-defining assembly itself — should be skipped by generator
                [SiteGrpcService("SELF")]
                public class AttributeAssemblyService { }
            }
            """;

        var grpcAttrRef = OfflineTestReferences.CreateAssemblyReference(
            "Muonroi.Tenancy.SiteProfile.Grpc.Stub",
            new[] { grpcAttrAsmSource });

        const string siteAsmSource = """
            using System;
            using Muonroi.Tenancy.SiteProfile.Grpc;

            namespace ExternalSite.Services.Nested
            {
                [Obsolete("ignored")]
                public class NonGrpcClass { }

                [SiteGrpcService]
                public class ZeroArgExternal { }

                [SiteGrpcService(null)]
                public class NullArgExternal { }

                [SiteGrpcService("ABS")]
                public abstract class AbstractExternalService { }

                [SiteGrpcService("EXT1")]
                public class ExternalSiteGrpcService1 { }

                [SiteGrpcService("EXT2", Reason = "Site specific", Other = "x")]
                public class ExternalSiteGrpcService2 { }
            }
            """;

        var siteAsmRef = OfflineTestReferences.CreateAssemblyReference(
            "ExternalSiteAssembly",
            new[] { siteAsmSource },
            new[] { grpcAttrRef });

        const string unrelatedAsmSource = """
            namespace Unrelated
            {
                public class Helper { }
            }
            """;

        var unrelatedRef = OfflineTestReferences.CreateAssemblyReference(
            "UnrelatedAssembly",
            new[] { unrelatedAsmSource });

        const string hostSource = """
            using Muonroi.Tenancy.SiteProfile.Grpc;

            namespace HostApp
            {
                [SiteGrpcService("LOCAL")]
                public class LocalHostService { }
            }
            """;

        var result = RunGenerator(
            new[] { hostSource },
            new[] { grpcAttrRef, siteAsmRef, unrelatedRef });

        var grpcSource = GetGeneratedSource(result, "SiteGrpcServiceRegistry.g.cs");
        Assert.Contains("new GeneratedSiteGrpcServiceDescriptor(\"LOCAL\", typeof(HostApp.LocalHostService)),", grpcSource);
        Assert.Contains("new GeneratedSiteGrpcServiceDescriptor(\"EXT1\", typeof(ExternalSite.Services.Nested.ExternalSiteGrpcService1)),", grpcSource);
        Assert.Contains("new GeneratedSiteGrpcServiceDescriptor(\"EXT2\", typeof(ExternalSite.Services.Nested.ExternalSiteGrpcService2), \"Site specific\"),", grpcSource);
        Assert.DoesNotContain("AbstractExternalService", grpcSource);
        Assert.DoesNotContain("AttributeAssemblyService", grpcSource);
        Assert.DoesNotContain("ZeroArgExternal", grpcSource);
        Assert.DoesNotContain("NullArgExternal", grpcSource);
    }

    // -----------------------------------------------------------------------
    // Pipeline 4: [SiteEntityMap] entity hierarchy discovery
    // -----------------------------------------------------------------------

    [Fact]
    public void SiteEntityMap_ValidAndInvalidMappings_EmitsDeduplicatedRegistry()
    {
        const string source = """
            using System;
            using Muonroi.Tenancy.SiteProfile;

            namespace TestApp
            {
                public class OrderDbContext { }
                public class CoreOrder { }
                public class TciOrder : CoreOrder { }
                public class CoreItem { }
                public class TciItem : CoreItem { }

                // Missing [GenerateSiteProfile] -> skipped
                [SiteEntityMap(typeof(CoreOrder), typeof(TciOrder), "ORPHAN")]
                public class OrphanProfile { }

                // Null SiteId in [GenerateSiteProfile] -> skipped
                [GenerateSiteProfile(null, typeof(OrderDbContext))]
                [SiteEntityMap(typeof(CoreOrder), typeof(TciOrder), "NULL_SITE")]
                public class NullSiteProfile { }

                [Obsolete("other")]
                [GenerateSiteProfile("TCI", typeof(OrderDbContext))]
                [SiteEntityMap(typeof(CoreOrder))]
                [SiteEntityMap(typeof(int[]), typeof(TciOrder), "BAD_CORE")]
                [SiteEntityMap(typeof(CoreOrder), typeof(int[]), "BAD_SITE")]
                [SiteEntityMap(typeof(CoreOrder), typeof(TciOrder), null)]
                [SiteEntityMap(typeof(CoreOrder), typeof(TciOrder), "TCI_ORDERS")]
                [SiteEntityMapAttribute(typeof(CoreOrder), typeof(TciOrder), "TCI_ORDERS_DUP")]
                [SiteEntityMap(typeof(CoreItem), typeof(TciItem), "TCI_\"ITEMS\"")]
                public class TciProfile { }
            }
            """;

        var result = RunGenerator(new[] { CoreStubs, source });

        var entitySource = GetGeneratedSource(result, "SiteEntityTypeRegistry.g.cs");
        Assert.Contains("new GeneratedSiteEntityDescriptor(\"TCI\", typeof(TestApp.CoreOrder), typeof(TestApp.TciOrder), \"TCI_ORDERS\"),", entitySource);
        Assert.Contains("new GeneratedSiteEntityDescriptor(\"TCI\", typeof(TestApp.CoreItem), typeof(TestApp.TciItem), \"TCI_\\\"ITEMS\\\"\"),", entitySource);
        Assert.DoesNotContain("ORPHAN", entitySource);
        Assert.DoesNotContain("NULL_SITE", entitySource);
        Assert.DoesNotContain("BAD_CORE", entitySource);
        Assert.DoesNotContain("BAD_SITE", entitySource);
        Assert.DoesNotContain("TCI_ORDERS_DUP", entitySource);
    }
}
