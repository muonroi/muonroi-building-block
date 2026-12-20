namespace Muonroi.RuleEngine.SourceGen.Tests;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Muonroi.RuleEngine.SourceGenerators.Analyzers;
using Muonroi.RuleEngine.SourceGenerators.CodeFixes;
using Xunit;

public sealed class MbbAnalyzersAndCodeFixesTests
{
    private static List<MetadataReference> CreateBaseReferences()
    {
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(typeof(System.Threading.AsyncLocal<>).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.JsonSerializer).Assembly.Location),
        ];
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(
        DiagnosticAnalyzer analyzer,
        string source,
        string assemblyName = "TestAssembly")
    {
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            CreateBaseReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create(analyzer));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }

    private static Document CreateWorkspaceDocument(string source)
    {
        AdhocWorkspace workspace = new();
        Project project = workspace.AddProject("TestProject", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReferences(CreateBaseReferences());
        return project.AddDocument("Test.cs", SourceText.From(source));
    }

    private static async Task<(string FixedSource, int ActionCount)> ApplyCodeFixAsync(
        DiagnosticAnalyzer analyzer,
        CodeFixProvider codeFix,
        string diagnosticId,
        string source,
        Func<ImmutableArray<Diagnostic>, Diagnostic?>? diagnosticSelector = null)
    {
        Document document = CreateWorkspaceDocument(source);
        Compilation compilation = (await document.Project.GetCompilationAsync())!;
        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create(analyzer));
        ImmutableArray<Diagnostic> diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync();

        Diagnostic? target = diagnosticSelector is not null
            ? diagnosticSelector(diagnostics)
            : diagnostics.FirstOrDefault(d => d.Id == diagnosticId);

        if (target is null)
        {
            return (source, 0);
        }

        List<CodeAction> actions = [];
        CodeFixContext context = new(document, target, (action, _) => actions.Add(action), CancellationToken.None);
        await codeFix.RegisterCodeFixesAsync(context);

        if (actions.Count == 0)
        {
            return (source, 0);
        }

        ImmutableArray<CodeActionOperation> ops = await actions[0].GetOperationsAsync(CancellationToken.None);
        ApplyChangesOperation? applyOp = ops.OfType<ApplyChangesOperation>().FirstOrDefault();
        if (applyOp is null)
        {
            return (source, actions.Count);
        }

        Document? changedDoc = applyOp.ChangedSolution.GetDocument(document.Id);
        SourceText changedText = await changedDoc!.GetTextAsync();
        return (changedText.ToString(), actions.Count);
    }

    // ======================== MBB001 ========================

    [Fact]
    public async Task MBB001_DateTimeNowAndUtcNow_InRegularAndGlobalNamespaces_ShouldReport()
    {
        string source = """
            using System;

            public class GlobalClock
            {
                public DateTime Get() => DateTime.Now;
            }

            namespace MyApp.Domain
            {
                public class OrderService
                {
                    public DateTime A() => DateTime.Now;
                    public DateTime B() => DateTime.UtcNow;
                    public DateTime C() => DateTime.Today;
                }

                public class FakeClock
                {
                    public static int Now => 1;
                    public int Get() => FakeClock.Now;
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzerAsync(new Mbb001_ForbiddenDateTimeAnalyzer(), source);
        List<Diagnostic> mbb001 = diags.Where(d => d.Id == "MBB001").ToList();

        Assert.Equal(3, mbb001.Count);
        Assert.Contains(mbb001, d => d.GetMessage().Contains("<global>"));
        Assert.Contains(mbb001, d => d.GetMessage().Contains("DateTime.Now"));
        Assert.Contains(mbb001, d => d.GetMessage().Contains("DateTime.UtcNow"));
    }

    [Fact]
    public async Task MBB001_DateTimeNow_InWrapperOrInfrastructureNamespace_ShouldNotReport()
    {
        string source = """
            using System;

            namespace MyApp.Wrappers
            {
                public class ClockWrapper { public DateTime Get() => DateTime.Now; }
            }

            namespace MyApp.Infrastructure
            {
                public class InfraClock { public DateTime Get() => DateTime.UtcNow; }
            }

            namespace MyApp.Infrastructure.Time
            {
                public class SubInfraClock { public DateTime Get() => DateTime.Now; }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzerAsync(new Mbb001_ForbiddenDateTimeAnalyzer(), source);
        Assert.DoesNotContain(diags, d => d.Id == "MBB001");
    }

    [Fact]
    public async Task MBB001_CodeFix_ReplacesDateTimeNowAndHandlesNonMemberAccessSpan()
    {
        MBB001_DateTimeCodeFix codeFix = new();
        Assert.Contains("MBB001", codeFix.FixableDiagnosticIds);
        Assert.NotNull(codeFix.GetFixAllProvider());

        string source = """
            using System;
            namespace MyApp.Domain
            {
                public class OrderService
                {
                    public DateTime Get() => DateTime.Now;
                }
            }
            """;

        (string fixedSource, int count) = await ApplyCodeFixAsync(
            new Mbb001_ForbiddenDateTimeAnalyzer(),
            codeFix,
            "MBB001",
            source);

        Assert.Equal(1, count);
        Assert.Contains("mDateTimeService.Now", fixedSource);

        // Diagnostic pointing to a non-MemberAccessExpressionSyntax should register 0 actions
        Document doc = CreateWorkspaceDocument("namespace MyApp { public class Foo { } }");
        SyntaxNode root = (await doc.GetSyntaxRootAsync())!;
        Diagnostic synthetic = Diagnostic.Create(
            new Mbb001_ForbiddenDateTimeAnalyzer().SupportedDiagnostics[0],
            root.GetLocation(),
            "DateTime.Now",
            "MyApp");
        List<CodeAction> actions = [];
        await codeFix.RegisterCodeFixesAsync(new CodeFixContext(doc, synthetic, (a, _) => actions.Add(a), CancellationToken.None));
        Assert.Empty(actions);
    }

    // ======================== MBB002 ========================

    [Fact]
    public async Task MBB002_JsonSerializer_InRegularNamespace_ShouldReport()
    {
        string source = """
            using System;
            using System.Text.Json;

            namespace MyApp.Services
            {
                public class OtherJson { public static string Serialize(object o) => ""; }

                public class MyService
                {
                    private string Local() => "";

                    public string Run(object o)
                    {
                        _ = Local();
                        _ = OtherJson.Serialize(o);
                        Func<object, JsonSerializerOptions?, string> del = JsonSerializer.Serialize;
                        return JsonSerializer.Serialize(o);
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzerAsync(new Mbb002_ForbiddenJsonSerializerAnalyzer(), source);
        List<Diagnostic> mbb002 = diags.Where(d => d.Id == "MBB002").ToList();
        Assert.NotEmpty(mbb002);
        // At least 2: delegate member access + invocation + member access inside invocation
        Assert.True(mbb002.Count >= 2);
    }

    [Fact]
    public async Task MBB002_JsonSerializer_InAllowedNamespaces_ShouldNotReport()
    {
        string source = """
            using System.Text.Json;

            namespace MyApp.Adapters.Json
            {
                public class JsonAdapter { public string S(object o) => JsonSerializer.Serialize(o); }
            }

            namespace MyApp.Wrappers
            {
                public class JsonWrapper { public string S(object o) => JsonSerializer.Serialize(o); }
            }

            namespace MyApp.Infrastructure
            {
                public class InfraJson { public string S(object o) => JsonSerializer.Serialize(o); }
            }

            namespace MyApp.Infrastructure.Serialization
            {
                public class SubInfraJson { public string S(object o) => JsonSerializer.Serialize(o); }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzerAsync(new Mbb002_ForbiddenJsonSerializerAnalyzer(), source);
        Assert.DoesNotContain(diags, d => d.Id == "MBB002");
    }

    [Fact]
    public async Task MBB002_CodeFix_ReplacesInvocationAndMemberAccessChildAndSkipsNonInvocation()
    {
        MBB002_JsonSerializerCodeFix codeFix = new();
        Assert.Contains("MBB002", codeFix.FixableDiagnosticIds);
        Assert.NotNull(codeFix.GetFixAllProvider());

        string source = """
            using System.Text.Json;
            namespace MyApp.Services
            {
                public class MyService
                {
                    public string Run(object o) => JsonSerializer.Serialize(o);
                }
            }
            """;

        // Test fixing the invocation diagnostic (longest span)
        (string fixedFromInvocation, int invCount) = await ApplyCodeFixAsync(
            new Mbb002_ForbiddenJsonSerializerAnalyzer(),
            codeFix,
            "MBB002",
            source,
            diags => diags.Where(d => d.Id == "MBB002").OrderByDescending(d => d.Location.SourceSpan.Length).FirstOrDefault());

        Assert.Equal(1, invCount);
        Assert.Contains("mJsonSerializeService.Serialize(/* value */)", fixedFromInvocation);

        // Test fixing the member-access diagnostic (shorter span, resolved via FirstAncestorOrSelf)
        (string fixedFromMember, int memCount) = await ApplyCodeFixAsync(
            new Mbb002_ForbiddenJsonSerializerAnalyzer(),
            codeFix,
            "MBB002",
            source,
            diags => diags.Where(d => d.Id == "MBB002").OrderBy(d => d.Location.SourceSpan.Length).FirstOrDefault());

        Assert.Equal(1, memCount);
        Assert.Contains("mJsonSerializeService.Serialize(/* value */)", fixedFromMember);

        // Test member access NOT inside an invocation (delegate conversion) -> no fix
        string delegateSource = """
            using System;
            using System.Text.Json;
            namespace MyApp.Services
            {
                public class MyService
                {
                    public Func<object, JsonSerializerOptions?, string> Get() => JsonSerializer.Serialize;
                }
            }
            """;

        (_, int noInvCount) = await ApplyCodeFixAsync(
            new Mbb002_ForbiddenJsonSerializerAnalyzer(),
            codeFix,
            "MBB002",
            delegateSource);

        Assert.Equal(0, noInvCount);
    }

    // ======================== MBB003 ========================

    [Fact]
    public async Task MBB003_DirectDbContextInheritance_ShouldReportAndRespectExemptions()
    {
        string source = """
            namespace Microsoft.EntityFrameworkCore
            {
                public class DbContext { }
            }

            namespace Muonroi.Data.EntityFrameworkCore.Entity
            {
                public class MDbContext : Microsoft.EntityFrameworkCore.DbContext { }
            }

            namespace MyApp.Data
            {
                public interface IMarker { }
                public struct ValueData { }
                public class PlainClass { }

                // Named MDbContext -> exempt
                public class MDbContext : Microsoft.EntityFrameworkCore.DbContext { }

                // Inherits from Muonroi MDbContext -> exempt
                public class GoodContext : Muonroi.Data.EntityFrameworkCore.Entity.MDbContext { }

                // Direct DbContext inheritance -> SHOULD REPORT
                public class BadContext : Microsoft.EntityFrameworkCore.DbContext { }
            }

            namespace MyApp.Infrastructure
            {
                public class InfraContext : Microsoft.EntityFrameworkCore.DbContext { }
            }

            namespace MyApp.Infrastructure.Persistence
            {
                public class SubInfraContext : Microsoft.EntityFrameworkCore.DbContext { }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzerAsync(new Mbb003_ForbiddenDbContextAnalyzer(), source);
        List<Diagnostic> mbb003 = diags.Where(d => d.Id == "MBB003").ToList();

        Assert.Contains(mbb003, d => d.GetMessage().Contains("Type 'BadContext'"));
        Assert.DoesNotContain(mbb003, d => d.GetMessage().Contains("Type 'GoodContext'"));
        Assert.DoesNotContain(mbb003, d => d.GetMessage().Contains("Type 'MDbContext'"));
        Assert.DoesNotContain(mbb003, d => d.GetMessage().Contains("Type 'InfraContext'"));
        Assert.DoesNotContain(mbb003, d => d.GetMessage().Contains("Type 'SubInfraContext'"));
    }

    // ======================== MBB004 ========================

    [Fact]
    public async Task MBB004_AsyncLocal_ShouldReportOutsideContextAndExemptContextNamespace()
    {
        string source = """
            using System.Threading;

            public class GlobalAsyncLocal
            {
                private readonly AsyncLocal<string> _global = new AsyncLocal<string>();
            }

            namespace MyApp.Services
            {
                public class BadService
                {
                    private readonly AsyncLocal<int> _field = new AsyncLocal<int>();
                    private readonly AsyncLocal<int>? _declOnly;
                    private readonly object _other = new object();
                    public void Use()
                    {
                        var local = new AsyncLocal<string>();
                        _ = _field;
                        _ = _declOnly;
                        _ = _other;
                        _ = local;
                    }
                }
            }

            namespace Muonroi.Core.Abstractions.Context
            {
                public class AllowedContext
                {
                    private readonly AsyncLocal<string> _ok = new AsyncLocal<string>();
                }
            }

            namespace Muonroi.Core.Abstractions.Context.Internal
            {
                public class AllowedSubContext
                {
                    private readonly AsyncLocal<string> _ok = new AsyncLocal<string>();
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzerAsync(new Mbb004_ForbiddenAsyncLocalAnalyzer(), source);
        List<Diagnostic> mbb004 = diags.Where(d => d.Id == "MBB004").ToList();

        Assert.True(mbb004.Count >= 5);
        Assert.Contains(mbb004, d => d.GetMessage().Contains("<global>"));
        Assert.Contains(mbb004, d => d.GetMessage().Contains("MyApp.Services"));
        Assert.DoesNotContain(mbb004, d => d.GetMessage().Contains("Muonroi.Core.Abstractions.Context"));
    }

    // ======================== MBB006 ========================

    [Fact]
    public async Task MBB006_MissingTierGuard_ShouldReportUnguardedAndAllowGuarded()
    {
        string source = """
            using System;

            namespace MyApp.Setup
            {
                public class Builder
                {
                    public int AddMassTransit() => 0;
                    public int AddGrpcServer() => 0;
                    public int AddRedis() => 0;
                    public int AddMessageBus() => 0;
                    public int AddRuleEngineStore() => 0;
                    public int AddObservability() => 0;
                    public int AddCustom() => 0;
                    public void EnsureFeatureOrThrow(string name) { }
                }

                public class Registration
                {
                    // Not inside a MethodDeclarationSyntax (field initializer) -> ignored
                    private readonly int _fieldInit = AddRedis();

                    public static int AddRedis() => 0;

                    // Direct identifier invocation without guard -> MBB006
                    public void DirectCall()
                    {
                        AddRedis();
                    }

                    // Member access invocation without guard -> MBB006
                    public void Unguarded(Builder b)
                    {
                        b.AddMassTransit();
                        b.AddGrpcServer();
                        b.AddMessageBus();
                        b.AddRuleEngineStore();
                        b.AddObservability();
                        b.AddCustom();
                        ((Action)(() => { }))();
                    }

                    // Expression-bodied method (Body is null) -> MBB006
                    public int ExpressionBodied(Builder b) => b.AddRedis();

                    // Guarded method -> NO MBB006
                    public void Guarded(Builder b)
                    {
                        b.EnsureFeatureOrThrow("Redis");
                        b.AddRedis();
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzerAsync(new Mbb006_MissingTierGuardAnalyzer(), source);
        List<Diagnostic> mbb006 = diags.Where(d => d.Id == "MBB006").ToList();

        // DirectCall (1) + Unguarded (5 guarded calls) + ExpressionBodied (1) = 7
        Assert.Equal(7, mbb006.Count);
        Assert.DoesNotContain(mbb006, d => d.GetMessage().Contains("Guarded"));
        Assert.DoesNotContain(mbb006, d => d.GetMessage().Contains("AddCustom"));
    }

    // ======================== MBB007 ========================

    [Fact]
    public async Task MBB007_SerilogLogContextPushProperty_ShouldReportOutsideAllowedNamespaces()
    {
        string source = """
            using System;

            namespace Serilog.Context
            {
                public static class LogContext
                {
                    public static IDisposable PushProperty(string name, object value) => null!;
                    public static void Reset() { }
                }
            }

            namespace MyApp.Other
            {
                public static class FakeContext
                {
                    public static void PushProperty(string name, object value) { }
                }

                public class BadLogger
                {
                    private static void PushProperty(string a, object b) { }

                    public void Log()
                    {
                        PushProperty("a", 1); // identifier, not member access
                        FakeContext.PushProperty("a", 1); // wrong containing type
                        Serilog.Context.LogContext.Reset(); // wrong method name
                        UnknownType.PushProperty("a", 1); // unresolved symbol
                        Serilog.Context.LogContext.PushProperty("k", "v"); // SHOULD REPORT
                    }
                }
            }

            namespace Muonroi.Observability
            {
                public class Obs1 { public void Run() => Serilog.Context.LogContext.PushProperty("k", "v"); }
            }

            namespace Muonroi.Observability.Tracing
            {
                public class Obs2 { public void Run() => Serilog.Context.LogContext.PushProperty("k", "v"); }
            }

            namespace Muonroi.Logging
            {
                public class Log1 { public void Run() => Serilog.Context.LogContext.PushProperty("k", "v"); }
            }

            namespace Muonroi.Logging.Core
            {
                public class Log2 { public void Run() => Serilog.Context.LogContext.PushProperty("k", "v"); }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzerAsync(new Mbb007_ForbiddenSerilogContextAnalyzer(), source);
        List<Diagnostic> mbb007 = diags.Where(d => d.Id == "MBB007").ToList();

        Assert.Single(mbb007);
    }

    // ======================== MBB008 / MBB009 / MBB010 Edge Cases ========================

    [Fact]
    public async Task MBB008_Analyzer_AllGuardShapesAndMemberReferenceKinds()
    {
        string source = """
            using System;

            namespace Muonroi.Core
            {
                public enum MCapability { Logging, RuleEngine, MultiTenant, Auth, Governance }
                public interface IMEcosystemRegistry
                {
                    bool Has(MCapability cap);
                    bool Has(MCapability cap, bool extra);
                    bool Other(MCapability cap);
                }
            }

            namespace Muonroi.Auth
            {
                public class AuthHelper
                {
                    public static int StaticField = 1;
                    public static int StaticProp => 2;
                    public static bool StaticMethod() => true;
                }
            }

            namespace Muonroi.Logging
            {
                using Muonroi.Core;
                using Muonroi.Auth;

                public class LoggingSetup
                {
                    // Outside method -> ignored
                    private static readonly int FieldRef = AuthHelper.StaticField;

                    private static bool Has(MCapability cap) => true;

                    public void AddMLoggingGuarded(IMEcosystemRegistry registry)
                    {
                        // Ternary guard
                        object? a = registry.Has(MCapability.Auth) ? new AuthHelper() : null;

                        // Logical-and guard with fully qualified Muonroi.Core.MCapability.Auth
                        bool b = registry.Has(Muonroi.Core.MCapability.Auth) && AuthHelper.StaticMethod();

                        // Bare Has() guard
                        if (Has(MCapability.Auth))
                        {
                            _ = AuthHelper.StaticProp;
                        }

                        // Negated early-exit with return statement
                        if (!registry.Has(MCapability.Auth)) return;
                        _ = AuthHelper.StaticField;
                        _ = (a, b);
                    }

                    public void AddMLoggingNegatedBlockThrow(IMEcosystemRegistry registry)
                    {
                        if (!registry.Has(MCapability.Auth))
                        {
                            throw new InvalidOperationException();
                        }

                        _ = AuthHelper.StaticProp;
                    }

                    public void AddMLoggingUnguarded(IMEcosystemRegistry registry)
                    {
                        // Non-exiting block + unrelated Has overload + delegate call -> NOT guarded
                        if (!registry.Has(MCapability.Auth))
                        {
                            int x = 1;
                            _ = x;
                        }

                        if (registry.Has(MCapability.Auth, true) || registry.Other(MCapability.Auth) || ((Func<bool>)(() => true))())
                        {
                            _ = AuthHelper.StaticField;
                            _ = AuthHelper.StaticProp;
                            _ = AuthHelper.StaticMethod();
                        }
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzerAsync(new Mbb008_CrossCapabilityAnalyzer(), source);
        List<Diagnostic> mbb008 = diags.Where(d => d.Id == "MBB008").ToList();

        Assert.NotEmpty(mbb008);
        Assert.All(mbb008, d => Assert.Contains("AddMLoggingUnguarded", d.GetMessage()));
    }

    [Fact]
    public async Task MBB008_009_010_CodeFixes_MetadataAndEdgeBranches()
    {
        // MBB008 CodeFix: metadata + missing capability property + no ancestor statement
        MBB008_CrossCapabilityCodeFix fix008 = new();
        Assert.Contains("MBB008", fix008.FixableDiagnosticIds);
        Assert.NotNull(fix008.GetFixAllProvider());

        Document doc008 = CreateWorkspaceDocument("namespace Muonroi.Logging { public class C { } }");
        SyntaxNode root008 = (await doc008.GetSyntaxRootAsync())!;
        DiagnosticDescriptor desc008 = new Mbb008_CrossCapabilityAnalyzer().SupportedDiagnostics[0];
        List<CodeAction> actions008 = [];

        // Missing "Capability" property
        await fix008.RegisterCodeFixesAsync(new CodeFixContext(
            doc008,
            Diagnostic.Create(desc008, root008.GetLocation(), "T", "Auth", "AddMLog"),
            (a, _) => actions008.Add(a),
            CancellationToken.None));
        Assert.Empty(actions008);

        // With "Capability" property, but node has no ancestor StatementSyntax
        await fix008.RegisterCodeFixesAsync(new CodeFixContext(
            doc008,
            Diagnostic.Create(
                desc008,
                root008.GetLocation(),
                ImmutableDictionary<string, string?>.Empty.Add("Capability", "Auth"),
                "T",
                "Auth",
                "AddMLog"),
            (a, _) => actions008.Add(a),
            CancellationToken.None));
        Assert.Empty(actions008);

        // MBB009 CodeFix: metadata + already has using + unqualified exception name + non-creation node
        MBB009_ForbiddenRawExceptionCodeFix fix009 = new();
        Assert.Contains("MBB009", fix009.FixableDiagnosticIds);
        Assert.NotNull(fix009.GetFixAllProvider());

        string source009 = """
            using System;
            using Muonroi.Core.Abstractions.Exceptions;

            namespace Muonroi.Core.Abstractions.Exceptions
            {
                public class MException : Exception { }
                public class MArgumentException : MException { public MArgumentException(string m) { } }
            }

            namespace Muonroi.Svc
            {
                public class Svc
                {
                    public void Run() { throw new ArgumentException("bad"); }
                }
            }
            """;

        (string fixed009, int count009) = await ApplyCodeFixAsync(
            new Mbb009_ForbiddenRawExceptionAnalyzer(),
            fix009,
            "MBB009",
            source009);
        Assert.Equal(1, count009);
        Assert.Contains("new MArgumentException(", fixed009);

        // Non-ObjectCreation node -> 0 actions
        Document doc009 = CreateWorkspaceDocument("namespace Muonroi.Svc { public class C { } }");
        SyntaxNode root009 = (await doc009.GetSyntaxRootAsync())!;
        DiagnosticDescriptor desc009 = new Mbb009_ForbiddenRawExceptionAnalyzer().SupportedDiagnostics[0];
        List<CodeAction> actions009 = [];
        await fix009.RegisterCodeFixesAsync(new CodeFixContext(
            doc009,
            Diagnostic.Create(desc009, root009.GetLocation(), "ArgumentException"),
            (a, _) => actions009.Add(a),
            CancellationToken.None));
        Assert.Empty(actions009);

        // MBB010 CodeFix: metadata + empty body + already has using + non-param + ctor param
        MBB010_MissingGuardCodeFix fix010 = new();
        Assert.Contains("MBB010", fix010.FixableDiagnosticIds);
        Assert.NotNull(fix010.GetFixAllProvider());

        string source010 = """
            using Muonroi.Core.Abstractions.Guards;

            namespace Muonroi.Core.Abstractions.Guards
            {
                public static class MGuard { public static void NotNull(object? o, string n) { } }
            }

            namespace Muonroi.Svc
            {
                public class Svc
                {
                    public void EmptyMethod(string input)
                    {
                    }
                }
            }
            """;

        (string fixed010, int count010) = await ApplyCodeFixAsync(
            new Mbb010_MissingGuardAnalyzer(),
            fix010,
            "MBB010",
            source010,
            diags => diags.FirstOrDefault(d => d.Id == "MBB010" && d.GetMessage().Contains("EmptyMethod")));
        Assert.Equal(1, count010);
        Assert.Contains("MGuard.NotNull(input, nameof(input));", fixed010);

        // Non-parameter node & constructor parameter -> 0 actions
        Document doc010 = CreateWorkspaceDocument("namespace Muonroi.Svc { public class C { public C(string p) { } } }");
        SyntaxNode root010 = (await doc010.GetSyntaxRootAsync())!;
        DiagnosticDescriptor desc010 = new Mbb010_MissingGuardAnalyzer().SupportedDiagnostics[0];
        List<CodeAction> actions010 = [];

        await fix010.RegisterCodeFixesAsync(new CodeFixContext(
            doc010,
            Diagnostic.Create(desc010, root010.GetLocation(), "p", "C"),
            (a, _) => actions010.Add(a),
            CancellationToken.None));

        SyntaxNode ctorParam = root010.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax>().First();
        await fix010.RegisterCodeFixesAsync(new CodeFixContext(
            doc010,
            Diagnostic.Create(desc010, ctorParam.GetLocation(), "p", "C"),
            (a, _) => actions010.Add(a),
            CancellationToken.None));

        Assert.Empty(actions010);
    }
}
