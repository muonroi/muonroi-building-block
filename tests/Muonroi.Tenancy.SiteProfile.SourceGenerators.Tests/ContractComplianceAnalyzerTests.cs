namespace Muonroi.Tenancy.SiteProfile.SourceGenerators.Tests;

/// <summary>
/// Comprehensive unit tests for MSP002 <see cref="ContractComplianceAnalyzer"/>.
/// </summary>
public sealed class ContractComplianceAnalyzerTests
{
    private const string InfrastructureStubs = """
        using System;

        namespace Muonroi.Tenancy.SiteProfile
        {
            public interface ISiteProfile
            {
                string SiteId { get; }
                void RegisterServices(IServiceCollection services);
            }

            [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
            public sealed class GenerateSiteProfileAttribute : Attribute
            {
                public GenerateSiteProfileAttribute(string siteId) { }
            }
        }

        public interface IServiceCollection { }

        public static class ServiceCollectionExtensions
        {
            public static void AddSiteResolvedService<T>(this IServiceCollection services) { }
            public static void AddSiteResolvedService(this IServiceCollection services) { }
            public static void OtherGenericMethod<T>(this IServiceCollection services) { }
            public static void AddKeyedScoped<TService, TImpl>(this IServiceCollection services, string key) { }
            public static void AddKeyedSingleton<TService, TImpl>(this IServiceCollection services, string key) { }
            public static void AddKeyed(this IServiceCollection services) { }
            public static void AddScoped<TService, TImpl>(this IServiceCollection services) { }
        }
        """;

    [Fact]
    public async Task MissingKeyedRegistration_Reports_MSP002_WithSuggestedImplName()
    {
        const string source = """
            using Muonroi.Tenancy.SiteProfile;

            public interface GlobalOnlyService { }

            namespace TestApp
            {
                public interface IOrderService { }
                public class CustomHandler { }
                public class TciOrderService : IOrderService { }

                public static class Startup
                {
                    public static void Configure(IServiceCollection services)
                    {
                        services.AddSiteResolvedService<IOrderService>();
                        // Duplicate call exercises already-recorded branch
                        services.AddSiteResolvedService<IOrderService>();
                        services.AddSiteResolvedService<CustomHandler>();
                        services.AddSiteResolvedService<GlobalOnlyService>();
                        services.AddSiteResolvedService();
                        services.OtherGenericMethod<IOrderService>();
                    }
                }

                // Arrow expression SiteId + registers IOrderService only -> missing CustomHandler & GlobalOnlyService
                public class {|#0:TciSiteProfile|} : ISiteProfile
                {
                    public string SiteId => "site-01";
                    public void RegisterServices(IServiceCollection services)
                    {
                        services.AddKeyedScoped<IOrderService, TciOrderService>("site-01");
                        services.AddScoped<IOrderService, TciOrderService>();
                        services.AddKeyed();
                    }
                }
            }
            """;

        var test = new CSharpAnalyzerTest<ContractComplianceAnalyzer, DefaultVerifier>
        {
            TestState =
            {
                Sources = { ("Stubs.cs", InfrastructureStubs), ("Test.cs", source) },
            },
        }.ConfigureOffline();

        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<ContractComplianceAnalyzer>
                .Diagnostic(ContractComplianceAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("site-01", "CustomHandler", "Site01CustomHandler"));
        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<ContractComplianceAnalyzer>
                .Diagnostic(ContractComplianceAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("site-01", "GlobalOnlyService", "Site01GlobalOnlyService"));

        await test.RunAsync();
    }

    [Fact]
    public async Task AllSiteIdExtractionPatterns_AndNoRegisterServicesMethod_ReportMSP002()
    {
        const string source = """
            using Muonroi.Tenancy.SiteProfile;

            namespace TestApp
            {
                public interface IOrderService { }
                public class DefaultOrderService : IOrderService { }

                public static class Startup
                {
                    public static void Configure(IServiceCollection services)
                    {
                        services.AddSiteResolvedService<IOrderService>();
                    }
                }

                // Auto-property initializer SiteId
                public class {|#0:InitProfile|} : ISiteProfile
                {
                    public string SiteId { get; } = "hict";
                    public void RegisterServices(IServiceCollection services) { }
                }

                // Getter block with return SiteId
                public class {|#1:GetterBlockProfile|} : ISiteProfile
                {
                    public string SiteId
                    {
                        get { return ""; }
                    }
                    public void RegisterServices(IServiceCollection services) { }
                }

                // Base class provides RegisterServices; derived has no RegisterServices member
                public abstract class BaseProfile : ISiteProfile
                {
                    public abstract string SiteId { get; }
                    public virtual void RegisterServices(IServiceCollection services) { }
                }

                public class {|#2:InheritedRegisterProfile|} : BaseProfile
                {
                    public override string SiteId => "ctl";
                }
            }
            """;

        var test = new CSharpAnalyzerTest<ContractComplianceAnalyzer, DefaultVerifier>
        {
            TestState =
            {
                Sources = { ("Stubs.cs", InfrastructureStubs), ("Test.cs", source) },
            },
        }.ConfigureOffline();

        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<ContractComplianceAnalyzer>
                .Diagnostic(ContractComplianceAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("hict", "IOrderService", "HictOrderService"));
        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<ContractComplianceAnalyzer>
                .Diagnostic(ContractComplianceAnalyzer.DiagnosticId)
                .WithLocation(1)
                .WithArguments("", "IOrderService", "OrderService"));
        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<ContractComplianceAnalyzer>
                .Diagnostic(ContractComplianceAnalyzer.DiagnosticId)
                .WithLocation(2)
                .WithArguments("ctl", "IOrderService", "CtlOrderService"));

        await test.RunAsync();
    }

    [Fact]
    public async Task CompliantAndSkippedProfiles_NoDiagnostic()
    {
        const string source = """
            using Muonroi.Tenancy.SiteProfile;

            namespace TestApp
            {
                public interface IOrderService { }
                public class TciOrderService : IOrderService { }

                public static class Startup
                {
                    public static void Configure(IServiceCollection services)
                    {
                        services.AddSiteResolvedService<IOrderService>();
                    }
                }

                // Fully compliant
                public class CompliantProfile : ISiteProfile
                {
                    public string SiteId => "TCI";
                    public void RegisterServices(IServiceCollection services)
                    {
                        services.AddKeyedSingleton<IOrderService, TciOrderService>("TCI");
                    }
                }

                // [GenerateSiteProfile] -> skipped
                [GenerateSiteProfile("GEN")]
                public class GeneratedProfile : ISiteProfile
                {
                    public string SiteId => "GEN";
                    public void RegisterServices(IServiceCollection services) { }
                }

                // Abstract -> skipped
                public abstract class AbstractProfile : ISiteProfile
                {
                    public virtual string SiteId => "ABS";
                    public abstract void RegisterServices(IServiceCollection services);
                }

                // Non-literal SiteId -> skipped
                public class DynamicProfile : ISiteProfile
                {
                    private static string GetId() => "DYN";
                    public string SiteId => GetId();
                    public void RegisterServices(IServiceCollection services) { }
                }

                // Inherited SiteId (not declared on this class) -> siteIdProp is null -> skipped
                public class InheritedSiteIdProfile : AbstractProfile
                {
                    public override void RegisterServices(IServiceCollection services) { }
                }

                // Does not implement ISiteProfile -> skipped
                public class RegularClass { }
            }
            """;

        var test = new CSharpAnalyzerTest<ContractComplianceAnalyzer, DefaultVerifier>
        {
            TestState =
            {
                Sources = { ("Stubs.cs", InfrastructureStubs), ("Test.cs", source) },
            },
        }.ConfigureOffline();

        await test.RunAsync();
    }

    [Fact]
    public async Task NoISiteProfileOrNoRequiredServices_NoOp()
    {
        const string noInterfaceSource = """
            namespace TestApp
            {
                public class PlainClass { }
            }
            """;

        var test1 = new CSharpAnalyzerTest<ContractComplianceAnalyzer, DefaultVerifier>
        {
            TestState = { Sources = { noInterfaceSource } },
        }.ConfigureOffline();
        await test1.RunAsync();

        const string noRequiredCallsSource = """
            using Muonroi.Tenancy.SiteProfile;
            namespace TestApp
            {
                public class IdleProfile : ISiteProfile
                {
                    public string SiteId => "IDLE";
                    public void RegisterServices(IServiceCollection services) { }
                }
            }
            """;

        var test2 = new CSharpAnalyzerTest<ContractComplianceAnalyzer, DefaultVerifier>
        {
            TestState = { Sources = { ("Stubs.cs", InfrastructureStubs), ("Idle.cs", noRequiredCallsSource) } },
        }.ConfigureOffline();
        await test2.RunAsync();
    }
}
