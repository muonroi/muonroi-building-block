namespace Muonroi.Tenancy.SiteProfile.SourceGenerators.Tests;

/// <summary>
/// Comprehensive unit tests for MSP022 <see cref="SiteGrpcServiceRegistryAnalyzer"/>.
/// </summary>
public sealed class SiteGrpcServiceRegistryAnalyzerTests
{
    private const string AttributeStub = """
        using System;
        namespace Muonroi.Tenancy.SiteProfile.Grpc
        {
            [AttributeUsage(AttributeTargets.Class, Inherited = false)]
            public sealed class SiteGrpcServiceAttribute : Attribute
            {
                public string SiteId { get; }
                public SiteGrpcServiceAttribute(string siteId) { SiteId = siteId; }
            }
        }
        """;

    [Fact]
    public async Task RegistryAbsent_Reports_MSP022_ForConcreteNonGeneratedServices()
    {
        const string serviceSource = """
            using Muonroi.Tenancy.SiteProfile.Grpc;
            namespace TestApp
            {
                public class PlainClass { }

                [SiteGrpcService("ABS")]
                public abstract class AbstractGrpcService { }

                [SiteGrpcService("TCI")]
                public class {|#0:TciOrderGrpcService|} { }
            }
            """;

        const string generatedServiceSource = """
            using Muonroi.Tenancy.SiteProfile.Grpc;
            namespace TestApp
            {
                [SiteGrpcService("GEN")]
                public class GeneratedGrpcService { }
            }
            """;

        var test = new CSharpAnalyzerTest<SiteGrpcServiceRegistryAnalyzer, DefaultVerifier>
        {
            TestState =
            {
                Sources =
                {
                    ("Attr.cs", AttributeStub),
                    ("Services.cs", serviceSource),
                    ("Generated.g.cs", generatedServiceSource),
                },
            },
        }.ConfigureOffline();

        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<SiteGrpcServiceRegistryAnalyzer>
                .Diagnostic(SiteGrpcServiceRegistryAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("TciOrderGrpcService"));

        await test.RunAsync();
    }

    [Fact]
    public async Task RegistryPresent_RegisteredServiceNoDiagnostic_StaleServiceReportsMSP022()
    {
        const string serviceSource = """
            using Muonroi.Tenancy.SiteProfile.Grpc;
            namespace TestApp
            {
                [SiteGrpcService("TCI")]
                public class RegisteredGrpcService { }

                [SiteGrpcService("HICT")]
                public class {|#0:MissingFromRegistryService|} { }
            }
            """;

        const string registrySource = """
            using System;
            namespace Muonroi.Tenancy.SiteProfile.Generated
            {
                internal static class SiteGrpcServiceRegistry
                {
                    public static Type[] GetAllSiteGrpcServices() => new[] { typeof(TestApp.RegisteredGrpcService) };
                }
            }
            """;

        var test = new CSharpAnalyzerTest<SiteGrpcServiceRegistryAnalyzer, DefaultVerifier>
        {
            TestState =
            {
                Sources =
                {
                    ("Attr.cs", AttributeStub),
                    ("Services.cs", serviceSource),
                    ("SiteGrpcServiceRegistry.g.cs", registrySource),
                },
            },
        }.ConfigureOffline();

        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<SiteGrpcServiceRegistryAnalyzer>
                .Diagnostic(SiteGrpcServiceRegistryAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("MissingFromRegistryService"));

        await test.RunAsync();
    }

    [Fact]
    public async Task RegistryPresent_WithoutGetAllSiteGrpcServicesMethod_ReportsMSP022()
    {
        const string serviceSource = """
            using Muonroi.Tenancy.SiteProfile.Grpc;
            namespace TestApp
            {
                [SiteGrpcService("TCI")]
                public class {|#0:OrphanGrpcService|} { }
            }
            """;

        const string emptyRegistrySource = """
            namespace Muonroi.Tenancy.SiteProfile.Generated
            {
                internal static class SiteGrpcServiceRegistry
                {
                }
            }
            """;

        var test = new CSharpAnalyzerTest<SiteGrpcServiceRegistryAnalyzer, DefaultVerifier>
        {
            TestState =
            {
                Sources =
                {
                    ("Attr.cs", AttributeStub),
                    ("Services.cs", serviceSource),
                    ("SiteGrpcServiceRegistry.g.cs", emptyRegistrySource),
                },
            },
        }.ConfigureOffline();

        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<SiteGrpcServiceRegistryAnalyzer>
                .Diagnostic(SiteGrpcServiceRegistryAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("OrphanGrpcService"));

        await test.RunAsync();
    }

    [Fact]
    public async Task NoAttributeOrNoDecoratedTypes_NoOp()
    {
        const string noAttrSource = """
            namespace TestApp { public class Plain { } }
            """;

        var test1 = new CSharpAnalyzerTest<SiteGrpcServiceRegistryAnalyzer, DefaultVerifier>
        {
            TestState = { Sources = { noAttrSource } },
        }.ConfigureOffline();
        await test1.RunAsync();

        var test2 = new CSharpAnalyzerTest<SiteGrpcServiceRegistryAnalyzer, DefaultVerifier>
        {
            TestState = { Sources = { ("Attr.cs", AttributeStub), ("Plain.cs", noAttrSource) } },
        }.ConfigureOffline();
        await test2.RunAsync();
    }
}
