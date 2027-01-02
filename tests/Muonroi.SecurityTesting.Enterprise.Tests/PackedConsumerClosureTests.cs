using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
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
/// GAP 126-1 / 129-1 / 132-1 verification tests proving that:
/// 1. ALL 5 <c>Muonroi.SecurityTesting*</c> assemblies and packed <c>.nupkg</c> manifests carry ZERO
///    dependencies on any non-<c>SecurityTesting</c> <c>Muonroi.*</c> package (neither runtime implementations
///    nor shared abstractions such as <c>Muonroi.Core.Abstractions</c>, <c>Muonroi.Logging.Abstractions</c>,
///    <c>Muonroi.Tenancy.Abstractions</c>, <c>Muonroi.Governance.Abstractions</c>, or <c>Muonroi.Quota.Abstractions</c>).
/// 2. <c>Muonroi.SecurityTesting.Enterprise</c> verifies signed root-chained Enterprise proofs via its own
///    scanner-owned engine pinned to the single-source <c>muonroi-license-root-2026</c> key, and preserves
///    zero-<c>CS0121</c> compatibility with <c>Muonroi.Governance</c>.
/// 3. A packed consumer app pinning <c>Muonroi.Logging</c>, <c>Muonroi.Core</c>, and <c>Muonroi.Tenancy.Core</c>
///    at an older version starts cleanly under the newer packed scanner, serves 2xx to the owner, and reports
///    0 <c>Coverage.FidelityViolations</c>.
/// </summary>
public sealed class PackedConsumerClosureTests
{
    [Fact]
    public void Gap132_1_AllSecurityTestingAssemblies_HaveZeroNonSecurityTestingMuonroiReferences()
    {
        Assembly[] scannerAssemblies =
        [
            typeof(Muonroi.Core.Abstractions.SecurityTesting.MApiSecurityGraph).Assembly,
            typeof(Muonroi.SecurityTesting.SecurityAuditOrchestrator).Assembly,
            typeof(EnterpriseSecuritySuitePlugin).Assembly,
            typeof(MuonroiSecurityHostCustomizer).Assembly
        ];

        foreach (Assembly asm in scannerAssemblies)
        {
            string[] nonScannerMuonroiRefs = asm.GetReferencedAssemblies()
                .Select(static a => a.Name ?? string.Empty)
                .Where(static name =>
                    name.StartsWith("Muonroi.", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith("Muonroi.SecurityTesting", StringComparison.OrdinalIgnoreCase))
                .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            nonScannerMuonroiRefs.Should().BeEmpty(
                $"GAP 132-1: '{asm.GetName().Name}' must not reference any shared Muonroi.* package (neither abstractions nor implementations)");
        }
    }

    [Fact]
    public void Gap126_1_SecurityTestingOfflineLicenseVerifier_VerifiesSignedEnterpriseProofAndRejectsTampering()
    {
        using RSA rootKey = RSA.Create(2048);
        using RSA signingKey = RSA.Create(2048);
        string rootPem = rootKey.ExportSubjectPublicKeyInfoPem();
        string signingPubPem = signingKey.ExportSubjectPublicKeyInfoPem();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        SecuritySigningKeyCertificate cert = new()
        {
            KeyId = "test-signing-key-1",
            RootKeyId = "test-root-2026",
            PublicKeyPem = signingPubPem,
            NotBefore = now.AddMinutes(-5),
            NotAfter = now.AddDays(30)
        };
        cert.Signature = Convert.ToBase64String(
            rootKey.SignData(Encoding.UTF8.GetBytes(cert.GetSigningData()), HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1));

        SecurityLicenseConfigs configs = new()
        {
            ProjectSeed = "PACKED-CONSUMER-SEED",
            FingerprintScope = SecurityLicenseFingerprintScope.ProjectOnly
        };
        string runtimeFp = SecurityLicenseFingerprintCalculator.Compute(configs, environment: null);

        DateTimeOffset expiresAt = now.AddDays(10);
        SecurityLicensePayload payload = new()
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

        SecurityActivationProof proof = new()
        {
            ProofId = "PROOF-126",
            LicenseId = payload.LicenseId,
            OrganizationName = "Muonroi Eval",
            Tier = SecurityLicenseTier.Enterprise,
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

        SecurityLicenseTrustAnchors anchors = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["test-root-2026"] = rootPem
        });
        SecurityLicenseVerificationEngine verifier = new(configs, environment: null, trustAnchors: anchors);

        // 1. Valid signed Enterprise proof unlocks SecurityEnterpriseLicenseGate
        SecurityLicenseState validState = verifier.Verify(payload, proof, runtimeFp);
        validState.IsValid.Should().BeTrue();
        validState.Tier.Should().Be(SecurityLicenseTier.Enterprise);

        SecurityTestingLicenseGuard guard = new(validState);
        SecurityEnterpriseLicenseGate gate = new(guard);
        gate.IsLicensed().Should().BeTrue();

        // 2. Copied proof with mismatched fingerprint MUST be rejected
        SecurityLicenseState wrongFpState = verifier.Verify(payload, proof, "DIFFERENT-FINGERPRINT");
        wrongFpState.IsValid.Should().BeFalse();

        // 3. Self-signed / untrusted root MUST be rejected
        SecurityLicenseVerificationEngine prodVerifier = new(configs, environment: null);
        SecurityLicenseState untrustedState = prodVerifier.Verify(payload, proof, runtimeFp);
        untrustedState.IsValid.Should().BeFalse();

        // 4. GAP 129-1: When an older Muonroi.Governance (e.g. alpha.15) registers a Free ILicenseGuard
        //    because it does not understand SigningKeyCertificate, SecurityEnterpriseLicenseGate MUST verify
        //    the host's LicenseConfigs/IConfiguration through its root-anchored engine and accept valid proofs
        //    while still failing closed on untrusted proofs.
        string proofTempDir = Path.Combine(Path.GetTempPath(), $"muonroi-gap129-{Guid.NewGuid():N}");
        Directory.CreateDirectory(proofTempDir);
        try
        {
            string proofPath = Path.Combine(proofTempDir, "activation_proof.json");
            File.WriteAllText(proofPath, JsonSerializer.Serialize(proof));

            IConfiguration hostConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["LicenseConfigs:ActivationProofPath"] = proofPath,
                    ["LicenseConfigs:ProjectSeed"] = "PACKED-CONSUMER-SEED",
                    ["LicenseConfigs:FingerprintScope"] = "ProjectOnly"
                })
                .Build();

            ServiceCollection olderGovServices = new();
            olderGovServices.AddSingleton(hostConfig);
            SecurityTestingLicenseGuard staleFreeGuard = new(SecurityLicenseState.CreateFree());
            olderGovServices.AddScoped<ISecurityLicenseGuard>(_ => staleFreeGuard);
            using ServiceProvider olderGovSp = olderGovServices.BuildServiceProvider();

            SecurityEnterpriseLicenseGate testAnchoredGate = new(licenseGuard: null, logger: null, trustAnchors: anchors);
            testAnchoredGate.IsLicensed(staleFreeGuard, olderGovSp).Should().BeTrue(
                "GAP 129-1: gate must accept valid root-certified proof from host config when older Governance guard returned Free");
            Action ensureAction = () => testAnchoredGate.EnsureLicensed(staleFreeGuard, olderGovSp);
            ensureAction.Should().NotThrow();

            // Production-anchored gate MUST still fail closed on test-signed (untrusted root) proof!
            SecurityEnterpriseLicenseGate prodAnchoredGate = new(licenseGuard: null, logger: null);
            prodAnchoredGate.IsLicensed(staleFreeGuard, olderGovSp).Should().BeFalse(
                "GAP 129-1: gate must still fail closed when proof does not chain to compiled-in production root key");
        }
        finally
        {
            if (Directory.Exists(proofTempDir))
            {
                Directory.Delete(proofTempDir, recursive: true);
            }
        }

        // 5. Both AddLicenseProtection(cfg) (exact overload in Muonroi.Governance) AND
        //    AddMuonroiSecurityTestingLicense(cfg) compile without CS0121 ambiguity when both assemblies are loaded!
        IConfiguration emptyConfig = new ConfigurationBuilder().Build();
        ServiceCollection svcA = new();
        svcA.AddLicenseProtection(emptyConfig);
        ServiceCollection svcB = new();
        svcB.AddMuonroiSecurityTestingLicense(emptyConfig);
        using ServiceProvider spB = svcB.BuildServiceProvider();
        using IServiceScope scopeB = spB.CreateScope();
        ISecurityLicenseGuard resolvedGuard = scopeB.ServiceProvider.GetRequiredService<ISecurityLicenseGuard>();
        resolvedGuard.Tier.Should().Be(SecurityLicenseTier.Free);
    }

    [Fact]
    public async Task Gap129_1_PackedConsumerAlsoReferencingMuonroiGovernance_BuildsAndRunsEnterpriseAuditWithoutAmbiguity()
    {
        string repoRoot = ResolveRepositoryRoot();
        string tempRoot = Path.Combine(Path.GetTempPath(), $"muonroi-packed-gov-consumer-{Guid.NewGuid():N}");
        string feedDir = Path.Combine(tempRoot, "feed");
        string packagesCacheDir = Path.Combine(tempRoot, "nuget-cache");
        string consumerDir = Path.Combine(tempRoot, "consumer");
        Directory.CreateDirectory(feedDir);
        Directory.CreateDirectory(packagesCacheDir);
        Directory.CreateDirectory(consumerDir);

        try
        {
            string buildConfig = ResolveCurrentBuildConfiguration();
            string testPkgVersion = $"99.0.0-govconsumer.{Guid.NewGuid().ToString("N")[..8]}";
            string[] projectsToPack =
            [
                "src/Muonroi.Core.Abstractions/Muonroi.Core.Abstractions.csproj",
                "src/Muonroi.Core/Muonroi.Core.csproj",
                "src/Muonroi.Logging.Abstractions/Muonroi.Logging.Abstractions.csproj",
                "src/Muonroi.Logging.Core/Muonroi.Logging.Core.csproj",
                "src/Muonroi.Logging/Muonroi.Logging.csproj",
                "src/Muonroi.Tenancy.Abstractions/Muonroi.Tenancy.Abstractions.csproj",
                "src/Muonroi.Tenancy.Core/Muonroi.Tenancy.Core.csproj",
                "src/Muonroi.Quota.Abstractions/Muonroi.Quota.Abstractions.csproj",
                "src/Muonroi.Governance.Abstractions/Muonroi.Governance.Abstractions.csproj",
                "src/Muonroi.Governance/Muonroi.Governance.csproj",
                "src/Muonroi.SecurityTesting.Abstractions/Muonroi.SecurityTesting.Abstractions.csproj",
                "src/Muonroi.SecurityTesting/Muonroi.SecurityTesting.csproj",
                "src/Muonroi.SecurityTesting.Enterprise/Muonroi.SecurityTesting.Enterprise.csproj"
            ];

            foreach (string relProj in projectsToPack)
            {
                string fullProj = Path.Combine(repoRoot, relProj.Replace('/', Path.DirectorySeparatorChar));
                (int exitCode, string output) = await RunProcessAsync(
                    "dotnet",
                    $"pack \"{fullProj}\" -c {buildConfig} --no-build --no-restore -m:1 --disable-build-servers -p:Version={testPkgVersion} -p:PackageVersion={testPkgVersion} -p:WarningsNotAsErrors=NU1507 -p:EnablePackageValidation=false -o \"{feedDir}\"",
                    repoRoot,
                    extraEnv: null);
                exitCode.Should().Be(0, $"packing {relProj} failed:\n{output}");
            }

            string nugetConfig = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <config>
                    <add key="globalPackagesFolder" value="{packagesCacheDir}" />
                  </config>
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
                    <clear />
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
                    <PackageReference Include="Muonroi.Governance" Version="{testPkgVersion}" />
                    <PackageReference Include="Muonroi.SecurityTesting.Enterprise" Version="{testPkgVersion}" />
                  </ItemGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(Path.Combine(consumerDir, "GovConsumerApp.sln"), string.Empty, Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(consumerDir, "GovConsumerApp.csproj"), consumerCsproj, Encoding.UTF8);

            const string consumerProgram = """
                using Microsoft.AspNetCore.Authorization;
                using Microsoft.AspNetCore.Builder;
                using Microsoft.AspNetCore.Hosting;
                using Microsoft.AspNetCore.Http;
                using Microsoft.Extensions.DependencyInjection;
                using Muonroi.Core.Abstractions.Interfaces;
                using Muonroi.Core.Abstractions.SecurityTesting;
                using Muonroi.Core.Abstractions.SeedWorks;
                using Muonroi.Governance.Abstractions.License;
                using Muonroi.Governance.License;
                using Muonroi.SecurityTesting;
                using Muonroi.SecurityTesting.Enterprise.Extensions;
                using Muonroi.SecurityTesting.Enterprise.License;
                using Muonroi.SecurityTesting.Hosting;
                using Muonroi.SecurityTesting.Options;
                using Muonroi.SecurityTesting.Scanner;

                if (args.Contains("--run-check", StringComparer.Ordinal))
                {
                    await using GovConsumerFactory factory = new();
                    using IServiceScope scope = factory.Services.CreateScope();
                    ILicenseGuard guard = scope.ServiceProvider.GetRequiredService<ILicenseGuard>();
                    if (!string.Equals(guard.GetType().FullName, "Muonroi.Governance.License.LicenseGuard", StringComparison.Ordinal))
                    {
                        Console.Error.WriteLine($"Expected Muonroi.Governance.License.LicenseGuard, got {guard.GetType().FullName}");
                        return 2;
                    }

                    SecurityEnterpriseLicenseGate gate = scope.ServiceProvider.GetRequiredService<SecurityEnterpriseLicenseGate>();
                    EnterpriseStubGuard entGuard = new();
                    if (!gate.IsLicensed(entGuard))
                    {
                        Console.Error.WriteLine("SecurityEnterpriseLicenseGate did not accept host Enterprise ILicenseGuard.");
                        return 3;
                    }

                    await using EnterpriseLicensedFactory licensedFactory = new();
                    ISecuritySuiteEnterprisePlugin plugin = licensedFactory.Services.GetRequiredService<ISecuritySuiteEnterprisePlugin>();
                    MApiSecurityGraph graph = new ApiAnatomyScanner().Scan(licensedFactory.Services);
                    MSecurityEnterpriseRunResult result = await plugin.ExecuteEnterpriseAuditAsync(
                        new SimpleHostContext(licensedFactory.Services, () => licensedFactory.CreateClient()),
                        graph);
                    Console.WriteLine($"GOV_CONSUMER_OK endpoints={graph.Endpoints.Count} findings={result.Findings.Count} guard={guard.GetType().Name}");
                    return 0;
                }

                WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
                builder.Services.AddAuthorization();
                builder.Services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
                builder.Services.AddLicenseProtection(builder.Configuration);
                WebApplication app = builder.Build();
                app.MapGet("/api/v1/health", [AllowAnonymous] () => Results.Ok(new { status = "ok" }));
                app.Run();
                return 0;

                public sealed class PinnedAppMarker;

                internal sealed class GovConsumerFactory : MuonroiSecurityWebAppFactory<Program>
                {
                    public GovConsumerFactory()
                        : base(new MuonroiSecurityTestOptions { DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory })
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

                internal sealed class EnterpriseLicensedFactory : MuonroiSecurityWebAppFactory<Program>
                {
                    public EnterpriseLicensedFactory()
                        : base(new MuonroiSecurityTestOptions { DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory })
                    {
                    }

                    protected override void ConfigureWebHost(IWebHostBuilder builder)
                    {
                        builder.UseContentRoot(AppContext.BaseDirectory);
                        base.ConfigureWebHost(builder);
                        builder.ConfigureServices((ctx, services) =>
                        {
                            services.AddLicenseProtection(ctx.Configuration);
                            services.AddScoped<ILicenseGuard, EnterpriseStubGuard>();
                            services.AddMuonroiSecurityTestingEnterprise(o => o.ExportComplianceEvidencePack = false);
                        });
                    }
                }

                internal sealed class SimpleHostContext(IServiceProvider services, Func<HttpClient> clientFactory) : ISecurityTestHostContext
                {
                    public IServiceProvider Services { get; } = services;
                    public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    public HttpClient CreateClient() => clientFactory();
                }

                internal sealed class EnterpriseStubGuard : ILicenseGuard
                {
                    public LicenseState Current { get; } = new()
                    {
                        IsValid = true,
                        Tier = LicenseTier.Enterprise,
                        Features = ["*"]
                    };

                    public LicenseTier Tier => LicenseTier.Enterprise;
                    public bool IsFreeMode => false;
                    public void EnsureValid(string actionType, string? actionName = null, string? payloadHash = null, string? correlationId = null) { }
                    public bool HasFeature(string featureName) => true;
                    public void EnsureFeature(string featureName) { }
                    public void RecordAction(LicenseActionContext context) { }
                    public string GetChainToken() => "INITIAL_BOOT";
                    public string DecryptSecurely(string purpose, string encryptedData, Func<string, string, string> decryptor) => decryptor("k", encryptedData);
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(consumerDir, "Program.cs"), consumerProgram, Encoding.UTF8);

            Dictionary<string, string> env = new(StringComparer.OrdinalIgnoreCase)
            {
                ["NUGET_PACKAGES"] = packagesCacheDir
            };

            (int buildExit, string buildOutput) = await RunProcessAsync(
                "dotnet",
                "build GovConsumerApp.csproj -c Release -m:1 --disable-build-servers -p:UseSharedCompilation=false",
                consumerDir,
                env);
            buildExit.Should().Be(0, $"packed consumer with Muonroi.Governance must compile cleanly without CS0121:\n{buildOutput}");

            (int runExit, string runOutput) = await RunProcessAsync(
                "dotnet",
                "run --no-build -c Release -- --run-check",
                consumerDir,
                env);
            runExit.Should().Be(0, $"packed consumer with Muonroi.Governance must run Enterprise audit cleanly:\n{runOutput}");
            runOutput.Should().Contain("GOV_CONSUMER_OK");
        }
        finally
        {
            CleanupTempDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task Gap126_1_PackedScannerClosureConsumer_BuildsRunsLicenseAndScan_WithZeroNonSecurityTestingMuonroiPackages()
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
            // GAP 132-1: ONLY the 5 scanner packages are needed in the feed — zero shared Muonroi.* packages!
            string[] closureProjects =
            [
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
                    $"pack \"{fullProj}\" -c {buildConfig} --no-build --no-restore -m:1 --disable-build-servers -p:Version={testPkgVersion} -p:PackageVersion={testPkgVersion} -p:WarningsNotAsErrors=NU1507 -p:EnablePackageValidation=false -o \"{feedDir}\"",
                    repoRoot,
                    extraEnv: null);
                exitCode.Should().Be(0, $"packing {relProj} failed:\n{output}");
            }

            // Inspect every packed .nupkg .nuspec to prove ZERO non-SecurityTesting Muonroi.* dependencies!
            foreach (string nupkgPath in Directory.GetFiles(feedDir, "*.nupkg"))
            {
                string[] badNuspecDeps = ReadNonSecurityTestingMuonroiDepsFromNupkg(nupkgPath);
                badNuspecDeps.Should().BeEmpty(
                    $"GAP 132-1: packed '{Path.GetFileName(nupkgPath)}' must declare ZERO dependencies on shared Muonroi.* packages");
            }

            string nugetConfig = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <config>
                    <add key="globalPackagesFolder" value="{packagesCacheDir}" />
                  </config>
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
                    <clear />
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
                    <PackageReference Include="Muonroi.SecurityTesting.Enterprise" Version="{testPkgVersion}" />
                    <PackageReference Include="Muonroi.SecurityTesting.Testcontainers" Version="{testPkgVersion}" />
                    <PackageReference Include="Muonroi.SecurityTesting.Extensions.Muonroi" Version="{testPkgVersion}" />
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
                using Microsoft.Extensions.DependencyInjection;
                using Muonroi.Core.Abstractions.SecurityTesting;
                using Muonroi.Governance.License;
                using Muonroi.SecurityTesting;
                using Muonroi.SecurityTesting.Enterprise.License;
                using Muonroi.SecurityTesting.Hosting;
                using Muonroi.SecurityTesting.Options;
                using Muonroi.SecurityTesting.Scanner;

                if (args.Contains("--run-check", StringComparer.Ordinal))
                {
                    await using ConsumerSecurityFactory factory = new();
                    using IServiceScope scope = factory.Services.CreateScope();
                    ISecurityLicenseGuard guard = scope.ServiceProvider.GetRequiredService<ISecurityLicenseGuard>();
                    if (guard.Current is null)
                    {
                        Console.Error.WriteLine("ISecurityLicenseGuard.Current was null.");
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

                public sealed class PinnedAppMarker;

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
            List<string> nonScannerMuonroiLibraries = [];
            if (depsDoc.RootElement.TryGetProperty("libraries", out JsonElement libsElem))
            {
                foreach (JsonProperty libProp in libsElem.EnumerateObject())
                {
                    if (libProp.Name.StartsWith("Muonroi.", StringComparison.OrdinalIgnoreCase)
                        && !libProp.Name.StartsWith("Muonroi.SecurityTesting", StringComparison.OrdinalIgnoreCase))
                    {
                        nonScannerMuonroiLibraries.Add(libProp.Name);
                    }
                }
            }

            nonScannerMuonroiLibraries.Should().BeEmpty(
                $"GAP 132-1: packed scanner closure deps.json must contain ZERO non-SecurityTesting Muonroi.* packages; observed=[{string.Join(", ", nonScannerMuonroiLibraries)}]");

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
            CleanupTempDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task Gap132_1_PackedConsumerPinningOlderMuonroiCoreLoggingTenancy_StartsServes2xxOwner_AndReportsZeroFidelityViolations()
    {
        string repoRoot = ResolveRepositoryRoot();
        string tempRoot = Path.Combine(Path.GetTempPath(), $"muonroi-gap132-oldpin-{Guid.NewGuid():N}");
        string feedDir = Path.Combine(tempRoot, "feed");
        string packagesCacheDir = Path.Combine(tempRoot, "nuget-cache");
        string appDir = Path.Combine(tempRoot, "PinnedApp");
        string harnessDir = Path.Combine(tempRoot, "ScannerHarness");
        Directory.CreateDirectory(feedDir);
        Directory.CreateDirectory(packagesCacheDir);
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(harnessDir);

        try
        {
            string buildConfig = ResolveCurrentBuildConfiguration();
            string suffix = Guid.NewGuid().ToString("N")[..6];
            // Use the exact compiled InformationalVersion of Muonroi.Core.Abstractions for the older pinned
            // app packages (fast --no-build pack, matching .deps.json == DLL version), and build the 5 scanner
            // packages into a separate temp output at a MUCH NEWER version (99.0.0-scanner.*) so NuGet truly
            // resolves older app packages alongside a newer scanner closure + decoy newer Logging.Abstractions.
            string rawCoreVer = typeof(Muonroi.Core.Abstractions.Guards.MGuard).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0-alpha.18";
            int corePlusIdx = rawCoreVer.IndexOf('+');
            string coreVersion = corePlusIdx > 0 ? rawCoreVer[..corePlusIdx] : rawCoreVer;
            // Per-package SemVer made the compiled version stable (e.g. 1.0.1). A stable
            // older pin makes nuspec deps ">= 1.0.1" stable-only, which the prerelease
            // scanner packages (99.0.0-scanner.*) in the local feed cannot satisfy
            // (NU1103). Keep the older pin a prerelease of the same version, as it was
            // when the compiled version itself was an alpha.
            string olderAppVersion = coreVersion.Contains('-')
                ? coreVersion
                : $"{coreVersion}-oldpin.{suffix}";
            string newerScannerVersion = $"99.0.0-scanner.{suffix}";

            // Per-package SemVer: the older pinned packages are packed --no-build, so each DLL keeps
            // its own compiled InformationalVersion (e.g. Muonroi.Core.Abstractions 1.1.0 while
            // Muonroi.Logging/Tenancy stay 1.0.1). The harness must therefore expect each loaded
            // assembly at ITS OWN version from build/PackageVersions.props, not at Core's version:
            // expecting every assembly at coreVersion falsely reports Logging/Tenancy as drifted.
            string[] pinnedAssemblyNames =
            [
                "Muonroi.Core",
                "Muonroi.Core.Abstractions",
                "Muonroi.Logging",
                "Muonroi.Logging.Abstractions",
                "Muonroi.Logging.Core",
                "Muonroi.Quota.Abstractions",
                "Muonroi.Tenancy.Abstractions",
                "Muonroi.Tenancy.Core"
            ];
            Dictionary<string, string> expectedAssemblyVersions =
                ReadPackageVersions(repoRoot, pinnedAssemblyNames);
            string expectedAssemblyVersionsInitializer = string.Join(
                ",\n                    ",
                expectedAssemblyVersions.Select(kv => $"[\"{kv.Key}\"] = \"{kv.Value}\""));

            // 1. Pack Muonroi.Core, Muonroi.Logging, Muonroi.Tenancy.Core (and their abstractions) at olderAppVersion.
            string[] olderMuonroiProjects =
            [
                "src/Muonroi.Core.Abstractions/Muonroi.Core.Abstractions.csproj",
                "src/Muonroi.Core/Muonroi.Core.csproj",
                "src/Muonroi.Logging.Abstractions/Muonroi.Logging.Abstractions.csproj",
                "src/Muonroi.Logging.Core/Muonroi.Logging.Core.csproj",
                "src/Muonroi.Logging/Muonroi.Logging.csproj",
                "src/Muonroi.Quota.Abstractions/Muonroi.Quota.Abstractions.csproj",
                "src/Muonroi.Tenancy.Abstractions/Muonroi.Tenancy.Abstractions.csproj",
                "src/Muonroi.Tenancy.Core/Muonroi.Tenancy.Core.csproj"
            ];

            foreach (string relProj in olderMuonroiProjects)
            {
                string fullProj = Path.Combine(repoRoot, relProj.Replace('/', Path.DirectorySeparatorChar));
                (int exitCode, string output) = await RunProcessAsync(
                    "dotnet",
                    $"pack \"{fullProj}\" -c {buildConfig} --no-build --no-restore -m:1 --disable-build-servers -p:Version={olderAppVersion} -p:PackageVersion={olderAppVersion} -p:WarningsNotAsErrors=NU1507 -p:EnablePackageValidation=false -o \"{feedDir}\"",
                    repoRoot,
                    extraEnv: null);
                exitCode.Should().Be(0, $"packing older {relProj} failed:\n{output}");
            }

            // 2. Pack the 5 scanner packages (built cleanly at newerScannerVersion into a temp OutputPath so
            //    their DLL InformationalVersion == newerScannerVersion without touching repo bin/),
            //    PLUS a decoy newer version of Muonroi.Logging.Abstractions in the same feed to prove the
            //    newer scanner does NOT pull or lift it when the target app pins olderAppVersion!
            string decoyLogProj = Path.Combine(repoRoot, "src", "Muonroi.Logging.Abstractions", "Muonroi.Logging.Abstractions.csproj");
            (int decoyExit, string decoyOut) = await RunProcessAsync(
                "dotnet",
                $"pack \"{decoyLogProj}\" -c {buildConfig} --no-build --no-restore -m:1 --disable-build-servers -p:Version={newerScannerVersion} -p:PackageVersion={newerScannerVersion} -p:WarningsNotAsErrors=NU1507 -p:EnablePackageValidation=false -o \"{feedDir}\"",
                repoRoot,
                extraEnv: null);
            decoyExit.Should().Be(0, $"packing decoy Logging.Abstractions failed:\n{decoyOut}");

            string scannerOutRoot = Path.Combine(tempRoot, "scanner-bin");
            string[] scannerProjects =
            [
                "src/Muonroi.SecurityTesting.Abstractions/Muonroi.SecurityTesting.Abstractions.csproj",
                "src/Muonroi.SecurityTesting/Muonroi.SecurityTesting.csproj",
                "src/Muonroi.SecurityTesting.Testcontainers/Muonroi.SecurityTesting.Testcontainers.csproj",
                "src/Muonroi.SecurityTesting.Enterprise/Muonroi.SecurityTesting.Enterprise.csproj",
                "src/Muonroi.SecurityTesting.Extensions.Muonroi/Muonroi.SecurityTesting.Extensions.Muonroi.csproj"
            ];

            foreach (string relProj in scannerProjects)
            {
                string fullProj = Path.Combine(repoRoot, relProj.Replace('/', Path.DirectorySeparatorChar));
                string projName = Path.GetFileNameWithoutExtension(fullProj);
                string projBin = Path.Combine(scannerOutRoot, projName, "bin").Replace('\\', '/') + "/";
                (int exitCode, string output) = await RunProcessAsync(
                    "dotnet",
                    $"pack \"{fullProj}\" -c {buildConfig} --no-restore -m:1 --disable-build-servers -p:UseSharedCompilation=false -p:Version={newerScannerVersion} -p:PackageVersion={newerScannerVersion} -p:InformationalVersion={newerScannerVersion} -p:BaseOutputPath=\"{projBin}\" -p:WarningsNotAsErrors=NU1507 -p:EnablePackageValidation=false -o \"{feedDir}\"",
                    repoRoot,
                    extraEnv: null);
                exitCode.Should().Be(0, $"packing newer scanner {relProj} failed:\n{output}");
            }

            string nugetConfig = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <config>
                    <add key="globalPackagesFolder" value="{packagesCacheDir}" />
                  </config>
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
                    <clear />
                  </fallbackPackageFolders>
                </configuration>
                """;
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "nuget.config"), nugetConfig, Encoding.UTF8);

            // 3. Target app pinning Muonroi.Core, Muonroi.Logging, and Muonroi.Tenancy.Core at olderAppVersion.
            string appCsproj = $"""
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <IsPackable>false</IsPackable>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Muonroi.Core" Version="{olderAppVersion}" />
                    <PackageReference Include="Muonroi.Logging" Version="{olderAppVersion}" />
                    <PackageReference Include="Muonroi.Tenancy.Core" Version="{olderAppVersion}" />
                  </ItemGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(Path.Combine(appDir, "PinnedApp.csproj"), appCsproj, Encoding.UTF8);

            const string appProgram = """
                using System.Security.Claims;
                using System.Text.Encodings.Web;
                using Microsoft.AspNetCore.Authentication;
                using Microsoft.AspNetCore.Authorization;
                using Microsoft.AspNetCore.Builder;
                using Microsoft.AspNetCore.Http;
                using Microsoft.Extensions.DependencyInjection;
                using Microsoft.Extensions.Logging;
                using Microsoft.Extensions.Options;
                using Muonroi.Logging;
                using Muonroi.Logging.Abstractions;
                using Muonroi.Tenancy.Abstractions;
                using Muonroi.Tenancy.Core;

                WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
                builder.Logging.AddMuonroiLogging(useAsyncQueue: false);
                builder.Services.AddSingleton<ITenantContext, DefaultTenantContext>();
                builder.Services.AddAuthentication("TestHeader")
                    .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>("TestHeader", _ => { });
                builder.Services.AddAuthorization();

                WebApplication app = builder.Build();
                app.UseAuthentication();
                app.UseAuthorization();

                app.MapGet("/api/v1/health", [AllowAnonymous] () => Results.Ok(new { status = "ok" }));
                app.MapGet("/api/v1/items", [Authorize] (IMLog<Program> log, ITenantContext tenant, ClaimsPrincipal user) =>
                {
                    log.Info("Owner item fetch by {User} in {Tenant}", user.Identity?.Name ?? "unknown", tenant.TenantId ?? "none");
                    return Results.Ok(new[] { new { id = 1, name = "pinned-item", owner = user.Identity?.Name, tenant = tenant.TenantId } });
                });

                app.Run();
                return 0;

                public sealed class PinnedAppMarker;

                public sealed class DefaultTenantContext : ITenantContext
                {
                    public string? TenantId { get; set; } = "TENANT-A";
                }

                public sealed class TestHeaderAuthHandler(
                    IOptionsMonitor<AuthenticationSchemeOptions> options,
                    ILoggerFactory logger,
                    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
                {
                    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
                    {
                        if (!Request.Headers.TryGetValue("X-Test-User", out var userValues)
                            || string.IsNullOrWhiteSpace(userValues.ToString()))
                        {
                            return Task.FromResult(AuthenticateResult.NoResult());
                        }

                        string userId = userValues.ToString().Trim();
                        string tenantId = Request.Headers.TryGetValue("X-Tenant-Id", out var tVals) && !string.IsNullOrWhiteSpace(tVals.ToString())
                            ? tVals.ToString().Trim()
                            : "TENANT-A";
                        Claim[] claims =
                        [
                            new Claim(ClaimTypes.NameIdentifier, userId),
                            new Claim(ClaimTypes.Name, userId),
                            new Claim("tenant_id", tenantId)
                        ];
                        ClaimsIdentity identity = new(claims, "TestHeader");
                        AuthenticationTicket ticket = new(new ClaimsPrincipal(identity), "TestHeader");
                        return Task.FromResult(AuthenticateResult.Success(ticket));
                    }
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(appDir, "Program.cs"), appProgram, Encoding.UTF8);

            // 4. Separate scanner harness referencing PinnedApp + newer packed scanner packages (99.0.0-scanner.*).
            string harnessCsproj = $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net8.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <IsPackable>false</IsPackable>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\PinnedApp\PinnedApp.csproj" />
                    <PackageReference Include="Muonroi.SecurityTesting.Enterprise" Version="{newerScannerVersion}" />
                    <PackageReference Include="Muonroi.SecurityTesting.Extensions.Muonroi" Version="{newerScannerVersion}" />
                  </ItemGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "Gap132Harness.sln"), string.Empty, Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(harnessDir, "ScannerHarness.csproj"), harnessCsproj, Encoding.UTF8);

            string harnessProgram = $$"""
                using System.Reflection;
                using Microsoft.AspNetCore.Hosting;
                using Microsoft.Extensions.DependencyInjection;
                using Muonroi.Core.Abstractions.SecurityTesting;
                using Muonroi.SecurityTesting;
                using Muonroi.SecurityTesting.Enterprise.Extensions;
                using Muonroi.SecurityTesting.Enterprise.License;
                using Muonroi.SecurityTesting.Hosting;
                using Muonroi.SecurityTesting.Options;

                // Per-assembly InformationalVersion from build/PackageVersions.props (per-package
                // SemVer); the package pin itself may carry an -oldpin suffix.
                Dictionary<string, string> expectedAssemblyVersions = new(StringComparer.OrdinalIgnoreCase)
                {
                    {{expectedAssemblyVersionsInitializer}}
                };

                await using PinnedAppFactory factory = new();

                // 1. Owner request returns 200 OK using older pinned Muonroi.Logging + Muonroi.Core + Muonroi.Tenancy.Core.
                using HttpClient ownerClient = factory.CreateClient();
                using HttpRequestMessage req = new(HttpMethod.Get, "/api/v1/items");
                req.Headers.Add("X-Test-User", "owner-a");
                req.Headers.Add("X-Tenant-Id", "TENANT-A");
                HttpResponseMessage ownerResp = await ownerClient.SendAsync(req);
                if (!ownerResp.IsSuccessStatusCode)
                {
                    Console.Error.WriteLine($"Owner GET /api/v1/items failed with HTTP {(int)ownerResp.StatusCode}");
                    return 2;
                }

                // 2. Run full SecurityAuditOrchestrator scan (OSS + Enterprise) and verify 0 drifts & 0 FidelityViolations.
                SecurityAuditOrchestrator orchestrator = new();
                MSecurityAuditReport report = await orchestrator.RunAuditAsync(
                    factory,
                    new MuonroiSecurityTestOptions
                    {
                        DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
                        MinimumBlockingSeverity = MSecuritySeverity.Critical
                    });

                if (report.Coverage.DependencyVersionDrift.Count > 0)
                {
                    Console.Error.WriteLine("Unexpected DependencyVersionDrift: " +
                        string.Join(", ", report.Coverage.DependencyVersionDrift.Select(d => $"{d.PackageOrAssembly}:{d.AppPinnedVersion}->{d.LoadedVersion}")));
                    return 3;
                }

                if (report.Coverage.HasFidelityViolations || report.Coverage.FidelityViolations.Count > 0)
                {
                    Console.Error.WriteLine("Unexpected FidelityViolations: " +
                        string.Join(", ", report.Coverage.FidelityViolations.Select(v => v.Message)));
                    return 4;
                }

                // 3. Verify every loaded Muonroi.Core/Logging/Tenancy assembly kept the app's older pinned version.
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string name = asm.GetName().Name ?? string.Empty;
                    if (name.StartsWith("Muonroi.Core", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Muonroi.Logging", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Muonroi.Quota", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Muonroi.Tenancy", StringComparison.OrdinalIgnoreCase))
                    {
                        string infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;
                        int plusIdx = infoVer.IndexOf('+');
                        if (plusIdx > 0)
                        {
                            infoVer = infoVer[..plusIdx];
                        }

                        if (!expectedAssemblyVersions.TryGetValue(name, out string? expectedVersion))
                        {
                            Console.Error.WriteLine($"Assembly '{name}' loaded at '{infoVer}' but is not one of the older pinned assemblies");
                            return 5;
                        }

                        if (!string.Equals(infoVer, expectedVersion, StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine($"Assembly '{name}' drifted: expected '{expectedVersion}', loaded '{infoVer}'");
                            return 5;
                        }
                    }
                }

                Console.WriteLine($"GAP132_OK ownerStatus={(int)ownerResp.StatusCode} endpoints={report.Graph.Endpoints.Count} drifts={report.Coverage.DependencyVersionDrift.Count} fidelityViolations={report.Coverage.FidelityViolations.Count}");
                return 0;

                internal sealed class PinnedAppFactory : MuonroiSecurityWebAppFactory<PinnedAppMarker>
                {
                    public PinnedAppFactory()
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
                        builder.ConfigureServices(services =>
                        {
                            services.AddSingleton<ISecurityEnterpriseLicenseGate, AlwaysAllowedTestGate>();
                            services.AddMuonroiSecurityTestingEnterprise(o =>
                            {
                                o.ExportComplianceEvidencePack = false;
                                o.AuthAdapter = new HeaderTestAuthAdapter();
                            });
                        });
                    }
                }

                internal sealed class AlwaysAllowedTestGate : ISecurityEnterpriseLicenseGate
                {
                    public bool IsLicensed(object? overrideGuard = null) => true;
                    public void EnsureLicensed(object? overrideGuard = null) { }
                }

                internal sealed class HeaderTestAuthAdapter : ISecurityAuthAdapter
                {
                    public string SchemeName => "TestHeader";
                    public bool SupportsPersona(SecurityPersonaDescriptor persona) =>
                        persona is SecurityPersonaDescriptor.Anonymous
                            or SecurityPersonaDescriptor.AuthorizedOwner
                            or SecurityPersonaDescriptor.CrossTenantAttacker
                            or SecurityPersonaDescriptor.InsufficientPermissionOrRole;

                    public Task<SecurityAuthEnvelope> AuthenticateAsync(SecurityPersonaAuthRequest request, CancellationToken cancellationToken = default)
                    {
                        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
                        if (request.Persona == SecurityPersonaDescriptor.AuthorizedOwner)
                        {
                            headers["X-Test-User"] = "owner-a";
                            headers["X-Tenant-Id"] = "TENANT-A";
                        }
                        else if (request.Persona == SecurityPersonaDescriptor.CrossTenantAttacker)
                        {
                            headers["X-Test-User"] = "attacker-b";
                            headers["X-Tenant-Id"] = "TENANT-B";
                        }
                        else if (request.Persona == SecurityPersonaDescriptor.InsufficientPermissionOrRole)
                        {
                            headers["X-Test-User"] = "low-priv-a";
                            headers["X-Tenant-Id"] = "TENANT-A";
                        }

                        return Task.FromResult(new SecurityAuthEnvelope
                        {
                            Persona = request.Persona,
                            Headers = headers
                        });
                    }
                }
                """;
            await File.WriteAllTextAsync(Path.Combine(harnessDir, "Program.cs"), harnessProgram, Encoding.UTF8);

            Dictionary<string, string> env = new(StringComparer.OrdinalIgnoreCase)
            {
                ["NUGET_PACKAGES"] = packagesCacheDir
            };

            (int buildExit, string buildOutput) = await RunProcessAsync(
                "dotnet",
                "build ScannerHarness.csproj -c Release -m:1 --disable-build-servers -p:UseSharedCompilation=false",
                harnessDir,
                env);
            buildExit.Should().Be(0, $"GAP 132-1 older-pin harness must build cleanly:\n{buildOutput}");

            (int runExit, string runOutput) = await RunProcessAsync(
                "dotnet",
                "run --no-build -c Release",
                harnessDir,
                env);
            runExit.Should().Be(0, $"GAP 132-1 older-pin harness must start, serve 2xx owner, and report 0 fidelity violations:\n{runOutput}");
            runOutput.Should().Contain("GAP132_OK ownerStatus=200");
            runOutput.Should().Contain("drifts=0 fidelityViolations=0");
        }
        finally
        {
            CleanupTempDirectory(tempRoot);
        }
    }

    private static Dictionary<string, string> ReadPackageVersions(
        string repoRoot,
        IReadOnlyCollection<string> packageNames)
    {
        string propsPath = Path.Combine(repoRoot, "build", "PackageVersions.props");
        XDocument doc = XDocument.Load(propsPath);
        Dictionary<string, string> versions = new(StringComparer.OrdinalIgnoreCase);
        foreach (string packageName in packageNames)
        {
            // Condition is e.g. '$(MSBuildProjectName)' == 'Muonroi.Logging'; the closing quote
            // keeps Muonroi.Logging from matching Muonroi.Logging.Abstractions.
            string? version = doc.Descendants()
                .Where(el => string.Equals(el.Name.LocalName, "VersionPrefix", StringComparison.OrdinalIgnoreCase))
                .Where(el => (el.Attribute("Condition")?.Value ?? string.Empty)
                    .Contains($"'{packageName}'", StringComparison.Ordinal))
                .Select(el => el.Value.Trim())
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            version.Should().NotBeNullOrWhiteSpace(
                $"build/PackageVersions.props must declare a VersionPrefix for {packageName}");
            versions[packageName] = version!;
        }

        return versions;
    }

    private static string[] ReadNonSecurityTestingMuonroiDepsFromNupkg(string nupkgPath)
    {
        using ZipArchive zip = ZipFile.OpenRead(nupkgPath);
        ZipArchiveEntry? nuspecEntry = zip.Entries.FirstOrDefault(static e =>
            e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (nuspecEntry is null)
        {
            return [];
        }

        using Stream stream = nuspecEntry.Open();
        XDocument doc = XDocument.Load(stream);
        return doc.Descendants()
            .Where(static el => string.Equals(el.Name.LocalName, "dependency", StringComparison.OrdinalIgnoreCase))
            .Select(static el => el.Attribute("id")?.Value ?? string.Empty)
            .Where(static id =>
                id.StartsWith("Muonroi.", StringComparison.OrdinalIgnoreCase)
                && !id.StartsWith("Muonroi.SecurityTesting", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void CleanupTempDirectory(string tempRoot)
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
