namespace Muonroi.Tenancy.SiteProfile.SourceGenerators.Tests;

/// <summary>
/// Comprehensive unit tests for MSP001 <see cref="SiteIdLiteralAnalyzer"/>.
/// </summary>
public sealed class SiteIdLiteralAnalyzerTests
{
    private const string InterfaceStub = """
        namespace Muonroi.Tenancy.SiteProfile
        {
            public interface ISiteProfile
            {
                string SiteId { get; }
            }
        }
        """;

    [Fact]
    public async Task BareSiteIdLiterals_AcrossAllSiteIdPatterns_Report_MSP001()
    {
        const string source = """
            using Muonroi.Tenancy.SiteProfile;

            namespace TestApp
            {
                public abstract class AbstractProfile : ISiteProfile
                {
                    public virtual string SiteId => "ABS";
                }

                public class ArrowProfile : ISiteProfile
                {
                    public string SiteId => "TCI";
                }

                // Duplicate SiteId exercises existing-key branch
                public class DuplicateTciProfile : ISiteProfile
                {
                    public string SiteId => "TCI";
                }

                public class InitProfile : ISiteProfile
                {
                    public string SiteId { get; } = "123-site";
                }

                public class GetterBlockProfile : ISiteProfile
                {
                    public string SiteId
                    {
                        get { return ""; }
                    }
                }

                public class DynamicProfile : ISiteProfile
                {
                    private static string Compute() => "DYN";
                    public string SiteId => Compute();
                }

                public class InheritedProfile : AbstractProfile
                {
                }

                public class Consumer
                {
                    // Const field -> skipped
                    public const string TciConst = "TCI";

                    // Non-const field -> NOT skipped, reports MSP001
                    public string SiteField = {|#0:"tci"|};

                    public void Run()
                    {
                        // Bare literal matches arrow SiteId
                        var a = {|#1:"TCI"|};
                        // Bare literal matches digit-prefixed sanitized SiteId
                        var b = {|#2:"123-site"|};
                        // Bare literal matches empty SiteId -> _EMPTY
                        var c = {|#3:""|};
                        // Unrelated literal -> skipped
                        var d = "UNKNOWN";
                        // Member access on literal -> skipped
                        var e = "TCI".ToLowerInvariant();
                    }
                }
            }
            """;

        var test = new CSharpAnalyzerTest<SiteIdLiteralAnalyzer, DefaultVerifier>
        {
            TestState =
            {
                Sources = { ("ISiteProfile.cs", InterfaceStub), ("Test.cs", source) },
            },
        }.ConfigureOffline();

        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<SiteIdLiteralAnalyzer>
                .Diagnostic(SiteIdLiteralAnalyzer.DiagnosticId)
                .WithLocation(0)
                .WithArguments("TCI", "tci"));
        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<SiteIdLiteralAnalyzer>
                .Diagnostic(SiteIdLiteralAnalyzer.DiagnosticId)
                .WithLocation(1)
                .WithArguments("TCI", "TCI"));
        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<SiteIdLiteralAnalyzer>
                .Diagnostic(SiteIdLiteralAnalyzer.DiagnosticId)
                .WithLocation(2)
                .WithArguments("_123_SITE", "123-site"));
        test.ExpectedDiagnostics.Add(
            CSharpAnalyzerVerifier<SiteIdLiteralAnalyzer>
                .Diagnostic(SiteIdLiteralAnalyzer.DiagnosticId)
                .WithLocation(3)
                .WithArguments("_EMPTY", ""));

        await test.RunAsync();
    }

    [Fact]
    public async Task NoISiteProfileOrNoKnownSiteIds_NoOp()
    {
        const string noInterface = """
            namespace TestApp
            {
                public class Consumer { public string X = "TCI"; }
            }
            """;

        var test1 = new CSharpAnalyzerTest<SiteIdLiteralAnalyzer, DefaultVerifier>
        {
            TestState = { Sources = { noInterface } },
        }.ConfigureOffline();
        await test1.RunAsync();

        const string noConcreteProfiles = """
            using Muonroi.Tenancy.SiteProfile;
            namespace TestApp
            {
                public class Consumer { public string X = "TCI"; }
            }
            """;

        var test2 = new CSharpAnalyzerTest<SiteIdLiteralAnalyzer, DefaultVerifier>
        {
            TestState = { Sources = { ("ISiteProfile.cs", InterfaceStub), ("Consumer.cs", noConcreteProfiles) } },
        }.ConfigureOffline();
        await test2.RunAsync();
    }
}
