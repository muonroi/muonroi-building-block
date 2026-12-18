using System.Collections;
using Dapper.Extensions.SQL;

namespace Muonroi.Data.Dapper.Tests.Rls;

/// <summary>
/// Exercises every single public override on <see cref="TenantRlsDapper{TConn}"/> (all 110 overloads)
/// through a fully-functional in-memory <see cref="DbConnection"/> / <see cref="DbDataReader"/>
/// and mocked <see cref="ISQLManager"/>, asserting sync vs async guard routing on every path.
/// </summary>
[Collection("DapperSqlMapper")]
public sealed class TenantRlsDapperAllOverridesTests
{
    public sealed class Row
    {
        public int Id { get; set; }
    }

    private sealed class RichFakeDbConnection : DbConnection
    {
#pragma warning disable CS8765
        public override string ConnectionString { get; set; } = string.Empty;
#pragma warning restore CS8765
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotImplementedException();
        protected override DbCommand CreateDbCommand() => new RichFakeDbCommand();
    }

    private sealed class RichFakeDbCommand : DbCommand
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
        public override int ExecuteNonQuery() => 1;
        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) => Task.FromResult(1);
        public override object ExecuteScalar() => 1;
        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) => Task.FromResult<object?>(1);

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => new RichFakeDbDataReader();

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
            => Task.FromResult<DbDataReader>(new RichFakeDbDataReader());

        protected override DbParameter CreateDbParameter() => new FakeDbParameter();
    }

    /// <summary>
    /// Minimal in-memory <see cref="DbDataReader"/> providing 5 result sets, each containing
    /// 1 row with 7 integer columns named "Id" (supporting up to 7-type Dapper multi-mapping
    /// with splitOn="Id" and up to 5-tuple QueryMultipleAsync).
    /// </summary>
    private sealed class RichFakeDbDataReader : DbDataReader
    {
        private const int ColumnCount = 7;
        private const int MaxResultSets = 5;
        private int _resultSetIndex;
        private bool _rowRead;
        private bool _closed;

        public override int FieldCount => ColumnCount;
        public override int Depth => 0;
        public override bool HasRows => true;
        public override bool IsClosed => _closed;
        public override int RecordsAffected => 1;
        public override object this[int ordinal] => 1;
        public override object this[string name] => 1;

        public override bool Read()
        {
            if (_rowRead)
            {
                return false;
            }

            _rowRead = true;
            return true;
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());

        public override bool NextResult()
        {
            if (_resultSetIndex + 1 >= MaxResultSets)
            {
                return false;
            }

            _resultSetIndex++;
            _rowRead = false;
            return true;
        }

        public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => Task.FromResult(NextResult());

        public override void Close() => _closed = true;
        public override string GetName(int ordinal) => "Id";
        public override int GetOrdinal(string name) => 0;
        public override Type GetFieldType(int ordinal) => typeof(int);
        public override string GetDataTypeName(int ordinal) => "int4";
        public override object GetValue(int ordinal) => 1;
        public override int GetValues(object[] values)
        {
            int count = Math.Min(values.Length, ColumnCount);
            for (int i = 0; i < count; i++)
            {
                values[i] = 1;
            }
            return count;
        }

        public override bool IsDBNull(int ordinal) => false;
        public override bool GetBoolean(int ordinal) => true;
        public override byte GetByte(int ordinal) => 1;
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int ordinal) => '1';
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override DateTime GetDateTime(int ordinal) => DateTime.UnixEpoch;
        public override decimal GetDecimal(int ordinal) => 1m;
        public override double GetDouble(int ordinal) => 1d;
        public override float GetFloat(int ordinal) => 1f;
        public override Guid GetGuid(int ordinal) => Guid.Empty;
        public override short GetInt16(int ordinal) => 1;
        public override int GetInt32(int ordinal) => 1;
        public override long GetInt64(int ordinal) => 1L;
        public override string GetString(int ordinal) => "1";
        public override IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
    }

    private sealed class RichTestableTenantRlsDapper : TenantRlsDapper<NpgsqlConnection>
    {
        private static readonly FieldInfo ConnField =
            typeof(BaseDapper<NpgsqlConnection>)
                .GetField("<Conn>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("BaseDapper<TConn> '<Conn>k__BackingField' not found.");

        public RichTestableTenantRlsDapper(
            IServiceProvider sp,
            ITenantSessionContextSetter setter,
            ITenantContext tenantContext)
            : base(sp, "test", false, false, setter, tenantContext)
        {
            RichFakeDbConnection fakeConn = new();
            ConnField.SetValue(this, new Lazy<IDbConnection>(() => fakeConn, LazyThreadSafetyMode.None));
        }
    }

    private static (RichTestableTenantRlsDapper Sut, SpyITenantSessionContextSetter Spy) CreateSut()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:test"] = "Host=localhost;Database=testdb;Username=test;Password=test"
            })
            .Build();

        ISQLManager sqlManager = Substitute.For<ISQLManager>();
        sqlManager.GetSQL(Arg.Any<string>()).Returns("SELECT 1 AS Id");
        sqlManager.GetPagingSQL(Arg.Any<string>()).Returns(("SELECT 1", "SELECT 1 AS Id"));

        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IConnectionStringProvider, TestConnectionStringProvider>();
        services.AddSingleton(sqlManager);
        services.AddLogging();

        ServiceProvider sp = services.BuildServiceProvider();
        SpyITenantSessionContextSetter spy = new();
        RichTestableTenantRlsDapper sut = new(sp, spy, new SpyITenantContext("tenant-all"));
        return (sut, spy);
    }

    [Fact]
    public async Task Execute_ExecuteReader_ExecuteScalar_AllSyncAndAsyncOverloads_InvokeCorrectGuard()
    {
        var (sut, spy) = CreateSut();
        SQLName sqlName = new("test.exec");
        CommandDefinition cmd = new("SELECT 1");

        sut.Execute("SELECT 1").Should().Be(1);
        sut.Execute(sqlName).Should().Be(1);
        using (IDataReader r1 = sut.ExecuteReader("SELECT 1")) { r1.Should().NotBeNull(); }
        using (IDataReader r2 = sut.ExecuteReader(sqlName)) { r2.Should().NotBeNull(); }
        sut.ExecuteScalar<int>("SELECT 1").Should().Be(1);
        sut.ExecuteScalar<int>(sqlName).Should().Be(1);

        // 3 string overloads + 3 SQLName overloads (each SQLName delegates to its string overload in BaseDapper)
        spy.ApplyCallCount.Should().Be(9);
        spy.ApplyAsyncCallCount.Should().Be(0);

        (await sut.ExecuteAsync(cmd)).Should().Be(1);
        (await sut.ExecuteAsync("SELECT 1")).Should().Be(1);
        (await sut.ExecuteAsync(sqlName)).Should().Be(1);
        using (IDataReader r3 = await sut.ExecuteReaderAsync(cmd)) { r3.Should().NotBeNull(); }
        using (IDataReader r4 = await sut.ExecuteReaderAsync("SELECT 1")) { r4.Should().NotBeNull(); }
        using (IDataReader r5 = await sut.ExecuteReaderAsync(sqlName)) { r5.Should().NotBeNull(); }
        (await sut.ExecuteScalarAsync<int>(cmd)).Should().Be(1);
        (await sut.ExecuteScalarAsync<int>("SELECT 1")).Should().Be(1);
        (await sut.ExecuteScalarAsync<int>(sqlName)).Should().Be(1);

        spy.ApplyCallCount.Should().Be(9);
        spy.ApplyAsyncCallCount.Should().BeGreaterThanOrEqualTo(9);
    }

    [Fact]
    public void Query_AllSyncOverloads_IncludingMultiMap2To7_InvokeSyncGuard()
    {
        var (sut, spy) = CreateSut();
        SQLName sqlName = new("test.query");

        sut.Query("SELECT 1 AS Id").Should().ContainSingle();
        sut.Query(sqlName).Should().ContainSingle();
        sut.Query<Row>("SELECT 1 AS Id").Should().ContainSingle();
        sut.Query<Row>(sqlName).Should().ContainSingle();

        sut.Query<Row, Row, Row>("SELECT 1", (a, _) => a).Should().ContainSingle();
        sut.Query<Row, Row, Row>(sqlName, (a, _) => a).Should().ContainSingle();

        sut.Query<Row, Row, Row, Row>("SELECT 1", (a, _, _) => a).Should().ContainSingle();
        sut.Query<Row, Row, Row, Row>(sqlName, (a, _, _) => a).Should().ContainSingle();

        sut.Query<Row, Row, Row, Row, Row>("SELECT 1", (a, _, _, _) => a).Should().ContainSingle();
        sut.Query<Row, Row, Row, Row, Row>(sqlName, (a, _, _, _) => a).Should().ContainSingle();

        sut.Query<Row, Row, Row, Row, Row, Row>("SELECT 1", (a, _, _, _, _) => a).Should().ContainSingle();
        sut.Query<Row, Row, Row, Row, Row, Row>(sqlName, (a, _, _, _, _) => a).Should().ContainSingle();

        sut.Query<Row, Row, Row, Row, Row, Row, Row>("SELECT 1", (a, _, _, _, _, _) => a).Should().ContainSingle();
        sut.Query<Row, Row, Row, Row, Row, Row, Row>(sqlName, (a, _, _, _, _, _) => a).Should().ContainSingle();

        sut.Query<Row, Row, Row, Row, Row, Row, Row, Row>("SELECT 1", (a, _, _, _, _, _, _) => a).Should().ContainSingle();
        sut.Query<Row, Row, Row, Row, Row, Row, Row, Row>(sqlName, (a, _, _, _, _, _, _) => a).Should().ContainSingle();

        // 8 string overloads + 8 SQLName overloads (each SQLName delegates to its string overload in BaseDapper)
        spy.ApplyCallCount.Should().Be(24);
        spy.ApplyAsyncCallCount.Should().Be(0);
    }

    [Fact]
    public async Task QueryAsync_AllAsyncOverloads_IncludingMultiMap2To7_InvokeAsyncGuard()
    {
        var (sut, spy) = CreateSut();
        SQLName sqlName = new("test.queryAsync");
        CommandDefinition cmd = new("SELECT 1 AS Id");

        (await sut.QueryAsync(cmd)).Should().ContainSingle();
        (await sut.QueryAsync<Row>(cmd)).Should().ContainSingle();
        (await sut.QueryAsync("SELECT 1 AS Id")).Should().ContainSingle();
        (await sut.QueryAsync(sqlName)).Should().ContainSingle();
        (await sut.QueryAsync<Row>("SELECT 1 AS Id")).Should().ContainSingle();
        (await sut.QueryAsync<Row>(sqlName)).Should().ContainSingle();

        (await sut.QueryAsync<Row, Row, Row>(cmd, (a, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row>("SELECT 1", (a, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row>(sqlName, (a, _) => a)).Should().ContainSingle();

        (await sut.QueryAsync<Row, Row, Row, Row>(cmd, (a, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row>("SELECT 1", (a, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row>(sqlName, (a, _, _) => a)).Should().ContainSingle();

        (await sut.QueryAsync<Row, Row, Row, Row, Row>(cmd, (a, _, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row, Row>("SELECT 1", (a, _, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row, Row>(sqlName, (a, _, _, _) => a)).Should().ContainSingle();

        (await sut.QueryAsync<Row, Row, Row, Row, Row, Row>(cmd, (a, _, _, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row, Row, Row>("SELECT 1", (a, _, _, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row, Row, Row>(sqlName, (a, _, _, _, _) => a)).Should().ContainSingle();

        (await sut.QueryAsync<Row, Row, Row, Row, Row, Row, Row>(cmd, (a, _, _, _, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row, Row, Row, Row>("SELECT 1", (a, _, _, _, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row, Row, Row, Row>(sqlName, (a, _, _, _, _, _) => a)).Should().ContainSingle();

        (await sut.QueryAsync<Row, Row, Row, Row, Row, Row, Row, Row>(cmd, (a, _, _, _, _, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row, Row, Row, Row, Row>("SELECT 1", (a, _, _, _, _, _, _) => a)).Should().ContainSingle();
        (await sut.QueryAsync<Row, Row, Row, Row, Row, Row, Row, Row>(sqlName, (a, _, _, _, _, _, _) => a)).Should().ContainSingle();

        spy.ApplyCallCount.Should().Be(0);
        // 8 CommandDefinition + 8 string + 8 SQLName (each SQLName delegates to its string overload in BaseDapper)
        spy.ApplyAsyncCallCount.Should().Be(32);
    }

    [Fact]
    public async Task QueryFirst_QuerySingle_AllOverloads_InvokeCorrectGuard()
    {
        var (sut, spy) = CreateSut();
        SQLName sqlName = new("test.single");
        CommandDefinition cmd = new("SELECT 1 AS Id");

        sut.QueryFirstOrDefault<Row>("SELECT 1 AS Id").Id.Should().Be(1);
        sut.QueryFirstOrDefault<Row>(sqlName).Id.Should().Be(1);
        sut.QueryFirstOrDefault("SELECT 1 AS Id").Should().NotBeNull();
        sut.QueryFirstOrDefault(sqlName).Should().NotBeNull();

        sut.QuerySingleOrDefault("SELECT 1 AS Id").Should().NotBeNull();
        sut.QuerySingleOrDefault(sqlName).Should().NotBeNull();
        sut.QuerySingleOrDefault<Row>("SELECT 1 AS Id").Id.Should().Be(1);
        sut.QuerySingleOrDefault<Row>(sqlName).Id.Should().Be(1);

        // 4 string + 4 SQLName (each SQLName delegates to its string overload in BaseDapper)
        spy.ApplyCallCount.Should().Be(12);
        spy.ApplyAsyncCallCount.Should().Be(0);

        (await sut.QueryFirstAsync<Row>(cmd)).Id.Should().Be(1);
        (await sut.QueryFirstOrDefaultAsync<Row>(cmd)).Id.Should().Be(1);
        (await sut.QueryFirstOrDefaultAsync(cmd)).Should().NotBeNull();
        (await sut.QueryFirstOrDefaultAsync<Row>("SELECT 1 AS Id")).Id.Should().Be(1);
        (await sut.QueryFirstOrDefaultAsync<Row>(sqlName)).Id.Should().Be(1);
        (await sut.QueryFirstOrDefaultAsync("SELECT 1 AS Id")).Should().NotBeNull();
        (await sut.QueryFirstOrDefaultAsync(sqlName)).Should().NotBeNull();

        (await sut.QuerySingleAsync<Row>(cmd)).Id.Should().Be(1);
        (await sut.QuerySingleOrDefaultAsync<Row>(cmd)).Id.Should().Be(1);
        (await sut.QuerySingleOrDefaultAsync(cmd)).Should().NotBeNull();
        (await sut.QuerySingleOrDefaultAsync("SELECT 1 AS Id")).Should().NotBeNull();
        (await sut.QuerySingleOrDefaultAsync(sqlName)).Should().NotBeNull();
        (await sut.QuerySingleOrDefaultAsync<Row>("SELECT 1 AS Id")).Id.Should().Be(1);
        (await sut.QuerySingleOrDefaultAsync<Row>(sqlName)).Id.Should().Be(1);

        spy.ApplyCallCount.Should().Be(12);
        spy.ApplyAsyncCallCount.Should().BeGreaterThanOrEqualTo(14);
    }

    [Fact]
    public async Task QueryMultiple_AllSyncAndAsyncOverloads_InvokeCorrectGuard()
    {
        var (sut, spy) = CreateSut();
        SQLName sqlName = new("test.multi");
        CommandDefinition cmd = new("SELECT 1 AS Id");

        int readerHits = 0;
        sut.QueryMultiple("SELECT 1 AS Id", r => { r.Read<Row>(); readerHits++; });
        sut.QueryMultiple(sqlName, r => { r.Read<Row>(); readerHits++; });
        readerHits.Should().Be(2);
        // 1 string + 1 SQLName (delegates to string overload in BaseDapper)
        spy.ApplyCallCount.Should().Be(3);
        spy.ApplyAsyncCallCount.Should().Be(0);

        await sut.QueryMultipleAsync(cmd, r => { r.Read<Row>(); readerHits++; });
        await sut.QueryMultipleAsync("SELECT 1 AS Id", r => { r.Read<Row>(); readerHits++; });
        await sut.QueryMultipleAsync(sqlName, r => { r.Read<Row>(); readerHits++; });
        readerHits.Should().Be(5);

        (await sut.QueryMultipleAsync<Row, Row>(cmd)).Result1.Should().ContainSingle();
        (await sut.QueryMultipleAsync<Row, Row>("SELECT 1", null!)).Result2.Should().ContainSingle();
        (await sut.QueryMultipleAsync<Row, Row>(sqlName)).Result2.Should().ContainSingle();

        (await sut.QueryMultipleAsync<Row, Row, Row>(cmd)).Result3.Should().ContainSingle();
        (await sut.QueryMultipleAsync<Row, Row, Row>("SELECT 1")).Result3.Should().ContainSingle();
        (await sut.QueryMultipleAsync<Row, Row, Row>(sqlName)).Result3.Should().ContainSingle();

        (await sut.QueryMultipleAsync<Row, Row, Row, Row>(cmd)).Result4.Should().ContainSingle();
        (await sut.QueryMultipleAsync<Row, Row, Row, Row>("SELECT 1")).Result4.Should().ContainSingle();
        (await sut.QueryMultipleAsync<Row, Row, Row, Row>(sqlName)).Result4.Should().ContainSingle();

        (await sut.QueryMultipleAsync<Row, Row, Row, Row, Row>(cmd)).Result5.Should().ContainSingle();
        (await sut.QueryMultipleAsync<Row, Row, Row, Row, Row>("SELECT 1")).Result5.Should().ContainSingle();
        (await sut.QueryMultipleAsync<Row, Row, Row, Row, Row>(sqlName)).Result5.Should().ContainSingle();

        spy.ApplyCallCount.Should().Be(3);
        spy.ApplyAsyncCallCount.Should().BeGreaterThanOrEqualTo(15);
    }

    [Fact]
    public async Task QueryPage_And_QueryPlainPage_AllSyncAndAsyncOverloads_InvokeCorrectGuard()
    {
        var (sut, spy) = CreateSut();
        SQLName sqlName = new("test.page");

        // QueryPage (sync)
        sut.QueryPage<Row>(sqlName, 1, 10).Result.Should().ContainSingle();
        sut.QueryPage(sqlName, 1, 10).Result.Should().ContainSingle();
        sut.QueryPage<Row>("SELECT 1", "SELECT 1 AS Id", 1, 10).Result.Should().ContainSingle();
        sut.QueryPage("SELECT 1", "SELECT 1 AS Id", 1, 10).Result.Should().ContainSingle();

        // QueryPlainPage (sync)
        sut.QueryPlainPage<Row>("SELECT 1 AS Id", 1, 10).Should().ContainSingle();
        sut.QueryPlainPage<Row>(sqlName, 1, 10).Should().ContainSingle();
        sut.QueryPlainPage("SELECT 1 AS Id", 1, 10).Should().ContainSingle();
        sut.QueryPlainPage(sqlName, 1, 10).Should().ContainSingle();

        spy.ApplyCallCount.Should().BeGreaterThanOrEqualTo(8);
        int asyncBefore = spy.ApplyAsyncCallCount;
        asyncBefore.Should().Be(0);

        // QueryPageAsync
        (await sut.QueryPageAsync<Row>(sqlName, 1, 10)).Result.Should().ContainSingle();
        (await sut.QueryPageAsync(sqlName, 1, 10)).Result.Should().ContainSingle();
        (await sut.QueryPageAsync<Row>("SELECT 1", "SELECT 1 AS Id", 1, 10)).Result.Should().ContainSingle();
        (await sut.QueryPageAsync("SELECT 1", "SELECT 1 AS Id", 1, 10)).Result.Should().ContainSingle();

        // QueryPlainPageAsync
        (await sut.QueryPlainPageAsync<Row>("SELECT 1 AS Id", 1, 10)).Should().ContainSingle();
        (await sut.QueryPlainPageAsync<Row>(sqlName, 1, 10)).Should().ContainSingle();
        (await sut.QueryPlainPageAsync("SELECT 1 AS Id", 1, 10)).Should().ContainSingle();
        (await sut.QueryPlainPageAsync(sqlName, 1, 10)).Should().ContainSingle();

        spy.ApplyAsyncCallCount.Should().BeGreaterThanOrEqualTo(8);
    }
}
