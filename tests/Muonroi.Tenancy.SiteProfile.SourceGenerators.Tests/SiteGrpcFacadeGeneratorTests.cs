namespace Muonroi.Tenancy.SiteProfile.SourceGenerators.Tests;

/// <summary>
/// Comprehensive unit tests for <see cref="SiteGrpcFacadeGenerator"/> covering:
/// - SharedClient only and SharedClient + multiple ExtendClients
/// - Collision resolution (extend wins + comment emission)
/// - Base facade interface inheritance (grandparent -> parent -> child, skipping inherited methods in interface)
/// - RPC filtering (accessibility, static, Async suffix, object methods, property accessors,
///   streaming vs unary, 1 vs 2 vs 0 generic args, parameterless methods, duplicates, base client inheritance)
/// - Diagnostic output file (__SiteGrpcFacadeGenerator.Diag.g.cs) when attribute missing or SharedClient null
/// - Global namespace vs named namespace, interface names with/without leading 'I'
/// </summary>
public sealed class SiteGrpcFacadeGeneratorTests
{
    private const string GrpcAndAttributeStubs = """
        using System;

        namespace Grpc.Core
        {
            public sealed class AsyncUnaryCall<TResponse> { }
            public sealed class AsyncServerStreamingCall<TResponse> { }
            public sealed class AsyncClientStreamingCall<TRequest, TResponse> { }
            public sealed class AsyncDuplexStreamingCall<TRequest, TResponse> { }
            public sealed class AsyncUnaryCall { }
            public sealed class AsyncUnaryCall<T1, T2, T3> { }
        }

        namespace Muonroi.Tenancy.SiteProfile.Grpc
        {
            [AttributeUsage(AttributeTargets.Interface, AllowMultiple = false, Inherited = false)]
            public sealed class GenerateSiteGrpcFacadeAttribute : Attribute
            {
                public Type? SharedClient { get; set; }
                public Type[]? ExtendClients { get; set; }
            }
        }
        """;

    private static GeneratorDriverRunResult RunGenerator(params string[] sources)
    {
        var allSources = new List<string> { GrpcAndAttributeStubs };
        allSources.AddRange(sources);

        var syntaxTrees = allSources.Select(s => CSharpSyntaxTree.ParseText(s)).ToArray();

        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            syntaxTrees,
            OfflineTestReferences.BclReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new SiteGrpcFacadeGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult();
    }

    [Fact]
    public void SharedAndExtendClients_WithCollisionsAndStreaming_EmitsInterfaceAndFacade()
    {
        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Grpc.Core;
            using Muonroi.Tenancy.SiteProfile.Grpc;

            namespace TestApp.Grpc
            {
                public class OrderReq { }
                public class OrderResp { }
                public class StreamReq { }
                public class StreamResp { }
                public class BaseReq { }
                public class BaseResp { }

                public class BaseGrpcClient
                {
                    public AsyncUnaryCall<BaseResp> BasePingAsync(BaseReq req, CancellationToken ct = default) => default!;
                    // Shadowed in derived SharedClient — tests base-method dedup
                    public AsyncUnaryCall<OrderResp> GetOrderAsync(OrderReq req, CancellationToken ct = default) => default!;
                }

                public class SharedOrderClient : BaseGrpcClient
                {
                    public int SomeField;
                    public AsyncUnaryCall<OrderResp> PropAsync { get; set; } = default!;

                    private AsyncUnaryCall<OrderResp> PrivateCallAsync(OrderReq req) => default!;
                    public static AsyncUnaryCall<OrderResp> StaticCallAsync(OrderReq req) => default!;
                    public AsyncUnaryCall<OrderResp> SyncMethod(OrderReq req) => default!;
                    public Task<OrderResp> NonGrpcReturnAsync(OrderReq req) => default!;
                    public int[] ArrayReturnAsync(OrderReq req) => default!;
                    public AsyncUnaryCall ZeroGenericArgsAsync(OrderReq req) => default!;
                    public AsyncUnaryCall<int, int, int> ThreeGenericArgsAsync(OrderReq req) => default!;
                    public AsyncUnaryCall<OrderResp> ParameterlessAsync() => default!;

                    public new AsyncUnaryCall<OrderResp> GetOrderAsync(OrderReq req, CancellationToken ct = default) => default!;
                    // Second overload with same name — deduped
                    public AsyncUnaryCall<OrderResp> GetOrderAsync(OrderReq req) => default!;

                    public AsyncUnaryCall<OrderResp> SharedOnlyAsync(OrderReq req, CancellationToken ct = default) => default!;
                    public AsyncServerStreamingCall<StreamResp> StreamOrdersAsync(StreamReq req, CancellationToken ct = default) => default!;
                    public AsyncClientStreamingCall<StreamReq, StreamResp> UploadOrdersAsync(StreamReq req, CancellationToken ct = default) => default!;
                    public AsyncDuplexStreamingCall<StreamReq, StreamResp> ChatOrdersAsync(StreamReq req, CancellationToken ct = default) => default!;
                }

                public class ExtendClientOne
                {
                    // Collides with SharedOrderClient.GetOrderAsync -> extend wins
                    public AsyncUnaryCall<OrderResp> GetOrderAsync(OrderReq req, CancellationToken ct = default) => default!;
                    public AsyncUnaryCall<OrderResp> ExtendOneOnlyAsync(OrderReq req, CancellationToken ct = default) => default!;
                }

                public class ExtendClientTwo
                {
                    public AsyncUnaryCall<OrderResp> ExtendTwoOnlyAsync(OrderReq req, CancellationToken ct = default) => default!;
                }

                [GenerateSiteGrpcFacade(
                    SharedClient = typeof(SharedOrderClient),
                    ExtendClients = new[] { typeof(ExtendClientOne), typeof(ExtendClientTwo) })]
                public partial interface ITciOrderClient
                {
                }
            }
            """;

        var result = RunGenerator(source);

        var ifaceTree = result.GeneratedTrees.FirstOrDefault(t => t.FilePath.EndsWith("ITciOrderClient.Facade.g.cs", StringComparison.Ordinal));
        var implTree = result.GeneratedTrees.FirstOrDefault(t => t.FilePath.EndsWith("TciOrderClientFacade.g.cs", StringComparison.Ordinal));
        Assert.NotNull(ifaceTree);
        Assert.NotNull(implTree);

        var ifaceText = ifaceTree!.ToString();
        Assert.Contains("namespace TestApp.Grpc;", ifaceText);
        Assert.Contains("public partial interface ITciOrderClient", ifaceText);
        Assert.Contains("SharedOnlyAsync(TestApp.Grpc.OrderReq request", ifaceText);
        Assert.Contains("BasePingAsync(TestApp.Grpc.BaseReq request", ifaceText);
        Assert.Contains("StreamOrdersAsync(TestApp.Grpc.StreamReq request", ifaceText);
        Assert.Contains("UploadOrdersAsync(TestApp.Grpc.StreamReq request", ifaceText);
        Assert.Contains("ChatOrdersAsync(TestApp.Grpc.StreamReq request", ifaceText);
        Assert.Contains("GetOrderAsync(TestApp.Grpc.OrderReq request", ifaceText);
        Assert.Contains("ExtendOneOnlyAsync(TestApp.Grpc.OrderReq request", ifaceText);
        Assert.Contains("ExtendTwoOnlyAsync(TestApp.Grpc.OrderReq request", ifaceText);
        Assert.DoesNotContain("PrivateCallAsync", ifaceText);
        Assert.DoesNotContain("StaticCallAsync", ifaceText);
        Assert.DoesNotContain("SyncMethod", ifaceText);
        Assert.DoesNotContain("NonGrpcReturnAsync", ifaceText);
        Assert.DoesNotContain("ArrayReturnAsync", ifaceText);
        Assert.DoesNotContain("ZeroGenericArgsAsync", ifaceText);
        Assert.DoesNotContain("ThreeGenericArgsAsync", ifaceText);
        Assert.DoesNotContain("ParameterlessAsync", ifaceText);
        Assert.DoesNotContain("get_PropAsync", ifaceText);

        var implText = implTree!.ToString();
        Assert.Contains("public sealed class TciOrderClientFacade : ITciOrderClient", implText);
        Assert.Contains("private readonly TestApp.Grpc.SharedOrderClient _shared;", implText);
        Assert.Contains("private readonly TestApp.Grpc.ExtendClientOne _extend0;", implText);
        Assert.Contains("private readonly TestApp.Grpc.ExtendClientTwo _extend1;", implText);
        Assert.Contains("// Collision: GetOrderAsync", implText);
        Assert.Contains("return await _extend0.GetOrderAsync(request, cancellationToken: cancellationToken);", implText);
        Assert.Contains("return await _extend1.ExtendTwoOnlyAsync(request, cancellationToken: cancellationToken);", implText);
        Assert.Contains("return await _shared.SharedOnlyAsync(request, cancellationToken: cancellationToken);", implText);
    }

    [Fact]
    public void InheritedFacadeInterfaces_SkipsParentMethodsInChildInterface_ButEmitsAllInChildFacade()
    {
        const string source = """
            using System.Threading;
            using Grpc.Core;
            using Muonroi.Tenancy.SiteProfile.Grpc;

            namespace TestApp.Hierarchy
            {
                public class Req { }
                public class Resp { }

                public interface INonFacadeBase { }

                public class GrandClient
                {
                    public AsyncUnaryCall<Resp> GrandRpcAsync(Req r, CancellationToken ct = default) => default!;
                }

                public class ParentSharedClient
                {
                    public AsyncUnaryCall<Resp> ParentSharedRpcAsync(Req r, CancellationToken ct = default) => default!;
                }

                public class ParentExtendClient
                {
                    public AsyncUnaryCall<Resp> ParentExtendRpcAsync(Req r, CancellationToken ct = default) => default!;
                }

                public class ChildSharedClient
                {
                    public AsyncUnaryCall<Resp> GrandRpcAsync(Req r, CancellationToken ct = default) => default!;
                    public AsyncUnaryCall<Resp> ParentSharedRpcAsync(Req r, CancellationToken ct = default) => default!;
                    public AsyncUnaryCall<Resp> ChildSharedRpcAsync(Req r, CancellationToken ct = default) => default!;
                }

                public class ChildExtendClient
                {
                    public AsyncUnaryCall<Resp> ParentExtendRpcAsync(Req r, CancellationToken ct = default) => default!;
                    public AsyncUnaryCall<Resp> ChildExtendRpcAsync(Req r, CancellationToken ct = default) => default!;
                }

                [GenerateSiteGrpcFacade(SharedClient = typeof(GrandClient))]
                public partial interface IGrandFacade { }

                [GenerateSiteGrpcFacade(SharedClient = typeof(ParentSharedClient), ExtendClients = new[] { typeof(ParentExtendClient) })]
                public partial interface IParentFacade : IGrandFacade, INonFacadeBase { }

                [GenerateSiteGrpcFacade(SharedClient = typeof(ChildSharedClient), ExtendClients = new[] { typeof(ChildExtendClient) })]
                public partial interface IChildFacade : IParentFacade { }
            }
            """;

        var result = RunGenerator(source);

        var childIface = result.GeneratedTrees.FirstOrDefault(t => t.FilePath.EndsWith("IChildFacade.Facade.g.cs", StringComparison.Ordinal));
        var childImpl = result.GeneratedTrees.FirstOrDefault(t => t.FilePath.EndsWith("ChildFacadeFacade.g.cs", StringComparison.Ordinal));
        Assert.NotNull(childIface);
        Assert.NotNull(childImpl);

        var childIfaceText = childIface!.ToString();
        // Child interface should ONLY declare own methods, skipping inherited ones
        Assert.Contains("ChildSharedRpcAsync", childIfaceText);
        Assert.Contains("ChildExtendRpcAsync", childIfaceText);
        Assert.DoesNotContain("GrandRpcAsync", childIfaceText);
        Assert.DoesNotContain("ParentSharedRpcAsync", childIfaceText);
        Assert.DoesNotContain("ParentExtendRpcAsync", childIfaceText);

        // Child facade implementation must still implement ALL methods
        var childImplText = childImpl!.ToString();
        Assert.Contains("GrandRpcAsync", childImplText);
        Assert.Contains("ParentSharedRpcAsync", childImplText);
        Assert.Contains("ParentExtendRpcAsync", childImplText);
        Assert.Contains("ChildSharedRpcAsync", childImplText);
        Assert.Contains("ChildExtendRpcAsync", childImplText);
    }

    [Fact]
    public void GlobalNamespaceAndNoLeadingI_AndDiagnosticCases_HandledCorrectly()
    {
        const string source = """
            using System;
            using System.Threading;
            using Grpc.Core;
            using Muonroi.Tenancy.SiteProfile.Grpc;

            public class GlobalReq { }
            public class GlobalResp { }

            public class GlobalSharedClient
            {
                public AsyncUnaryCall<GlobalResp> PingAsync(GlobalReq r, CancellationToken ct = default) => default!;
            }

            // Interface name does NOT start with 'I', in global namespace
            [GenerateSiteGrpcFacade(SharedClient = typeof(GlobalSharedClient))]
            public partial interface OrderGatewayClient { }

            // Single-character interface name 'I'
            [GenerateSiteGrpcFacade(SharedClient = typeof(GlobalSharedClient))]
            public partial interface I { }

            // Partial interface with unrelated attribute -> emits diagnostic file
            [Obsolete("other")]
            public partial interface IUnrelatedPartial { }

            // Partial interface with [GenerateSiteGrpcFacade] but missing SharedClient -> emits diagnostic file
            [GenerateSiteGrpcFacade(ExtendClients = new[] { typeof(GlobalSharedClient) })]
            public partial interface IMissingShared { }

            // Non-partial interface with attribute -> ignored by syntax predicate
            [GenerateSiteGrpcFacade(SharedClient = typeof(GlobalSharedClient))]
            public interface INonPartial { }

            // Partial interface without attributes -> ignored by syntax predicate
            public partial interface INoAttributes { }
            """;

        var result = RunGenerator(source);

        var gwImpl = result.GeneratedTrees.FirstOrDefault(t => t.FilePath.EndsWith("OrderGatewayClientFacade.g.cs", StringComparison.Ordinal));
        Assert.NotNull(gwImpl);
        Assert.DoesNotContain("namespace ", gwImpl!.ToString());
        Assert.Contains("public sealed class OrderGatewayClientFacade : OrderGatewayClient", gwImpl.ToString());

        var singleCharImpl = result.GeneratedTrees.FirstOrDefault(t => t.FilePath.EndsWith("IFacade.g.cs", StringComparison.Ordinal));
        Assert.NotNull(singleCharImpl);
        Assert.Contains("public sealed class IFacade : I", singleCharImpl!.ToString());

        var diagTree = result.GeneratedTrees.FirstOrDefault(t => t.FilePath.EndsWith("__SiteGrpcFacadeGenerator.Diag.g.cs", StringComparison.Ordinal));
        Assert.NotNull(diagTree);
        var diagText = diagTree!.ToString();
        Assert.Contains("[IUnrelatedPartial] No GenerateSiteGrpcFacade attribute found", diagText);
        Assert.Contains("[IMissingShared] SharedClient is null", diagText);
    }

    [Fact]
    public void NoMatchingInterfaces_EmitsNothing()
    {
        const string source = """
            namespace TestApp
            {
                public class RegularClass { }
            }
            """;

        var result = RunGenerator(source);
        Assert.Empty(result.GeneratedTrees);
    }
}
