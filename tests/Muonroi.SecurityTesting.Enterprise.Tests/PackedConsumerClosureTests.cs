using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Extensions.Muonroi;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// GAP 126-1 verification tests proving that:
/// 1. <c>Muonroi.SecurityTesting.Enterprise</c> provides abstractions-only <c>AddLicenseProtection(IConfiguration)</c>
///    with full RSA root-chain + machine-bound proof verification and zero <c>CS0121</c> ambiguity when
///    <c>Muonroi.Governance</c> is also present.
/// 2. <c>Muonroi.SecurityTesting.Extensions.Muonroi</c> references zero Muonroi runtime implementation packages.
/// 3. A standalone consumer project referencing ONLY the packed scanner NuGet packages (no ProjectReferences)
///    builds, calls <c>services.AddLicenseProtection(configuration)</c>, runs a minimal
///    <c>MuonroiSecurityWebAppFactory</c> scan, and its <c>.deps.json</c> contains zero Muonroi implementation packages.
/// </summary>
public sealed class PackedConsumerClosureTests
{
    private static readonly string[] ForbiddenRuntimeImplementationPackages =
    [
        "Muonroi.Auth",
        "Muonroi.AuthZ",
        "Muonroi.AspNetCore",
        "Muonroi.AspNetCore.OpenApi",
        "Muonroi.AspNetCore.RuleEngine",
        "Muonroi.BackgroundJobs.Abstractions",
        "Muonroi.Caching.Memory",
        "Muonroi.Caching.Redis",
        "Muonroi.Core",
        "Muonroi.Data.EntityFrameworkCore",
        "Muonroi.Governance",
        "Muonroi.Governance.Enterprise",
        "Muonroi.Http",
        "Muonroi.Logging",
        "Muonroi.Mapper",
        "Muonroi.Mediator",
        "Muonroi.Messaging.Abstractions",
        "Muonroi.Observability",
        "Muonroi.Resilience",
        "Muonroi.RuleEngine.Core",
        "Muonroi.RuleEngine.DecisionTable",
        "Muonroi.RuleEngine.Runtime",
        "Muonroi.Tenancy.Core"
    ];

    [Fact]
    public void Gap126_1_ExtensionsMuonroiAssembly_DoesNotReferenceMuonroiRuntimeImplementations()
    {
        Assembly extAsm = typeof(MuonroiSecurityHostCustomizer).Assembly;
        string[] referencedNames = extAsm.GetReferencedAssemblies()
            .Select(static a => a.Name ?? string.Empty)
            .ToArray();

        string[] forbiddenHits = referencedNames
            .Where(name => ForbiddenRuntimeImplementationPackages.Any(f => string.Equals(name, f, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        forbiddenHits.Should().BeEmpty(
            "GAP 126-1: Muonroi.SecurityTesting.Extensions.Muonroi must not pull Muonroi runtime implementation packages");
    }

    [Fact]
    public void Gap126_1_SecurityTestingOfflineLicenseVerifier_VerifiesSignedEnterpriseProofAndRejectsTampering()
    {
        using RSA rootKey = RSA.Create(2048);
        using RSA signingKey = RSA.Create(2048);
        string rootPem = rootKey.ExportSubjectPublicKeyInfoPem();
        string signingPubPem = signingKey.ExportSubjectPublicKeyInfoPem();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        SigningKeyCertificate cert = new()
        {
            KeyId = "test-signing-key-1",
            RootKeyId = "test-root-2026",
            PublicKeyPem = signingPubPem,
            NotBefore = now.AddMinutes(-5),
            NotAfter = now.AddDays(30)
        };
        cert.Signature = Convert.ToBase64String(
            rootKey.SignData(Encoding.UTF8.GetBytes(cert.GetSigningData()), HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1));

        LicenseConfigs configs = new()
        {
            ProjectSeed = "PACKED-CONSUMER-SEED",
            FingerprintScope = LicenseFingerprintScope.ProjectOnly
        };
        SecurityTestingLicenseFingerprintProvider fpProvider = new(configs, environment: null);
        string runtimeFp = fpProvider.GetFingerprint();

        DateTimeOffset expiresAt = now.AddDays(10);
        LicensePayload payload = new()
        {
            LicenseId = "LIC-ENT-126",
            ProjectId = "PACKED-CONSUMER-SEED",
            AllowedFeatures = ["*"],
            Fingerprint = runtimeFp,
            NotBefore = now.AddMinutes(-5),
            ExpiresAt = expiresAt,
            SigningKeyCertificate = cert
        };
        string payloadJson = JsonSerializer.Serialize(new
        {
            payload.LicenseId,
            payload.ProjectId,
            payload.TenantId,
            payload.AllowedFeatures,
            payload.Fingerprint,
            payload.HardwareId,
            payload.ServerNonce,
            payload.NotBefore,
            payload.ExpiresAt
        });
        payload.Signature = Convert.ToBase64String(
            signingKey.SignData(Encoding.UTF8.GetBytes(payloadJson), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        ActivationProof proof = new()
        {
            ProofId = "PROOF-126",
            LicenseId = payload.LicenseId,
            OrganizationName = "Muonroi Eval",
            Tier = LicenseTier.Enterprise,
            ActivatedAt = now.AddMinutes(-1),
            ExpiresAt = expiresAt,
            ActivatedEnvironment = "Test",
            MaxSeats = 10,
            Features = ["*"],
            MachineFingerprint = runtimeFp,
            SignedLicensePayload = payload,
            SigningKeyId = cert.KeyId,
            SigningKeyCertificate = cert
        };
        proof.MachineBoundSignature = Convert.ToBase64String(
            signingKey.SignData(Encoding.UTF8.GetBytes(proof.GetMachineBoundSigningData()), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        SecurityTestingLicenseTrustAnchors anchors = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["test-root-2026"] = rootPem
        });
        SecurityTestingOfflineLicenseVerifier verifier = new(configs, environment: null, logger: null, anchors);

        // 1. Valid signed Enterprise proof unlocks SecurityEnterpriseLicenseGate
        LicenseState validState = verifier.Verify(payload, proof, runtimeFp);
        validState.IsValid.Should().BeTrue();
        validState.Tier.Should().Be(LicenseTier.Enterprise);

        SecurityTestingLicenseGuard guard = new(configs, validState);
        SecurityEnterpriseLicenseGate gate = new(guard);
        gate.IsLicensed().Should().BeTrue();

        // 2. Copied proof with mismatched fingerprint MUST be rejected
        LicenseState wrongFpState = verifier.Verify(payload, proof, "DIFFERENT-FINGERPRINT");
        wrongFpState.IsValid.Should().BeFalse();

        // 3. Self-signed / untrusted root MUST be rejected
        SecurityTestingOfflineLicenseVerifier prodVerifier = new(configs, environment: null);
        LicenseState untrustedState = prodVerifier.Verify(payload, proof, runtimeFp);
        untrustedState.IsValid.Should().BeFalse();

        // 4. Both AddLicenseProtection(cfg) (exact overload in Muonroi.Governance) AND
        //    AddMuonroiSecurityTestingLicense(cfg) compile without CS0121 ambiguity when both assemblies are loaded!
        IConfiguration emptyConfig = new ConfigurationBuilder().Build();
        ServiceCollection svcA = new();
        svcA.AddLicenseProtection(emptyConfig);
        ServiceCollection svcB = new();
        svcB.AddMuonroiSecurityTestingLicense(emptyConfig);
        using ServiceProvider spB = svcB.BuildServiceProvider();
        using IServiceScope scopeB = spB.CreateScope();
        ILicenseGuard resolvedGuard = scopeB.ServiceProvider.GetRequiredService<ILicenseGuard>();
        resolvedGuard.Tier.Should().Be(LicenseTier.Free);
    }

    [Fact]
    public async Task Gap126_1_PackedScannerClosureConsumer_BuildsRunsLicenseAndScan_WithZeroMuonroiImplementationPackages()
    {
        string repoRoot = ResolveRepositoryRoot();
        string tempRoot = Path.Combine(Path.GetTempPath(), $"muonroi-packed-consumer-{Guid.NewGuid():N}");
        string feedDir = Path.Combine(tempRoot, "feed");
        string packagesCacheDir = Path.Combine(tempRoot, "nuget-cache");
        string consumerDir = Path.Combine(tempRoot, "consumer");
        Directory.CreateDirectory(feedDir);
        Directory.CreateDirectory(packagesCacheDir);
        Directory.CreateDirectory(consumerDir);

        try
        {
            string buildConfig = ResolveCurrentBuildConfiguration();
            string testPkgVersion = $"99.0.0-consumercheck.{Guid.NewGuid().ToString("N")[..8]}";
            string[] closureProjects =
            [
                "src/Muonroi.Core.Abstractions/Muonroi.Core.Abstractions.csproj",
                "src/Muonroi.Logging.Abstractions/Muonroi.Logging.Abstractions.csproj",
                "src/Muonroi.Tenancy.Abstractions/Muonroi.Tenancy.Abstractions.csproj",
                "src/Muonroi.Quota.Abstractions/Muonroi.Quota.Abstractions.csproj",
                "src/Muonroi.Governance.Abstractions/Muonroi.Governance.Abstractions.csproj",
                "src/Muonroi.SecurityTesting.Abstractions/Muonroi.SecurityTesting.Abstractions.csproj",
                "src/Muonroi.SecurityTesting/Muonroi.SecurityTesting.csproj",
                "src/Muonroi.SecurityTesting.Testcontainers/Muonroi.SecurityTesting.Testcontainers.csproj",
                "src/Muonroi.SecurityTesting.Enterprise/Muonroi.SecurityTesting.Enterprise.csproj",
                "src/Muonroi.SecurityTesting.Extensions.Muonroi/Muonroi.SecurityTesting.Extensions.Muonroi.csproj"
            ];

            foreach (string relProj in closureProjects)
            {
                string fullProj = Path.Combine(repoRoot, relProj.Replace('/', Path.DirectorySeparatorChar));
                (int exitCode, string output) = await RunProcessAsync(
                    "dotnet",
                    $"pack \"{fullProj}\" -c {buildConfig} --no-build --no-restore -m:1 --disable-build-servers -p:Version={testPkgVersion} -p:PackageVersion={testPkgVersion} -p:WarningsNotAsErrors=NU1507 -o \"{feedDir}\"",
                    repoRoot,
                    extraEnv: null);
                exitCode.Should().Be(0, $"packing {relProj} failed:\n{output}");
            }

            string packageVersion = testPkgVersion;
            string hostNugetPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

            string nugetConfig = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="local-pack-feed" value="{feedDir}" />
                    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
                  </packageSources>
                  <packageSourceMapping>
                    <packageSource key="local-pack-feed">
                      <package pattern="Muonroi.*" />
                    </packageSource>
                    <packageSource key="nuget.org">
                      <package pattern="*" />
                    </packageSource>
                  </packageSourceMapping>
                  <fallbackPackageFolders>
                    <add key="HostNugetCache" value="{hostNugetPackages}" />
                  </fallbackPackageFolders>
                </configuration>
                """;
            await File.WriteAllTextAsync(Path.Combine(consumerDir, "nuget.config"), nugetConfig, Encoding.UTF8);

            string consumerCsproj = $"""
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <IsPackable>false</IsPackable>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Muonroi.SecurityTesting.Enterprise" Version="{packageVersion}" />
                    <PackageReference Include="Muonroi.SecurityTesting.Testcontainers" Version="{packageVersion}" />
                    <PackageReference Include="Muonroi.SecurityTesting.Extensions.Muonroi" Version="{packageVersion}" />
                  </ItemGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(Path.Combine(consumerDir, "ConsumerApp.sln"), string.Empty, Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(consumerDir, "ConsumerApp.csproj"), consumerCsproj, Encoding.UTF8);

            const string consumerProgram = """
                using Microsoft.AspNetCore.Authorization;
                using Microsoft.AspNetCore.Builder;
                using Microsoft.AspNetCore.Hosting;
                using Microsoft.AspNetCore.Http;
                using Microsoft.Extensions.Configuration;
                using Microsoft.Extensions.DependencyInjection;
                using Muonroi.Core.Abstractions.SecurityTesting;
                using Muonroi.Governance.License;
                using Muonroi.SecurityTesting;
                using Muonroi.SecurityTesting.Hosting;
                using Muonroi.SecurityTesting.Options;
                using Muonroi.SecurityTesting.Scanner;

                if (args.Contains("--run-check", StringComparer.Ordinal))
                {
                    await using ConsumerSecurityFactory factory = new();
                    using IServiceScope scope = factory.Services.CreateScope();
                    ILicenseGuard guard = scope.ServiceProvider.GetRequiredService<ILicenseGuard>();
                    if (guard.Current is null)
                    {
                        Console.Error.WriteLine("ILicenseGuard.Current was null.");
                        return 2;
                    }

                    MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(factory.Services);
                    if (!graph.Endpoints.Any(static e => e.Transport.RouteTemplate.Contains("health", StringComparison.OrdinalIgnoreCase)))
                    {
                        Console.Error.WriteLine($"ApiAnatomyScanner missed /api/v1/health (found {graph.Endpoints.Count} endpoints).");
                        return 3;
                    }

                    using HttpClient client = factory.CreateClient();
                    HttpResponseMessage resp = await client.GetAsync("/api/v1/health");
                    if (!resp.IsSuccessStatusCode)
                    {
                        Console.Error.WriteLine($"GET /api/v1/health returned {(int)resp.StatusCode}.");
                        return 4;
                    }

                    Console.WriteLine($"CONSUMER_CHECK_OK endpoints={graph.Endpoints.Count} tier={guard.Tier}");
                    return 0;
                }

                WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
                builder.Services.AddAuthorization();
                builder.Services.AddLicenseProtection(builder.Configuration);
                WebApplication app = builder.Build();
                app.MapGet("/api/v1/health", [AllowAnonymous] () => Results.Ok(new { status = "ok" }));
                app.Run();
                return 0;

                public partial class Program;

                internal sealed class ConsumerSecurityFactory : MuonroiSecurityWebAppFactory<Program>
                {
                    public ConsumerSecurityFactory()
                        : base(new MuonroiSecurityTestOptions
                        {
                            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory
                        })
                    {
                    }

                    protected override void ConfigureWebHost(IWebHostBuilder builder)
                    {
                        builder.UseContentRoot(AppContext.BaseDirectory);
                        base.ConfigureWebHost(builder);
                        builder.ConfigureServices((ctx, services) =>
                        {
                            services.AddLicenseProtection(ctx.Configuration);
                        });
                    }
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(consumerDir, "Program.cs"), consumerProgram, Encoding.UTF8);

            Dictionary<string, string> env = new(StringComparer.OrdinalIgnoreCase)
            {
                ["NUGET_PACKAGES"] = packagesCacheDir
            };

            (int buildExit, string buildOutput) = await RunProcessAsync(
                "dotnet",
                "build ConsumerApp.csproj -c Release -m:1 --disable-build-servers -p:UseSharedCompilation=false",
                consumerDir,
                env);
            buildExit.Should().Be(0, $"packed consumer project must compile cleanly:\n{buildOutput}");

            string depsJsonPath = Path.Combine(consumerDir, "bin", "Release", "net8.0", "ConsumerApp.deps.json");
            File.Exists(depsJsonPath).Should().BeTrue($"expected deps.json at {depsJsonPath}");
            string depsContent = await File.ReadAllTextAsync(depsJsonPath, Encoding.UTF8);
            using JsonDocument depsDoc = JsonDocument.Parse(depsContent);
            List<string> muonroiLibraries = [];
            if (depsDoc.RootElement.TryGetProperty("libraries", out JsonElement libsElem))
            {
                foreach (JsonProperty libProp in libsElem.EnumerateObject())
                {
                    if (libProp.Name.StartsWith("Muonroi.", StringComparison.OrdinalIgnoreCase))
                    {
                        string pkgName = libProp.Name.Split('/')[0];
                        muonroiLibraries.Add(pkgName);
                    }
                }
            }

            string[] forbiddenInDeps = muonroiLibraries
                .Where(name => ForbiddenRuntimeImplementationPackages.Any(f => string.Equals(name, f, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            forbiddenInDeps.Should().BeEmpty(
                $"GAP 126-1: packed scanner closure deps.json must contain ZERO Muonroi runtime implementation packages; observed Muonroi packages=[{string.Join(", ", muonroiLibraries.OrderBy(static n => n))}]");

            (int runExit, string runOutput) = await RunProcessAsync(
                "dotnet",
                "run --no-build -c Release -- --run-check",
                consumerDir,
                env);
            runExit.Should().Be(0, $"packed consumer scan must execute cleanly:\n{runOutput}");
            runOutput.Should().Contain("CONSUMER_CHECK_OK");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[PackedConsumerClosureTests] Temp cleanup warning for '{tempRoot}': {ex.Message}");
            }
        }
    }

    private static string ResolveRepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Muonroi.SecurityTesting.Enterprise", "Muonroi.SecurityTesting.Enterprise.csproj")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private static string ResolveCurrentBuildConfiguration() =>
        AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Debug"
            : "Release";

    private static async Task<(int ExitCode, string Output)> RunProcessAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? extraEnv)
    {
        ProcessStartInfo psi = new()
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (extraEnv is not null)
        {
            foreach (KeyValuePair<string, string> kv in extraEnv)
            {
                psi.Environment[kv.Key] = kv.Value;
            }
        }

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{fileName} {arguments}'.");

            using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(120));
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (Exception killEx)
                {
                    Console.Error.WriteLine($"[PackedConsumerClosureTests] Process kill warning: {killEx.Message}");
                }

                return (-1, $"Timed out after 120s running: {fileName} {arguments}");
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            return (proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}");
    }
}
