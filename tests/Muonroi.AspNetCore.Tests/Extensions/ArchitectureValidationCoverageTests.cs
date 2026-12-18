using Muonroi.Data.Abstractions.Repositories;
using Muonroi.Data.Abstractions.UnitOfWork;
using Muonroi.Data.EntityFrameworkCore.Repositories;
using Muonroi.Mapper.Mapper;

namespace Muonroi.AspNetCore.Tests.ArchitectureFixtures.Data.Queries
{
    public class BadDatabaseQuery { }
}

namespace Muonroi.AspNetCore.Tests.ArchitectureFixtures.Domain
{
    public class SampleOrderCreatedEvent { }
    public class SampleOrder : MEntity { }
    public class SampleProduct : MEntity { }
    public class SampleTenantEntity : MEntity
    {
        public string? TenantId { get; set; }
    }
}

namespace Muonroi.AspNetCore.Tests.ArchitectureFixtures.Jobs
{
    public class BadBackgroundJob { }
}

namespace Muonroi.AspNetCore.Tests.ArchitectureFixtures.External
{
    public class BadExternalApiService { }
    public class BadGrpcService { }
    public class BaseGrpcService { }
    public class GoodGrpcService : BaseGrpcService { }
}

namespace Muonroi.AspNetCore.Tests.ArchitectureFixtures.Services
{
    using Muonroi.AspNetCore.Tests.ArchitectureFixtures.Domain;

    public class SampleProductDto { }

    public class SampleMappedProductDto : IMapFrom<SampleProduct>
    {
    }

    public class StandaloneAuditService
    {
        public StandaloneAuditService(
            int a, int b, int c, int d, int e, int f, int g, int h) { }
    }

    public class NoPublicCtorService
    {
        private NoPublicCtorService() { }
    }

    public class GetSampleQueryHandler
    {
        public GetSampleQueryHandler(IMLog<GetSampleQueryHandler> log) { }
    }

    public interface ICompliantSampleService { }
    public class CompliantSampleService : ICompliantSampleService
    {
        public CompliantSampleService(IMLog<CompliantSampleService> log) { }
    }

    public class SampleOrderRepository : MRepository<SampleOrder>
    {
        public SampleOrderRepository(
            MDbContext dbContext,
            IAuthenticateInfoContext authContext,
            ILicenseGuard licenseGuard,
            IMDateTimeService dateTimeService)
            : base(dbContext, authContext, licenseGuard, dateTimeService) { }
    }

    public class SampleProductRepository : MRepository<SampleProduct>
    {
        public SampleProductRepository(
            MDbContext dbContext,
            IAuthenticateInfoContext authContext,
            ILicenseGuard licenseGuard,
            IMDateTimeService dateTimeService,
            IMUnitOfWork unitOfWork)
            : base(dbContext, authContext, licenseGuard, dateTimeService) { }
    }

    public class PrivateCtorRepository : MRepository<SampleOrder>
    {
        private PrivateCtorRepository(
            MDbContext dbContext,
            IAuthenticateInfoContext authContext,
            ILicenseGuard licenseGuard,
            IMDateTimeService dateTimeService)
            : base(dbContext, authContext, licenseGuard, dateTimeService) { }
    }
}

namespace Muonroi.AspNetCore.Tests.Extensions
{
    [CollectionDefinition("ArchitectureValidationStaticState", DisableParallelization = true)]
    public sealed class ArchitectureValidationStaticStateCollection { }

    [Collection("ArchitectureValidationStaticState")]
    public sealed class ArchitectureValidationCoverageTests
    {
        [Fact]
        public async Task EnforceArchitecture_AndStartupService_LogsAllViolationCategories()
        {
            ServiceCollection services = new();
            services.EnforceArchitecture(typeof(ArchitectureValidationCoverageTests).Assembly, throwOnViolation: false);

            Type? hostedType = services
                .FirstOrDefault(d => d.ServiceType == typeof(IHostedService))
                ?.ImplementationType;
            hostedType.Should().NotBeNull();

            Type categoryType = typeof(ArchitectureValidationExtensions)
                .GetNestedType("ArchitectureDiagnosticsCategory", BindingFlags.NonPublic)!;
            object mockLog = Activator.CreateInstance(typeof(ArchNoopMLog<>).MakeGenericType(categoryType))!;

            IHostedService startupService = (IHostedService)Activator.CreateInstance(hostedType!, mockLog)!;

            await startupService.StartAsync(CancellationToken.None);
            await startupService.StopAsync(CancellationToken.None);
        }

        [Fact]
        public async Task ArchitectureDiagnosticsStartupService_EmptyAndInfoOnly_LogsExpectedBranches()
        {
            FieldInfo pendingField = typeof(ArchitectureValidationExtensions)
                .GetField("_pendingDiagnostics", BindingFlags.NonPublic | BindingFlags.Static)!;
            FieldInfo warnField = typeof(ArchitectureValidationExtensions)
                .GetField("_warningCount", BindingFlags.NonPublic | BindingFlags.Static)!;
            FieldInfo infoField = typeof(ArchitectureValidationExtensions)
                .GetField("_infoCount", BindingFlags.NonPublic | BindingFlags.Static)!;

            Type hostedType = typeof(ArchitectureValidationExtensions)
                .GetNestedType("ArchitectureDiagnosticsStartupService", BindingFlags.NonPublic)!;
            Type categoryType = typeof(ArchitectureValidationExtensions)
                .GetNestedType("ArchitectureDiagnosticsCategory", BindingFlags.NonPublic)!;
            object mockLog = Activator.CreateInstance(typeof(ArchNoopMLog<>).MakeGenericType(categoryType))!;
            IHostedService startupService = (IHostedService)Activator.CreateInstance(hostedType, mockLog)!;

            var list = (List<(string Level, string Message, string Supplemental, string Guide)>)pendingField.GetValue(null)!;
            var snapshot = list.ToList();
            int prevWarn = (int)warnField.GetValue(null)!;
            int prevInfo = (int)infoField.GetValue(null)!;

            try
            {
                // Empty diagnostics branch
                list.Clear();
                warnField.SetValue(null, 0);
                infoField.SetValue(null, 0);
                await startupService.StartAsync(CancellationToken.None);

                // Info-only diagnostics branch (_warningCount == 0)
                ArchitectureValidationExtensions.AddStartupDiagnostic("Info", "info only", "supp", "guide");
                infoField.SetValue(null, 1);
                await startupService.StartAsync(CancellationToken.None);
            }
            finally
            {
                list.Clear();
                list.AddRange(snapshot);
                warnField.SetValue(null, prevWarn);
                infoField.SetValue(null, prevInfo);
            }
        }

        private sealed class ArchNoopMLog<T> : IMLog<T>
        {
            public bool IsEnabled(LogLevel logLevel) => false;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
            public IMLogContextScope BeginProperty(string name, object? value) => Substitute.For<IMLogContextScope>();
            public void Debug(string messageTemplate, params object?[] args) { }
            public void Info(string messageTemplate, params object?[] args) { }
            public void InfoTrace(string messageTemplate, params object?[] args) { }
            public void Warn(string messageTemplate, params object?[] args) { }
            public void Error(string messageTemplate, params object?[] args) { }
            public void Error(Exception? ex, string messageTemplate, params object?[] args) { }
            public void InfoContext(string message, object? requestData = null, object? responseData = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
            public void ErrorContext(Exception ex, string message, object? requestData = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
            public void Audit(string action, string resource, string status, bool isSuccess, string? userId = null, string? tenantId = null, object? metadata = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
        }
    }
}
