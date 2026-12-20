using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Governance.License;
using Muonroi.RuleEngine.Abstractions.Rules;
using Muonroi.RuleEngine.Runtime.Rules;
using NSubstitute;

namespace Muonroi.RuleEngine.EntityFrameworkCore.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    private const string DummyConnectionString = "Host=localhost;Database=test_rules;Username=test;Password=test";

    private static ServiceCollection CreateLicensedServices()
    {
        ServiceCollection services = new();
        IConfiguration config = new ConfigurationBuilder().Build();
        services.AddSingleton(config);

        LicenseState licenseState = new()
        {
            IsValid = true,
            Tier = LicenseTier.Licensed,
            Features = [FreeTierFeatures.Premium.RuleEngine]
        };
        services.AddSingleton(licenseState);

        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.HasFeature(Arg.Any<string>()).Returns(true);
        guard.Current.Returns(licenseState);
        services.AddSingleton(guard);
        return services;
    }

    [Fact]
    public void Guards_ThrowOnInvalidArguments()
    {
        IServiceCollection? nullServices = null;
        FluentActions.Invoking(() => nullServices!.AddMRuleEngineWithPostgres(DummyConnectionString))
            .Should().Throw<MArgumentException>();

        ServiceCollection services = CreateLicensedServices();
        FluentActions.Invoking(() => services.AddMRuleEngineWithPostgres("   "))
            .Should().Throw<MArgumentException>();

        FluentActions.Invoking(() => nullServices!.AddMRuleEngineApprovalWorkflow())
            .Should().Throw<MArgumentException>();

        FluentActions.Invoking(() => nullServices!.AddMCanaryRollout())
            .Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddMRuleEngineWithPostgres_DefaultAndOptions_ResolvesAllServices()
    {
        ServiceCollection services = CreateLicensedServices();
        services.AddMRuleEngineWithPostgres(DummyConnectionString);

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<RuleEngineDbContext>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<IRuleSetStore>().Should().BeOfType<PostgresRuleSetStore>();
        scope.ServiceProvider.GetRequiredService<IRuleSetAuditStore>().Should().BeOfType<PostgresRuleSetAuditStore>();
        scope.ServiceProvider.GetRequiredService<IRuleSetApprovalService>().Should().BeOfType<RuleSetApprovalService>();
        scope.ServiceProvider.GetRequiredService<ICanaryRolloutService>().Should().BeOfType<CanaryRolloutService>();
        scope.ServiceProvider.GetRequiredService<TenantRlsConnectionInterceptor>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<IRuleSetAuditSigner>().Should().NotBeNull();
    }

    [Fact]
    public void AddMRuleEngineWithPostgres_WithRlsEnabledAndInlinePem_ConfiguresInterceptorAndSigner()
    {
        using RSA rsa = RSA.Create(2048);
        string pem = rsa.ExportPkcs8PrivateKeyPem();

        ServiceCollection services = CreateLicensedServices();
        services.Configure<MultiTenantOptions>(o => o.EnableRowLevelSecurity = true);
        services.AddMRuleEngineWithPostgres(DummyConnectionString, options =>
        {
            options.AuditPrivateKeyPem = pem;
            options.AuditSignerKeyId = "inline-key";
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();

        RuleEngineDbContext db = scope.ServiceProvider.GetRequiredService<RuleEngineDbContext>();
        db.Should().NotBeNull();

        IRuleSetAuditSigner signer = scope.ServiceProvider.GetRequiredService<IRuleSetAuditSigner>();
        signer.KeyId.Should().Be("inline-key");
        signer.Sign("payload").Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void AddMRuleEngineWithPostgres_WithPemFilePath_LoadsSignerFromFile()
    {
        using RSA rsa = RSA.Create(2048);
        string pem = rsa.ExportPkcs8PrivateKeyPem();
        string tempPath = Path.Combine(Path.GetTempPath(), $"muonroi-test-key-{Guid.NewGuid():N}.pem");
        File.WriteAllText(tempPath, pem);

        try
        {
            ServiceCollection services = CreateLicensedServices();
            services.AddMRuleEngineWithPostgres(DummyConnectionString, options =>
            {
                options.AuditPrivateKeyPemPath = tempPath;
                options.AuditSignerKeyId = "file-key";
            });

            using ServiceProvider provider = services.BuildServiceProvider();
            IRuleSetAuditSigner signer = provider.GetRequiredService<IRuleSetAuditSigner>();
            signer.KeyId.Should().Be("file-key");
            signer.Sign("payload").Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public void AddMRuleEngineApprovalWorkflow_And_AddMCanaryRollout_ConfigureOptionsAndServices()
    {
        ServiceCollection services = CreateLicensedServices();
        services.AddMRuleEngineWithPostgres(DummyConnectionString)
            .AddMRuleEngineApprovalWorkflow()
            .AddMCanaryRollout();

        using ServiceProvider provider = services.BuildServiceProvider();
        RuleControlPlaneOptions opts = provider.GetRequiredService<IOptions<RuleControlPlaneOptions>>().Value;
        opts.RequireApproval.Should().BeTrue();
        opts.EnableCanary.Should().BeTrue();

        using IServiceScope scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<IRuleSetApprovalService>().Should().BeOfType<RuleSetApprovalService>();
        scope.ServiceProvider.GetRequiredService<ICanaryRolloutService>().Should().BeOfType<CanaryRolloutService>();
    }
}
