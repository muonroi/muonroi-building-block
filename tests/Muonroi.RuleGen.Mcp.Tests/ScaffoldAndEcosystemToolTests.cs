namespace Muonroi.RuleGen.Mcp.Tests;

public sealed class ScaffoldAndEcosystemToolTests
{
    private readonly MJsonSerializeService _jsonService = new();

    [Fact]
    public void ScaffoldRuleClassTool_Handles_Hyphens_And_NonAlphanumeric_RuleCode()
    {
        ScaffoldRuleClassTool tool = new(_jsonService);

        JsonElement hyphenResult = JsonSerializer.Deserialize<JsonElement>(
            tool.Execute("order-limit", "OrderContext", "Sample.Rules", order: 5, hookPoint: "AfterRule", ruleType: "Pricing"));
        Assert.Equal("order_limitRuleSource.cs", hyphenResult.GetProperty("Filename").GetString());
        string hyphenCode = hyphenResult.GetProperty("Code").GetString() ?? string.Empty;
        Assert.Contains("public sealed class Order_limitRuleSource", hyphenCode, StringComparison.Ordinal);
        Assert.Contains("HookPoint = HookPoint.AfterRule", hyphenCode, StringComparison.Ordinal);
        Assert.Contains("implement Pricing rule logic", hyphenCode, StringComparison.Ordinal);

        JsonElement fallbackResult = JsonSerializer.Deserialize<JsonElement>(
            tool.Execute("---", "OrderContext", "Sample.Rules"));
        string fallbackCode = fallbackResult.GetProperty("Code").GetString() ?? string.Empty;
        Assert.Contains("public sealed class GeneratedRuleSource", fallbackCode, StringComparison.Ordinal);
    }

    [Fact]
    public void ScaffoldRepositoryTool_Generates_With_And_Without_Interface()
    {
        ScaffoldRepositoryTool tool = new(_jsonService);

        JsonElement withInterface = JsonSerializer.Deserialize<JsonElement>(
            tool.Execute("Order", "AppDbContext", "Sample.Data", generateInterface: true));
        Assert.Equal("OrderRepository.cs", withInterface.GetProperty("Filename").GetString());
        string codeWithInterface = withInterface.GetProperty("Code").GetString() ?? string.Empty;
        Assert.Contains("public interface IOrderRepository : IMRepository<Order>", codeWithInterface, StringComparison.Ordinal);
        Assert.Contains(": MRepository<Order>(dbContext, authenticateInfoContext, licenseGuard, dateTimeService), IOrderRepository", codeWithInterface, StringComparison.Ordinal);

        JsonElement withoutInterface = JsonSerializer.Deserialize<JsonElement>(
            tool.Execute("Invoice", "AppDbContext", "Sample.Data", generateInterface: false));
        Assert.Equal("InvoiceRepository.cs", withoutInterface.GetProperty("Filename").GetString());
        string codeWithoutInterface = withoutInterface.GetProperty("Code").GetString() ?? string.Empty;
        Assert.DoesNotContain("public interface IInvoiceRepository", codeWithoutInterface, StringComparison.Ordinal);
        Assert.Contains(": MRepository<Invoice>(dbContext, authenticateInfoContext, licenseGuard, dateTimeService)", codeWithoutInterface, StringComparison.Ordinal);
    }

    [Fact]
    public void ScaffoldDbContextTool_Generates_DbSets_And_Handles_Null_Entities()
    {
        ScaffoldDbContextTool tool = new(_jsonService);

        JsonElement withEntities = JsonSerializer.Deserialize<JsonElement>(
            tool.Execute("BillingDbContext", "Sample.Data", ["Order", "Invoice"]));
        Assert.Equal("BillingDbContext.cs", withEntities.GetProperty("Filename").GetString());
        string codeWithEntities = withEntities.GetProperty("Code").GetString() ?? string.Empty;
        Assert.Contains("public DbSet<Order> Orders => Set<Order>();", codeWithEntities, StringComparison.Ordinal);
        Assert.Contains("public DbSet<Invoice> Invoices => Set<Invoice>();", codeWithEntities, StringComparison.Ordinal);
        Assert.Contains(": MDbContext(options, mediator, licenseGuard, logger, dateTimeService)", codeWithEntities, StringComparison.Ordinal);

        JsonElement withoutEntities = JsonSerializer.Deserialize<JsonElement>(
            tool.Execute("EmptyDbContext", "Sample.Data", entityNames: null));
        Assert.Equal("EmptyDbContext.cs", withoutEntities.GetProperty("Filename").GetString());
        string codeWithoutEntities = withoutEntities.GetProperty("Code").GetString() ?? string.Empty;
        Assert.DoesNotContain("DbSet<", codeWithoutEntities, StringComparison.Ordinal);
    }

    [Fact]
    public void ScaffoldServiceTool_Generates_All_Dependencies_And_No_Dependencies_Variants()
    {
        ScaffoldServiceTool tool = new(_jsonService);

        JsonElement allDeps = JsonSerializer.Deserialize<JsonElement>(
            tool.Execute(
                "OrderService",
                "Sample.Services",
                interfaceName: null,
                includeDateTime: true,
                includeJson: true,
                includeLogging: true,
                includeContext: true));
        Assert.Equal("OrderService.cs", allDeps.GetProperty("Filename").GetString());
        string allDepsCode = allDeps.GetProperty("Code").GetString() ?? string.Empty;
        Assert.Contains("public interface IOrderService", allDepsCode, StringComparison.Ordinal);
        Assert.Contains("IMDateTimeService dateTimeService", allDepsCode, StringComparison.Ordinal);
        Assert.Contains("IMJsonSerializeService jsonSerializeService", allDepsCode, StringComparison.Ordinal);
        Assert.Contains("IMLog<OrderService> log", allDepsCode, StringComparison.Ordinal);
        Assert.Contains("ISystemExecutionContextAccessor contextAccessor", allDepsCode, StringComparison.Ordinal);
        Assert.Contains("dateTimeService.UtcNow()", allDepsCode, StringComparison.Ordinal);
        Assert.Contains("contextAccessor.Get()?.TenantId", allDepsCode, StringComparison.Ordinal);
        Assert.Contains("log.Info(", allDepsCode, StringComparison.Ordinal);

        JsonElement noDeps = JsonSerializer.Deserialize<JsonElement>(
            tool.Execute(
                "PingService",
                "Sample.Services",
                interfaceName: "ICustomPing",
                includeDateTime: false,
                includeJson: false,
                includeLogging: false,
                includeContext: false));
        Assert.Equal("PingService.cs", noDeps.GetProperty("Filename").GetString());
        string noDepsCode = noDeps.GetProperty("Code").GetString() ?? string.Empty;
        Assert.Contains("public interface ICustomPing", noDepsCode, StringComparison.Ordinal);
        Assert.Contains("public sealed class PingService : ICustomPing", noDepsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("dateTimeService.UtcNow()", noDepsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("contextAccessor.Get()", noDepsCode, StringComparison.Ordinal);
        Assert.DoesNotContain("log.Info(", noDepsCode, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DateTime.Now", null, "MBB001", "_dateTimeService.UtcNow()", false)]
    [InlineData("serialize(x)", "json", "MBB002", "_jsonSerializeService.Serialize(value)", true)]
    [InlineData("public class AppDbContext : DbContext", null, "MBB003", ": MDbContext", true)]
    [InlineData("new AsyncLocal<string>()", null, "MBB004", "_contextAccessor.Get()", true)]
    [InlineData("ambient state", "context", "MBB004", "_contextAccessor.Get()", true)]
    [InlineData("LogContext.PushProperty(\"k\", \"v\")", null, "MBB004", "_contextAccessor.Get()", true)]
    [InlineData("scoped properties", "logging", "MBB007", "_logContext.PushProperty(key, value)", true)]
    [InlineData("var total = a + b;", null, "Unknown", "var total = a + b;", false)]
    public void SuggestEcosystemWrapperTool_Covers_All_Mbb_Rules_And_Fallback(
        string snippet,
        string? violationType,
        string expectedRule,
        string expectedCorrected,
        bool expectedExemption)
    {
        SuggestEcosystemWrapperTool tool = new(_jsonService);

        JsonElement result = JsonSerializer.Deserialize<JsonElement>(tool.Execute(snippet, violationType));

        Assert.Equal(expectedRule, result.GetProperty("MbbRule").GetString());
        Assert.Equal(expectedCorrected, result.GetProperty("Corrected").GetString());
        Assert.Equal(expectedExemption, result.GetProperty("ExemptionAvailable").GetBoolean());
    }
}
