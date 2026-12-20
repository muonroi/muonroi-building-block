namespace Muonroi.Data.Dapper.Tests;

public sealed class MDapperRepositoryBaseTests
{
    public sealed class TestDapperRepository(
        ITenantContext tenantContext,
        IMLog<TestDapperRepository>? logger = null)
        : MDapperRepositoryBase<TestDapperRepository>(tenantContext, logger)
    {
        public ITenantContext ExposedTenantContext => TenantContext;
        public IMLog<TestDapperRepository>? ExposedLogger => Logger;

        public MDapperCommand BuildCommand(
            string sql,
            object? parameters = null,
            IDbTransaction? transaction = null,
            CommandType? commandType = null)
            => CreateCommand(sql, parameters, transaction, commandType);

        public void EmitError(Exception ex, string sql) => LogError(ex, sql);
    }

    [Fact]
    public void CreateCommand_WhenTenantIdPresentAndNoParams_InjectsTenantId()
    {
        ITenantContext tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("tenant-42");
        TestDapperRepository repo = new(tenant);
        IDbTransaction tx = Substitute.For<IDbTransaction>();

        MDapperCommand cmd = repo.BuildCommand("SELECT * FROM items WHERE tenant_id = @TenantId", null, tx, CommandType.Text);

        cmd.CommandText.Should().Be("SELECT * FROM items WHERE tenant_id = @TenantId");
        cmd.Transaction.Should().BeSameAs(tx);
        cmd.CommandType.Should().Be(CommandType.Text);
        DynamicParameters dp = cmd.Parameters.Should().BeOfType<DynamicParameters>().Which;
        dp.ParameterNames.Should().Contain("TenantId");
        dp.Get<string>("TenantId").Should().Be("tenant-42");
        repo.ExposedTenantContext.Should().BeSameAs(tenant);
        repo.ExposedLogger.Should().BeNull();
    }

    [Fact]
    public void CreateCommand_WhenParamsAlreadyContainTenantIdCaseInsensitive_DoesNotOverwrite()
    {
        ITenantContext tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("tenant-ambient");
        TestDapperRepository repo = new(tenant);
        DynamicParameters existing = new();
        existing.Add("tenantid", "tenant-explicit");
        existing.Add("Other", 7);

        MDapperCommand cmd = repo.BuildCommand("SELECT 1", existing);

        DynamicParameters dp = cmd.Parameters.Should().BeOfType<DynamicParameters>().Which;
        dp.ParameterNames.Should().Contain("tenantid").And.NotContain("TenantId");
        dp.Get<string>("tenantid").Should().Be("tenant-explicit");
        dp.Get<int>("Other").Should().Be(7);
    }

    [Fact]
    public void CreateCommand_WhenParamsPresentWithoutTenantId_AddsTenantIdAlongsideExistingParams()
    {
        ITenantContext tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("tenant-99");
        TestDapperRepository repo = new(tenant);
        DynamicParameters existing = new();
        existing.Add("Name", "widget");

        MDapperCommand cmd = repo.BuildCommand("SELECT 1", existing);

        DynamicParameters dp = cmd.Parameters.Should().BeOfType<DynamicParameters>().Which;
        dp.Get<string>("Name").Should().Be("widget");
        dp.Get<string>("TenantId").Should().Be("tenant-99");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void CreateCommand_WhenTenantIdNullOrWhitespace_DoesNotInjectTenantId(string? tenantId)
    {
        ITenantContext tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        TestDapperRepository repo = new(tenant);

        MDapperCommand cmd = repo.BuildCommand("SELECT 1");

        DynamicParameters dp = cmd.Parameters.Should().BeOfType<DynamicParameters>().Which;
        dp.ParameterNames.Should().NotContain("TenantId");
    }

    [Fact]
    public void LogError_WhenLoggerAndTenantPresent_LogsTenantIdAndSql()
    {
        ITenantContext tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("tenant-err");
        IMLog<TestDapperRepository> logger = Substitute.For<IMLog<TestDapperRepository>>();
        TestDapperRepository repo = new(tenant, logger);
        InvalidOperationException ex = new("boom");

        repo.EmitError(ex, "SELECT * FROM broken");

        repo.ExposedLogger.Should().BeSameAs(logger);
        logger.Received(1).Error(
            ex,
            "[Dapper] Query failed for Tenant {TenantId}. SQL: {Sql}",
            Arg.Is<object?[]>(args =>
                args.Length == 2
                && Equals(args[0], "tenant-err")
                && Equals(args[1], "SELECT * FROM broken")));
    }

    [Fact]
    public void LogError_WhenTenantIsNull_LogsNonePlaceholder()
    {
        ITenantContext tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns((string?)null);
        IMLog<TestDapperRepository> logger = Substitute.For<IMLog<TestDapperRepository>>();
        TestDapperRepository repo = new(tenant, logger);
        InvalidOperationException ex = new("boom");

        repo.EmitError(ex, "SELECT 1");

        logger.Received(1).Error(
            ex,
            "[Dapper] Query failed for Tenant {TenantId}. SQL: {Sql}",
            Arg.Is<object?[]>(args =>
                args.Length == 2
                && Equals(args[0], "None")
                && Equals(args[1], "SELECT 1")));
    }

    [Fact]
    public void LogError_WhenLoggerIsNull_DoesNotThrow()
    {
        ITenantContext tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("t1");
        TestDapperRepository repo = new(tenant, logger: null);

        Action act = () => repo.EmitError(new InvalidOperationException("boom"), "SELECT 1");

        act.Should().NotThrow();
    }
}
