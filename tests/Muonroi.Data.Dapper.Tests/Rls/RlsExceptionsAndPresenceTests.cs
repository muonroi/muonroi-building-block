using Microsoft.Extensions.Hosting;

namespace Muonroi.Data.Dapper.Tests.Rls;

/// <summary>
/// Unit tests covering RLS exceptions, object presence catalog queries, startup verifier,
/// guarantee provider fallback, DI registration edge branches, and setter null-logger/async-null branches.
/// </summary>
public sealed class RlsExceptionsAndPresenceTests
{
    private sealed class ScalarFakeDbConnection(object? scalarResult) : DbConnection
    {
        public List<string> ExecutedSql { get; } = [];

#pragma warning disable CS8765
        public override string ConnectionString { get; set; } = string.Empty;
#pragma warning restore CS8765
        public override string Database => string.Empty;
        public override string DataSource => string.Empty;
        public override string ServerVersion => string.Empty;
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotImplementedException();
        protected override DbCommand CreateDbCommand() => new ScalarFakeDbCommand(ExecutedSql, scalarResult);
    }

    private sealed class ScalarFakeDbCommand(List<string> sqlLog, object? scalarResult) : DbCommand
    {
        private readonly FakeDbParameterCollection _parameters = new();

#pragma warning disable CS8765
        public override string CommandText { get; set; } = string.Empty;
#pragma warning restore CS8765
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override void Prepare() { }
        public override int ExecuteNonQuery() => 0;

        public override object? ExecuteScalar()
        {
            sqlLog.Add(CommandText);
            return scalarResult;
        }

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            sqlLog.Add(CommandText);
            return Task.FromResult(scalarResult);
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotImplementedException();
        protected override DbParameter CreateDbParameter() => new FakeDbParameter();
    }

    // -------------------------------------------------------------------------
    // MissingTenantContextException
    // -------------------------------------------------------------------------

    [Fact]
    public void MissingTenantContextException_CustomMessageConstructor_SetsMessageAndErrorCode()
    {
        MissingTenantContextException ex = new(message: "Custom strict-mode message");

        ex.Message.Should().Be("Custom strict-mode message");
        ex.ErrorCode.Should().Be("RLS_MISSING_TENANT_CONTEXT");
    }

    // -------------------------------------------------------------------------
    // RlsObjectsMissingException
    // -------------------------------------------------------------------------

    [Fact]
    public void RlsObjectsMissingException_PostgreSql_BuildsActionableMessage()
    {
        RlsObjectsMissingException ex = new(DapperRlsProvider.PostgreSql);

        ex.ErrorCode.Should().Be("RLS_OBJECTS_MISSING");
        ex.Message.Should().Contain("PostgreSql")
            .And.Contain("tenant_isolation")
            .And.Contain("0001_enable_rls_postgres.sql");
    }

    [Fact]
    public void RlsObjectsMissingException_MsSql_BuildsActionableMessage()
    {
        RlsObjectsMissingException ex = new(DapperRlsProvider.MsSql);

        ex.ErrorCode.Should().Be("RLS_OBJECTS_MISSING");
        ex.Message.Should().Contain("MsSql")
            .And.Contain("dbo.fn_tenant_access")
            .And.Contain("_TenantIsolation")
            .And.Contain("0001_enable_rls_sqlserver.sql");
    }

    [Fact]
    public void RlsObjectsMissingException_OtherProvider_BuildsGenericMessage()
    {
        RlsObjectsMissingException ex = new(DapperRlsProvider.MySql);

        ex.ErrorCode.Should().Be("RLS_OBJECTS_MISSING");
        ex.Message.Should().Contain("MySql")
            .And.Contain("provider-specific RLS migration DDL");
    }

    [Fact]
    public void RlsObjectsMissingException_CustomMessage_SetsMessageAndErrorCode()
    {
        RlsObjectsMissingException ex = new("Custom missing objects message");

        ex.ErrorCode.Should().Be("RLS_OBJECTS_MISSING");
        ex.Message.Should().Be("Custom missing objects message");
    }

    // -------------------------------------------------------------------------
    // RlsGuaranteeProvider default fallback branch
    // -------------------------------------------------------------------------

    [Fact]
    public void RlsGuaranteeProvider_UnknownEnumValue_FallsBackToNative()
    {
        IRlsGuaranteeProvider sut = new RlsGuaranteeProvider((DapperRlsProvider)999);

        sut.GuaranteeLevel.Should().Be(RlsGuaranteeLevel.Native);
    }

    // -------------------------------------------------------------------------
    // RlsObjectPresenceQueries
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0L, true)]
    [InlineData(2L, false)]
    public async Task RlsObjectPresenceQueries_PostgreSql_ReturnsExpectedHealth(long missingCount, bool expected)
    {
        await using ScalarFakeDbConnection conn = new(missingCount);

        bool healthy = await RlsObjectPresenceQueries.IsHealthyAsync(DapperRlsProvider.PostgreSql, conn);

        healthy.Should().Be(expected);
        conn.ExecutedSql.Should().ContainSingle()
            .Which.Should().Contain("tenant_isolation")
            .And.Contain("relforcerowsecurity");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task RlsObjectPresenceQueries_MsSql_ReturnsExpectedHealth(int healthyFlag, bool expected)
    {
        await using ScalarFakeDbConnection conn = new(healthyFlag);

        bool healthy = await RlsObjectPresenceQueries.IsHealthyAsync(DapperRlsProvider.MsSql, conn);

        healthy.Should().Be(expected);
        conn.ExecutedSql.Should().ContainSingle()
            .Which.Should().Contain("dbo.fn_tenant_access")
            .And.Contain("_TenantIsolation");
    }

    [Fact]
    public async Task RlsObjectPresenceQueries_UnsupportedProvider_ReturnsFalseWithoutQuery()
    {
        await using ScalarFakeDbConnection conn = new(1);

        bool healthy = await RlsObjectPresenceQueries.IsHealthyAsync(DapperRlsProvider.MySql, conn);

        healthy.Should().BeFalse();
        conn.ExecutedSql.Should().BeEmpty();
    }

    // -------------------------------------------------------------------------
    // RlsStartupVerifier
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RlsStartupVerifier_WhenVerifyFalseWithLogger_SkipsAndLogsInfo()
    {
        IConnectionStringProvider connStrings = Substitute.For<IConnectionStringProvider>();
        SpyIMLog<RlsStartupVerifier> spyLog = new();
        RlsStartupVerifier sut = new(DapperRlsProvider.PostgreSql, verify: false, connStrings, spyLog);

        await sut.StartingAsync(CancellationToken.None);

        spyLog.InfoCallCount.Should().Be(1);
        connStrings.DidNotReceive().GetConnectionString(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>());
    }

    [Fact]
    public async Task RlsStartupVerifier_WhenVerifyFalseWithoutLogger_SkipsSilently()
    {
        IConnectionStringProvider connStrings = Substitute.For<IConnectionStringProvider>();
        RlsStartupVerifier sut = new(DapperRlsProvider.PostgreSql, verify: false, connStrings, log: null);

        await sut.StartingAsync(CancellationToken.None);

        connStrings.DidNotReceive().GetConnectionString(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>());
    }

    [Fact]
    public async Task RlsStartupVerifier_WhenUnsupportedProvider_ThrowsMInternalException()
    {
        IConnectionStringProvider connStrings = Substitute.For<IConnectionStringProvider>();
        connStrings.GetConnectionString("default", false, false).Returns("Server=localhost;");
        RlsStartupVerifier sut = new(DapperRlsProvider.MySql, verify: true, connStrings);

        Func<Task> act = () => sut.StartingAsync(CancellationToken.None);

        MInternalException ex = (await act.Should().ThrowAsync<MInternalException>()).Which;
        ex.ErrorCode.Should().Be("NOT_SUPPORTED");
    }

    [Fact]
    public async Task RlsStartupVerifier_PostgreSql_WithCanceledToken_AttemptsOpenAndThrowsCancellation()
    {
        IConnectionStringProvider connStrings = Substitute.For<IConnectionStringProvider>();
        connStrings.GetConnectionString("default", false, false)
            .Returns("Host=127.0.0.1;Port=5432;Database=test;Username=test;Password=test");
        RlsStartupVerifier sut = new(DapperRlsProvider.PostgreSql, verify: true, connStrings);
        using CancellationTokenSource cts = new();
        cts.Cancel();

        Func<Task> act = () => sut.StartingAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        connStrings.Received(1).GetConnectionString("default", false, false);
    }

    [Fact]
    public async Task RlsStartupVerifier_MsSql_WithCanceledToken_AttemptsOpenAndThrowsCancellation()
    {
        IConnectionStringProvider connStrings = Substitute.For<IConnectionStringProvider>();
        connStrings.GetConnectionString("default", false, false)
            .Returns("Server=127.0.0.1,1433;Database=test;User Id=test;Password=test;TrustServerCertificate=True;");
        RlsStartupVerifier sut = new(DapperRlsProvider.MsSql, verify: true, connStrings);
        using CancellationTokenSource cts = new();
        cts.Cancel();

        Func<Task> act = () => sut.StartingAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        connStrings.Received(1).GetConnectionString("default", false, false);
    }

    [Fact]
    public async Task RlsStartupVerifier_LifecycleNoOpMethods_CompleteImmediately()
    {
        IConnectionStringProvider connStrings = Substitute.For<IConnectionStringProvider>();
        RlsStartupVerifier sut = new(DapperRlsProvider.PostgreSql, verify: false, connStrings);

        await sut.StartAsync(CancellationToken.None);
        await sut.StartedAsync(CancellationToken.None);
        await sut.StoppingAsync(CancellationToken.None);
        await sut.StopAsync(CancellationToken.None);
        await sut.StoppedAsync(CancellationToken.None);
    }

    // -------------------------------------------------------------------------
    // DapperRlsServiceCollectionExtensions remaining branches
    // -------------------------------------------------------------------------

    [Fact]
    public void AddMuonroiDapperRls_WhenServicesNull_ThrowsMArgumentException()
    {
        IServiceCollection services = null!;

        Action act = () => services.AddMuonroiDapperRls();

        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddMuonroiDapperRls_WhenNoIConfigurationRegistered_ReturnsEarlyWithoutRegisteringRls()
    {
        ServiceCollection sc = new();
        sc.AddScoped<IDapper>(_ => Substitute.For<IDapper>());

        IServiceCollection returned = sc.AddMuonroiDapperRls();

        returned.Should().BeSameAs(sc);
        using ServiceProvider sp = sc.BuildServiceProvider();
        sp.GetService<ITenantSessionContextSetter>().Should().BeNull();
        sp.GetService<IRlsGuaranteeProvider>().Should().BeNull();
    }

    [Fact]
    public void AddMuonroiDapperRls_WithConfigureDelegateAndHostedServiceResolution_ResolvesVerifier()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MultiTenantConfigs:EnableRowLevelSecurity"] = "true",
                ["MultiTenantConfigs:DapperRls:Provider"] = "PostgreSql"
            })
            .Build();

        ServiceCollection sc = new();
        sc.AddSingleton<IConfiguration>(config);
        sc.AddLogging();
        sc.AddScoped<IDapper>(_ => Substitute.For<IDapper>());
        sc.AddSingleton<IConnectionStringProvider, TestConnectionStringProvider>();
        sc.AddScoped<ITenantContext>(_ => new SpyITenantContext("t1"));

        bool configureCalled = false;
        sc.AddMuonroiDapperRls(opts =>
        {
            configureCalled = true;
            opts.StrictMode = true;
            opts.VerifyRlsObjectsOnStartup = false;
            opts.BypassRoleName = "custom_bypass_role";
        });

        configureCalled.Should().BeTrue();
        using ServiceProvider sp = sc.BuildServiceProvider();
        IHostedService[] hostedServices = sp.GetServices<IHostedService>().ToArray();
        hostedServices.Should().ContainSingle(s => s is RlsStartupVerifier);
    }

    // -------------------------------------------------------------------------
    // Setters: null-logger branches & ApplyAsync with null tenant
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MsSqlSetter_NullLoggerAndAsyncNullTenant_CompletesAllBranches()
    {
        MsSqlTenantSessionContextSetter sut = new(log: null);
        await using FakeDbConnection conn = new();

        sut.Apply(conn, null);
        sut.Apply(conn, "t-sync");
        await sut.ApplyAsync(conn, null, CancellationToken.None);

        using (DapperRlsBypass.Enter())
        {
            sut.Apply(conn, null);
            await sut.ApplyAsync(conn, null, CancellationToken.None);
        }

        conn.ExecutedCommands.Should().HaveCount(8);
    }

    [Fact]
    public async Task MySqlSetter_NullLoggerAndAsyncNullTenant_CompletesAllBranches()
    {
        MySqlTenantSessionContextSetter sut = new(log: null);
        await using FakeDbConnection conn = new();

        sut.Apply(conn, null);
        sut.Apply(conn, "t-sync");
        await sut.ApplyAsync(conn, null, CancellationToken.None);

        conn.ExecutedCommands.Should().HaveCount(3);
        conn.ExecutedCommands[2].ParameterValue.Should().Be(string.Empty);
    }

    [Fact]
    public async Task PostgreSqlSetter_NullLoggerAndAsyncNullTenant_CompletesAllBranches()
    {
        PostgreSqlTenantSessionContextSetter sut = new("app_rls_bypass", log: null);
        await using FakeDbConnection conn = new();

        sut.Apply(conn, null);
        sut.Apply(conn, "t-sync");
        await sut.ApplyAsync(conn, null, CancellationToken.None);

        using (DapperRlsBypass.Enter())
        {
            sut.Apply(conn, null);
            await sut.ApplyAsync(conn, null, CancellationToken.None);
        }

        conn.ExecutedCommands.Should().HaveCount(5);
        conn.ExecutedCommands[2].ParameterValue.Should().Be(string.Empty);
    }
}
