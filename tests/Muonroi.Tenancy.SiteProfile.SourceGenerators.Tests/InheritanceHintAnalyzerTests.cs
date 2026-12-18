namespace Muonroi.Tenancy.SiteProfile.SourceGenerators.Tests;

/// <summary>
/// Comprehensive unit tests for MSP023 <see cref="InheritanceHintAnalyzer"/>.
/// </summary>
public sealed class InheritanceHintAnalyzerTests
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
    public async Task SingleSharedCandidate_DirectGrpcBase_Reports_MSP023()
    {
        const string source = """
            using System;
            using Muonroi.Tenancy.SiteProfile.Grpc;

            namespace Shared.Grpc
            {
                public static class OrderService
                {
                    public abstract class OrderServiceBase { }
                }

                public abstract class BillingServiceBase { }

                // Outer class in .Grpc namespace with different name than stripped base
                public static class WrapperOuter
                {
                    public abstract class CustomInnerBase { }
                }
            }

            namespace NonGrpcPkg
            {
                // Nested gRPC pattern outside .Grpc namespace: outer name == stripped base name
                public static class DeliveryRpc
                {
                    public abstract class DeliveryRpcBase { }
                }
            }

            namespace TestApp.Services
            {
                // Direct shared candidate (also carries another unrelated attribute)
                [Obsolete("shared")]
                public class SharedOrderService : Shared.Grpc.OrderService.OrderServiceBase { }

                [SiteGrpcService("TCI")]
                public class {|#0:TciOrderService|} : Shared.Grpc.OrderService.OrderServiceBase { }

                // Indirect shared candidate via intermediate abstract layer (exercises FindGrpcBaseType)
                public abstract class IntermediateBilling : Shared.Grpc.BillingServiceBase { }
                public class SharedBillingService : IntermediateBilling { }

                [SiteGrpcService("TCI")]
                public class {|#1:TciBillingService|} : Shared.Grpc.BillingServiceBase { }

                // Outer class in .Grpc namespace pattern
                public class SharedCustomInner : Shared.Grpc.WrapperOuter.CustomInnerBase { }

                [SiteGrpcService("TCI")]
                public class {|#2:TciCustomInner|} : Shared.Grpc.WrapperOuter.CustomInnerBase { }

                // Nested non-.Grpc outer name match pattern
                public class SharedDeliveryRpc : NonGrpcPkg.DeliveryRpc.DeliveryRpcBase { }

                [SiteGrpcService("TCI")]
                public class {|#3:TciDeliveryRpc|} : NonGrpcPkg.DeliveryRpc.DeliveryRpcBase { }
            }
            """;

        var test = new CSharpAnalyzerTest<InheritanceHintAnalyzer, DefaultVerifier>
        {
            TestState =
            {
                Sources = { ("Attr.cs", AttributeStub), ("Services.cs", source) },
            },
        }.ConfigureOffline();

        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<InheritanceHintAnalyzer>
                .Diagnostic(InheritanceHintAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("SharedOrderService"));
        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<InheritanceHintAnalyzer>
                .Diagnostic(InheritanceHintAnalyzer.DiagnosticId)
                .WithLocation(1)
                .WithArguments("SharedBillingService"));
        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<InheritanceHintAnalyzer>
                .Diagnostic(InheritanceHintAnalyzer.DiagnosticId)
                .WithLocation(2)
                .WithArguments("SharedCustomInner"));
        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<InheritanceHintAnalyzer>
                .Diagnostic(InheritanceHintAnalyzer.DiagnosticId)
                .WithLocation(3)
                .WithArguments("SharedDeliveryRpc"));

        await test.RunAsync();
    }

    [Fact]
    public async Task AlreadyInheriting_Ambiguous_ZeroCandidates_AndSkipRules_NoDiagnostic()
    {
        const string source = """
            using Muonroi.Tenancy.SiteProfile.Grpc;

            namespace Shared.Grpc
            {
                public abstract class InheritedBase { }
                public abstract class AmbiguousBase { }
                public abstract class SoloSiteBase { }

                // Concrete class inside .Grpc namespace -> skipped
                [SiteGrpcService("GEN")]
                public class GeneratedService : InheritedBase { }
            }

            namespace NonGrpc
            {
                public class RegularBase { }
                public class PlainParent { }
                public class OuterNotMatching
                {
                    public class SomethingBase { }
                }
            }

            namespace TestApp
            {
                public interface IMyInterface { }
                public class PlainObjectChild { }
                public class RegularChild : NonGrpc.RegularBase { }
                public class PlainChild : NonGrpc.PlainParent { }
                public class NonMatchingNestedChild : NonGrpc.OuterNotMatching.SomethingBase { }
                public class ConcreteBase : Shared.Grpc.InheritedBase { }

                // Already using inheritance pattern: [SiteGrpcService] inherits from shared service, not gRPC base
                public class SharedInherited : Shared.Grpc.InheritedBase { }

                [SiteGrpcService("TCI")]
                public class TciInherited : SharedInherited { }

                // Multiple (2) shared candidates for AmbiguousBase -> ambiguous, no hint
                public class SharedAmb1 : Shared.Grpc.AmbiguousBase { }
                public class SharedAmb2 : Shared.Grpc.AmbiguousBase { }

                [SiteGrpcService("TCI")]
                public class TciAmbiguous : Shared.Grpc.AmbiguousBase { }

                // Zero shared candidates for SoloSiteBase -> no hint
                [SiteGrpcService("TCI")]
                public class TciSolo : Shared.Grpc.SoloSiteBase { }
            }
            """;

        var test = new CSharpAnalyzerTest<InheritanceHintAnalyzer, DefaultVerifier>
        {
            TestState =
            {
                Sources = { ("Attr.cs", AttributeStub), ("Skip.cs", source) },
            },
        }.ConfigureOffline();

        await test.RunAsync();
    }

    [Fact]
    public async Task NoSiteGrpcServiceAttribute_NoOp()
    {
        const string source = """
            namespace TestApp
            {
                public class PlainClass { }
            }
            """;

        var test = new CSharpAnalyzerTest<InheritanceHintAnalyzer, DefaultVerifier>
        {
            TestState = { Sources = { source } },
        }.ConfigureOffline();

        await test.RunAsync();
    }
}
