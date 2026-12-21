namespace Muonroi.RuleGen.Mcp.Tests;

[Collection("NonParallel")]
public sealed class ComplianceAndOssBoundaryTests
{
    private readonly MJsonSerializeService _jsonService = new();

    [Fact]
    public async Task ComplianceScanner_EmptyDirectory_And_NonExistentPath_Returns_NoneMode()
    {
        using TestWorkspace workspace = new();
        string missingPath = Path.Combine(workspace.RootPath, "does-not-exist");

        CheckMbbViolationsTool tool = new(new ComplianceScanner(), _jsonService);
        string payload = await tool.ExecuteAsync([workspace.RootPath, missingPath], ct: CancellationToken.None);

        JsonElement root = JsonSerializer.Deserialize<JsonElement>(payload);
        Assert.Equal("none", root.GetProperty("AnalysisMode").GetString());
        Assert.Empty(root.GetProperty("Violations").EnumerateArray());
        Assert.Empty(root.GetProperty("AnalyzedFiles").EnumerateArray());
        Assert.Contains(
            root.GetProperty("Notes").EnumerateArray().Select(x => x.GetString()),
            note => note is not null && note.Contains("No C# or project files matched", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ComplianceScanner_DirectFiles_Exclusions_Patterns_And_All_Skip_Rules()
    {
        using TestWorkspace workspace = new();

        string violationsCs = workspace.WriteFile(
            "AppViolations.cs",
            """
            using System;
            using System.Threading;

            namespace Sample.Feature;

            public sealed class AppDb : DbContext
            {
                private readonly AsyncLocal<string> _local = new();
                public void Run()
                {
                    _ = DateTime.Now;
                    _ = DateTime.Today; // MBB001-exempt: unit test
                    _ = JsonSerializer.Serialize(new { A = 1 });
                    LogContext.PushProperty("k", "v");
                }
            }
            """);

        // Top-level file with no namespace declaration
        string topLevelCs = workspace.WriteFile(
            "TopLevel.cs",
            """
            var x = 1;
            """);

        // MBB001 exemptions by filename and namespace
        _ = workspace.WriteFile(
            "MDateTimeService.cs",
            """
            namespace Sample.Clock;
            public class MDateTimeService { public DateTime Now() => DateTime.UtcNow; }
            """);
        _ = workspace.WriteFile(
            "CoreTime.cs",
            """
            namespace Muonroi.Core.Time;
            public class CoreTime { public DateTime Now() => DateTime.UtcNow; }
            """);

        // MBB002 exemptions by filename and PolicySigner/Program.cs, plus non-PolicySigner Program.cs
        _ = workspace.WriteFile(
            "DecisionTableJsonSerializer.cs",
            """
            namespace Sample.Dt;
            public class DecisionTableJsonSerializer { public string S(object o) => JsonSerializer.Serialize(o); }
            """);
        _ = workspace.WriteFile(
            "DecisionTableToJsonConverter.cs",
            """
            namespace Sample.Dt;
            public class DecisionTableToJsonConverter { public string S(object o) => JsonSerializer.Serialize(o); }
            """);
        _ = workspace.WriteFile(
            Path.Combine("PolicySigner", "Program.cs"),
            """
            namespace Sample.PolicySigner;
            public class Program { public string S(object o) => JsonSerializer.Serialize(o); }
            """);
        _ = workspace.WriteFile(
            Path.Combine("OtherApp", "Program.cs"),
            """
            namespace Sample.OtherApp;
            public class Program { public string S(object o) => JsonSerializer.Serialize(o); }
            """);

        // MBB004 exemption by namespace
        _ = workspace.WriteFile(
            "ContextHolder.cs",
            """
            namespace Muonroi.Core.Abstractions.Context;
            public class ContextHolder { private readonly AsyncLocal<string> _a = new(); }
            """);

        // MBB006 guarded and exempt files
        _ = workspace.WriteFile(
            "GuardedBootstrap.cs",
            """
            namespace Sample.Bootstrap;
            public static class GuardedBootstrap
            {
                public static void Add(object s)
                {
                    EnsureFeatureOrThrow("bus");
                    s.AddMassTransit();
                }
            }
            """);
        _ = workspace.WriteFile(
            "ExemptBootstrap.cs",
            """
            namespace Sample.Bootstrap;
            public static class ExemptBootstrap
            {
                public static void Add(object s)
                {
                    s.AddRedis(); // MBB006-exempt: free tier
                }
            }
            """);

        // MBB007 exemptions by Muonroi.Logging and Muonroi.Observability namespaces
        _ = workspace.WriteFile(
            "LoggingAdapter.cs",
            """
            namespace Muonroi.Logging.Internal;
            public class LoggingAdapter { public void P() => LogContext.PushProperty("a", "b"); }
            """);
        _ = workspace.WriteFile(
            "ObservabilityAdapter.cs",
            """
            namespace Muonroi.Observability.Internal;
            public class ObservabilityAdapter { public void P() => LogContext.PushProperty("a", "b"); }
            """);

        // Non-Abstractions .csproj (should NOT report MBB005)
        string regularCsproj = workspace.WriteFile(
            "Sample.App.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Microsoft.EntityFrameworkCore" Version="8.0.0" />
              </ItemGroup>
            </Project>
            """);

        // Excluded files (both .cs and .csproj)
        _ = workspace.WriteFile(
            Path.Combine("obj", "Ignored.cs"),
            """
            namespace Ignored;
            public class Ignored { public DateTime Now() => DateTime.UtcNow; }
            """);
        _ = workspace.WriteFile(
            Path.Combine("obj", "Ignored.Abstractions.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Hangfire" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);

        // Unrelated non-.cs/.csproj file
        string readmePath = workspace.WriteFile("README.txt", "hello");

        CheckMbbViolationsTool tool = new(new ComplianceScanner(), _jsonService);

        // 1. Directory scan with exclude patterns (including whitespace exclude) and custom include pattern
        string dirPayload = await tool.ExecuteAsync(
            [workspace.RootPath],
            includePattern: "",
            excludePatterns: ["**/obj/**", "   "],
            ct: CancellationToken.None);
        JsonElement dirRoot = JsonSerializer.Deserialize<JsonElement>(dirPayload);
        string[] dirCodes = [.. dirRoot.GetProperty("Violations").EnumerateArray().Select(v => v.GetProperty("Code").GetString() ?? string.Empty)];
        string[] dirFiles = [.. dirRoot.GetProperty("AnalyzedFiles").EnumerateArray().Select(x => x.GetString() ?? string.Empty)];

        Assert.Contains("MBB001", dirCodes);
        Assert.Contains("MBB002", dirCodes);
        Assert.Contains("MBB003", dirCodes);
        Assert.Contains("MBB004", dirCodes);
        Assert.Contains("MBB007", dirCodes);
        Assert.DoesNotContain("MBB005", dirCodes);
        Assert.DoesNotContain("MBB006", dirCodes);
        Assert.DoesNotContain(dirFiles, f => f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(topLevelCs, dirFiles);

        // 2. Direct file paths (.cs, .csproj, .txt) + non-existent path
        string directPayload = await tool.ExecuteAsync(
            [violationsCs, regularCsproj, readmePath, Path.Combine(workspace.RootPath, "missing.cs")],
            ct: CancellationToken.None);
        JsonElement directRoot = JsonSerializer.Deserialize<JsonElement>(directPayload);
        string[] directFiles = [.. directRoot.GetProperty("AnalyzedFiles").EnumerateArray().Select(x => x.GetString() ?? string.Empty)];
        Assert.Contains(violationsCs, directFiles);
        Assert.Contains(regularCsproj, directFiles);
        Assert.DoesNotContain(readmePath, directFiles);

        // 3. Only .csproj file (CSharpFiles.Count == 0, ProjectFiles.Count > 0)
        string onlyCsprojPayload = await tool.ExecuteAsync([regularCsproj], ct: CancellationToken.None);
        JsonElement onlyCsprojRoot = JsonSerializer.Deserialize<JsonElement>(onlyCsprojPayload);
        Assert.Equal("pattern+project", onlyCsprojRoot.GetProperty("AnalysisMode").GetString());

        // 4. Custom glob includePatterns (non-empty after stripping **/ and empty after stripping **/)
        string customGlobPayload = await tool.ExecuteAsync([workspace.RootPath], includePattern: "**/App*.cs", ct: CancellationToken.None);
        JsonElement customGlobRoot = JsonSerializer.Deserialize<JsonElement>(customGlobPayload);
        Assert.Contains(
            customGlobRoot.GetProperty("AnalyzedFiles").EnumerateArray().Select(x => x.GetString() ?? string.Empty),
            f => f.EndsWith("AppViolations.cs", StringComparison.Ordinal));

        string emptyAfterStripPayload = await tool.ExecuteAsync([workspace.RootPath], includePattern: "**/", ct: CancellationToken.None);
        JsonElement emptyAfterStripRoot = JsonSerializer.Deserialize<JsonElement>(emptyAfterStripPayload);
        Assert.Equal("pattern+project", emptyAfterStripRoot.GetProperty("AnalysisMode").GetString());
    }

    [Fact]
    public void CheckOssBoundaryTool_Detects_Violations_Passes_Clean_And_Throws_When_Doc_Missing()
    {
        using TestWorkspace workspace = new();
        CheckOssBoundaryTool tool = new(_jsonService);

        // 1. Missing OSS-BOUNDARY.md throws FileNotFoundException
        Assert.Throws<FileNotFoundException>(() => tool.Execute(workspace.RootPath));

        // 2. Clean repo with no violations
        string cleanRoot = Path.Combine(workspace.RootPath, "clean");
        Directory.CreateDirectory(cleanRoot);
        _ = workspace.WriteFile(
            Path.Combine("clean", "OSS-BOUNDARY.md"),
            """
            # Boundary
            - ignored-before-heading

            ## OSS Packages
            - Sample.Oss.Core (Apache-2.0)
            - Sample.Oss.Fallback

            ## Commercial Packages
            - Sample.Commercial.Enterprise
            - Sample.Commercial.Plugin
            """);
        _ = workspace.WriteFile(
            Path.Combine("clean", "src", "Sample.Oss.Core", "Sample.Oss.Core.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>Sample.Oss.Core</PackageId>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="System.Text.Json" Version="8.0.0" />
                <ProjectReference Include="..\Sample.Oss.Fallback\Sample.Oss.Fallback.csproj" />
              </ItemGroup>
            </Project>
            """);
        _ = workspace.WriteFile(
            Path.Combine("clean", "src", "Sample.Oss.Fallback", "Sample.Oss.Fallback.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        _ = workspace.WriteFile(
            Path.Combine("clean", "src", "Sample.Commercial.Enterprise", "Sample.Commercial.Enterprise.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>Sample.Commercial.Enterprise</PackageId>
              </PropertyGroup>
            </Project>
            """);

        JsonElement cleanResult = JsonSerializer.Deserialize<JsonElement>(tool.Execute(cleanRoot));
        Assert.True(cleanResult.GetProperty("Passed").GetBoolean());
        Assert.Empty(cleanResult.GetProperty("Violations").EnumerateArray());
        Assert.Contains(
            cleanResult.GetProperty("Notes").EnumerateArray().Select(x => x.GetString()),
            n => n == "No OSS boundary violations found.");

        // 3. Repo with both PackageReference and ProjectReference commercial violations
        string dirtyRoot = Path.Combine(workspace.RootPath, "dirty");
        _ = workspace.WriteFile(
            Path.Combine("dirty", "OSS-BOUNDARY.md"),
            """
            ## OSS Packages
            - Sample.Oss.Core

            ## Commercial Packages
            - Sample.Commercial.Enterprise
            - Sample.Commercial.Plugin
            """);
        _ = workspace.WriteFile(
            Path.Combine("dirty", "src", "Sample.Oss.Core", "Sample.Oss.Core.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>Sample.Oss.Core</PackageId>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Sample.Commercial.Enterprise" Version="1.0.0" />
                <ProjectReference Include="..\Sample.Commercial.Plugin\Sample.Commercial.Plugin.csproj" />
              </ItemGroup>
            </Project>
            """);

        JsonElement dirtyResult = JsonSerializer.Deserialize<JsonElement>(tool.Execute(dirtyRoot));
        Assert.False(dirtyResult.GetProperty("Passed").GetBoolean());
        string[] illegalRefs = [.. dirtyResult.GetProperty("Violations").EnumerateArray().Select(v => v.GetProperty("IllegalRef").GetString() ?? string.Empty)];
        Assert.Contains("Sample.Commercial.Enterprise", illegalRefs);
        Assert.Contains("Sample.Commercial.Plugin", illegalRefs);
        Assert.Empty(dirtyResult.GetProperty("Notes").EnumerateArray());
    }

    [Fact]
    public void CheckOssBoundaryTool_And_DeveloperResources_Use_Environment_Overrides_And_Nested_RepoRoot()
    {
        using TestWorkspace workspace = new();
        string nestedRepo = Path.Combine(workspace.RootPath, "muonroi-building-block");
        _ = workspace.WriteFile(
            Path.Combine("muonroi-building-block", "OSS-BOUNDARY.md"),
            """
            ## OSS Packages
            - Sample.Oss.Pkg

            ## Commercial Packages
            - Sample.Commercial.Pkg
            """);
        _ = workspace.WriteFile(
            Path.Combine("muonroi-building-block", "src", "Sample.Oss.Pkg", "Sample.Oss.Pkg.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        string? originalWorkspace = Environment.GetEnvironmentVariable("MUONROI_WORKSPACE");
        string? originalRepoRoot = Environment.GetEnvironmentVariable("MUONROI_REPO_ROOT");

        try
        {
            CheckOssBoundaryTool tool = new(_jsonService);
            DeveloperResourceHandler resources = new(_jsonService);

            // 1. Explicit MUONROI_WORKSPACE pointing to parent of muonroi-building-block
            Environment.SetEnvironmentVariable("MUONROI_WORKSPACE", workspace.RootPath);
            Environment.SetEnvironmentVariable("MUONROI_REPO_ROOT", null);
            JsonElement wsResult = JsonSerializer.Deserialize<JsonElement>(tool.Execute(workspaceRoot: null));
            Assert.True(wsResult.GetProperty("Passed").GetBoolean());

            // 2. Unset MUONROI_WORKSPACE, set MUONROI_REPO_ROOT -> derives workspace parent from repo root
            Environment.SetEnvironmentVariable("MUONROI_WORKSPACE", null);
            Environment.SetEnvironmentVariable("MUONROI_REPO_ROOT", nestedRepo);
            JsonElement repoEnvResult = JsonSerializer.Deserialize<JsonElement>(tool.Execute(workspaceRoot: null));
            Assert.True(repoEnvResult.GetProperty("Passed").GetBoolean());

            JsonElement resourceResult = JsonSerializer.Deserialize<JsonElement>(resources.GetOssBoundary());
            string[] oss = [.. resourceResult.GetProperty("oss").EnumerateArray().Select(x => x.GetString() ?? string.Empty)];
            Assert.Contains("Sample.Oss.Pkg", oss);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUONROI_WORKSPACE", originalWorkspace);
            Environment.SetEnvironmentVariable("MUONROI_REPO_ROOT", originalRepoRoot);
        }
    }
}
