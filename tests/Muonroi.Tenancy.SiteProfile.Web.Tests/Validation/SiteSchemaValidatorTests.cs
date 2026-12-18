namespace Muonroi.Tenancy.SiteProfile.Web.Tests.Validation;

/// <summary>
/// Unit tests for SiteSchemaValidator.
/// Uses a fake DbContext backed by in-memory SQLite to provide IRelationalModel.
/// Mocks the underlying DbConnection to control INFORMATION_SCHEMA responses.
/// </summary>
public class SiteSchemaValidatorTests
{
    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static IOptions<SiteSchemaValidationOptions> CreateOptions(
        SchemaValidationSeverity severity = SchemaValidationSeverity.WarnOnMismatch,
        string schemaName = "public")
    {
        return Options.Create(new SiteSchemaValidationOptions
        {
            Severity = severity,
            SchemaName = schemaName
        });
    }

    private static IMLog<SiteSchemaValidator> CreateLog()
    {
        return Mock.Of<IMLog<SiteSchemaValidator>>();
    }

    // -----------------------------------------------------------------------
    // SiteSchemaValidationOptions tests
    // -----------------------------------------------------------------------

    [Fact]
    public void SiteSchemaValidationOptions_DefaultSeverity_IsWarnOnMismatch()
    {
        var options = new SiteSchemaValidationOptions();
        Assert.Equal(SchemaValidationSeverity.WarnOnMismatch, options.Severity);
    }

    [Fact]
    public void SiteSchemaValidationOptions_DefaultSchemaName_IsPublic()
    {
        var options = new SiteSchemaValidationOptions();
        Assert.Equal("public", options.SchemaName);
    }

    [Fact]
    public void SiteSchemaValidationOptions_CanSetFailOnMissingSeverity()
    {
        var options = new SiteSchemaValidationOptions
        {
            Severity = SchemaValidationSeverity.FailOnMissing
        };
        Assert.Equal(SchemaValidationSeverity.FailOnMissing, options.Severity);
    }

    [Fact]
    public void SiteSchemaValidationOptions_CanSetSchemaName()
    {
        var options = new SiteSchemaValidationOptions { SchemaName = "dbo" };
        Assert.Equal("dbo", options.SchemaName);
    }

    // -----------------------------------------------------------------------
    // SchemaValidationSeverity enum
    // -----------------------------------------------------------------------

    [Fact]
    public void SchemaValidationSeverity_WarnOnMismatch_IsZero()
    {
        Assert.Equal(0, (int)SchemaValidationSeverity.WarnOnMismatch);
    }

    [Fact]
    public void SchemaValidationSeverity_FailOnMissing_IsOne()
    {
        Assert.Equal(1, (int)SchemaValidationSeverity.FailOnMissing);
    }

    // -----------------------------------------------------------------------
    // SiteSchemaValidationExtensions
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteSchemaValidation_RegistersHostedService()
    {
        var services = new ServiceCollection();

        services.AddSiteSchemaValidation();

        // Verify SiteSchemaValidator is registered as IHostedService via service descriptor
        // (checking descriptors avoids needing to resolve IMLog<T> in this unit test)
        bool hasDescriptor = services.Any(d =>
            d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
            d.ImplementationType == typeof(SiteSchemaValidator));

        Assert.True(hasDescriptor, "SiteSchemaValidator should be registered as IHostedService");
    }

    [Fact]
    public void AddSiteSchemaValidation_WithConfigure_AppliesOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSiteSchemaValidation(o =>
        {
            o.Severity = SchemaValidationSeverity.FailOnMissing;
            o.SchemaName = "dbo";
        });

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<SiteSchemaValidationOptions>>();

        Assert.Equal(SchemaValidationSeverity.FailOnMissing, options.Value.Severity);
        Assert.Equal("dbo", options.Value.SchemaName);
    }

    // -----------------------------------------------------------------------
    // SiteSchemaValidator.StopAsync — is always no-op
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StopAsync_IsNoOp_DoesNotThrow()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var sp = services.BuildServiceProvider();

        var sut = new SiteSchemaValidator(sp, CreateOptions(), CreateLog());

        // StopAsync should complete without exception
        await sut.StopAsync(CancellationToken.None);
    }

    // -----------------------------------------------------------------------
    // SiteSchemaValidator — constructor validation
    // -----------------------------------------------------------------------

    [Fact]
    public void SiteSchemaValidator_NullServiceProvider_ThrowsArgumentNullException()
    {
        Assert.Throws<MArgumentException>(() =>
            new SiteSchemaValidator(null!, CreateOptions(), CreateLog()));
    }

    [Fact]
    public void SiteSchemaValidator_NullOptions_ThrowsArgumentNullException()
    {
        var services = new ServiceCollection();
        var sp = services.BuildServiceProvider();

        Assert.Throws<MArgumentException>(() =>
            new SiteSchemaValidator(sp, null!, CreateLog()));
    }

    [Fact]
    public void SiteSchemaValidator_NullLog_ThrowsArgumentNullException()
    {
        var services = new ServiceCollection();
        var sp = services.BuildServiceProvider();

        Assert.Throws<MArgumentException>(() =>
            new SiteSchemaValidator(sp, CreateOptions(), null!));
    }

    // -----------------------------------------------------------------------
    // SiteSchemaValidator — WarnOnMismatch mode with no DbContexts
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StartAsync_NoDbContextsRegistered_CompletesWithoutError()
    {
        // If no DbContext is registered in DI, StartAsync should silently complete
        var services = new ServiceCollection();
        services.AddLogging();
        var sp = services.BuildServiceProvider();

        var sut = new SiteSchemaValidator(sp, CreateOptions(), CreateLog());

        // Should not throw
        await sut.StartAsync(CancellationToken.None);
    }

    // -----------------------------------------------------------------------
    // SiteSchemaValidator — does NOT inherit from SiteProfileStartupValidator (D-16)
    // -----------------------------------------------------------------------

    [Fact]
    public void SiteSchemaValidator_DoesNotInheritSiteProfileStartupValidator()
    {
        // Verify SiteSchemaValidator is a SEPARATE class, not extending SiteProfileStartupValidator
        var baseType = typeof(SiteSchemaValidator).BaseType;
        Assert.NotEqual("SiteProfileStartupValidator", baseType?.Name);

        // Verify it implements IHostedService directly
        Assert.Contains(typeof(Microsoft.Extensions.Hosting.IHostedService), typeof(SiteSchemaValidator).GetInterfaces());
    }

    // -----------------------------------------------------------------------
    // Relational DbContext + FakeDbConnection tests for ValidateContextAsync & QueryActualColumnsAsync
    // -----------------------------------------------------------------------

    private sealed class SchemaEntity
    {
        public int Id { get; set; }
        public string RequiredName { get; set; } = string.Empty;
        public string? OptionalNote { get; set; }
    }

    private sealed class SchemaTestDbContext(DbContextOptions<SchemaTestDbContext> options) : DbContext(options)
    {
        public DbSet<SchemaEntity> Items => Set<SchemaEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SchemaEntity>(b =>
            {
                b.ToTable("ITEMS");
                b.HasKey(x => x.Id);
                b.Property(x => x.RequiredName).IsRequired();
                b.Property(x => x.OptionalNote).IsRequired(false);
            });
        }
    }

    private sealed class FakeSchemaDbConnection(
        List<(string ColumnName, string IsNullable)> rows,
        ConnectionState initialState = ConnectionState.Closed) : DbConnection
    {
        private ConnectionState _state = initialState;

        public int OpenCount { get; private set; }
        public int CloseCount { get; private set; }

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = "Server=.;Database=FakeSchema;";
        public override string Database => "FakeSchema";
        public override string DataSource => "FakeServer";
        public override string ServerVersion => "15.0";
        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) { }

        public override void Open()
        {
            _state = ConnectionState.Open;
            OpenCount++;
        }

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            Open();
            return Task.CompletedTask;
        }

        public override void Close()
        {
            _state = ConnectionState.Closed;
            CloseCount++;
        }

        public override Task CloseAsync()
        {
            Close();
            return Task.CompletedTask;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => throw new NotImplementedException();

        protected override DbCommand CreateDbCommand() => new FakeSchemaDbCommand(this, rows);
    }

    private sealed class FakeSchemaDbCommand(
        DbConnection connection,
        List<(string ColumnName, string IsNullable)> rows) : DbCommand
    {
        private readonly FakeSchemaDbParameterCollection _parameters = new();

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() => new FakeSchemaDbParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            => new FakeSchemaDbDataReader(rows);

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
            => Task.FromResult<DbDataReader>(new FakeSchemaDbDataReader(rows));
    }

    private sealed class FakeSchemaDbParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class FakeSchemaDbParameterCollection : DbParameterCollection
    {
        private readonly List<object> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add(value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) _items.Add(v!); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) { }
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { }
        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];
        protected override DbParameter GetParameter(string parameterName) => throw new NotImplementedException();
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) => throw new NotImplementedException();
    }

    private sealed class FakeSchemaDbDataReader(List<(string ColumnName, string IsNullable)> rows) : DbDataReader
    {
        private int _index = -1;
        public override int FieldCount => 2;
        public override bool HasRows => rows.Count > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;

        public override bool Read() => ++_index < rows.Count;
        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());

        public override string GetString(int ordinal) => ordinal == 0 ? rows[_index].ColumnName : rows[_index].IsNullable;
        public override object this[int ordinal] => GetString(ordinal);
        public override object this[string name] => throw new NotImplementedException();
        public override bool GetBoolean(int ordinal) => throw new NotImplementedException();
        public override byte GetByte(int ordinal) => throw new NotImplementedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotImplementedException();
        public override char GetChar(int ordinal) => throw new NotImplementedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotImplementedException();
        public override string GetDataTypeName(int ordinal) => "nvarchar";
        public override DateTime GetDateTime(int ordinal) => throw new NotImplementedException();
        public override decimal GetDecimal(int ordinal) => throw new NotImplementedException();
        public override double GetDouble(int ordinal) => throw new NotImplementedException();
        public override Type GetFieldType(int ordinal) => typeof(string);
        public override float GetFloat(int ordinal) => throw new NotImplementedException();
        public override Guid GetGuid(int ordinal) => throw new NotImplementedException();
        public override short GetInt16(int ordinal) => throw new NotImplementedException();
        public override int GetInt32(int ordinal) => throw new NotImplementedException();
        public override long GetInt64(int ordinal) => throw new NotImplementedException();
        public override string GetName(int ordinal) => ordinal == 0 ? "COLUMN_NAME" : "IS_NULLABLE";
        public override int GetOrdinal(string name) => name == "COLUMN_NAME" ? 0 : 1;
        public override object GetValue(int ordinal) => GetString(ordinal);
        public override int GetValues(object[] values) => 0;
        public override bool IsDBNull(int ordinal) => false;
        public override bool NextResult() => false;
        public override System.Collections.IEnumerator GetEnumerator() => throw new NotImplementedException();
    }

    private static SchemaTestDbContext CreateSchemaContext(FakeSchemaDbConnection conn)
    {
        var opts = new DbContextOptionsBuilder<SchemaTestDbContext>()
            .UseSqlServer(conn)
            .Options;
        return new SchemaTestDbContext(opts);
    }

    [Fact]
    public async Task StartAsync_AllColumnsMatch_ClosedAndAlreadyOpenConnection_Passes()
    {
        var matchingRows = new List<(string, string)>
        {
            ("Id", "NO"),
            ("RequiredName", "NO"),
            ("OptionalNote", "YES")
        };

        // 1. Initially closed -> opens and closes
        using var closedConn = new FakeSchemaDbConnection(matchingRows, ConnectionState.Closed);
        var services1 = new ServiceCollection();
        services1.AddScoped<DbContext>(_ => CreateSchemaContext(closedConn));
        using var sp1 = services1.BuildServiceProvider();

        var logMock1 = new Mock<IMLog<SiteSchemaValidator>>();
        var sut1 = new SiteSchemaValidator(sp1, CreateOptions(SchemaValidationSeverity.FailOnMissing, "dbo"), logMock1.Object);
        await sut1.StartAsync(CancellationToken.None);

        closedConn.OpenCount.Should().Be(1);
        closedConn.CloseCount.Should().Be(1);

        // 2. Already open -> does not open or close
        using var openConn = new FakeSchemaDbConnection(matchingRows, ConnectionState.Open);
        var services2 = new ServiceCollection();
        services2.AddScoped<DbContext>(_ => CreateSchemaContext(openConn));
        using var sp2 = services2.BuildServiceProvider();

        var sut2 = new SiteSchemaValidator(sp2, CreateOptions(SchemaValidationSeverity.WarnOnMismatch, "dbo"), CreateLog());
        await sut2.StartAsync(CancellationToken.None);

        openConn.OpenCount.Should().Be(0);
        openConn.CloseCount.Should().Be(0);
    }

    [Fact]
    public async Task StartAsync_MissingAndNullableMismatch_WarnLogsAndFailOnMissingThrows()
    {
        // Missing OptionalNote, RequiredName nullable mismatch (YES in DB vs NO in EF)
        var mismatchRows = new List<(string, string)>
        {
            ("Id", "NO"),
            ("RequiredName", "YES")
        };

        // 1. WarnOnMismatch -> logs warnings, does not throw
        using var conn1 = new FakeSchemaDbConnection(mismatchRows);
        var services1 = new ServiceCollection();
        services1.AddScoped<DbContext>(_ => CreateSchemaContext(conn1));
        using var sp1 = services1.BuildServiceProvider();

        var logMock = new Mock<IMLog<SiteSchemaValidator>>();
        var warnSut = new SiteSchemaValidator(sp1, CreateOptions(SchemaValidationSeverity.WarnOnMismatch, "dbo"), logMock.Object);
        await warnSut.StartAsync(CancellationToken.None);

        logMock.Verify(l => l.Warn(It.IsAny<string>(), It.IsAny<object?[]>()), Times.Exactly(2));

        // 2. FailOnMissing -> throws MException
        using var conn2 = new FakeSchemaDbConnection(mismatchRows);
        var services2 = new ServiceCollection();
        services2.AddScoped<DbContext>(_ => CreateSchemaContext(conn2));
        using var sp2 = services2.BuildServiceProvider();

        var failSut = new SiteSchemaValidator(sp2, CreateOptions(SchemaValidationSeverity.FailOnMissing, "dbo"), CreateLog());
        Func<Task> act = () => failSut.StartAsync(CancellationToken.None);

        await act.Should().ThrowAsync<MException>()
            .WithMessage("*OptionalNote*")
            .WithMessage("*RequiredName*");
    }
}
