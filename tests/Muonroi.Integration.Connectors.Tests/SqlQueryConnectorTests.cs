using System.Collections;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Integration.Connectors.Database;

namespace Muonroi.Integration.Connectors.Tests;

public class SqlQueryConnectorTests
{
    private static ConnectorContext CreateContext(string configJson)
    {
        return new ConnectorContext
        {
            Config = JsonDocument.Parse(configJson),
            InputFacts = new FactBag(),
            Credentials = new Dictionary<string, string>(),
            TenantId = "t1",
            CorrelationId = "c1"
        };
    }

    private static IServiceProvider ProviderWith(IDbConnection? connection)
    {
        ServiceCollection services = new();
        if (connection is not null)
        {
            services.AddSingleton(connection);
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public void Metadata_And_ConfigSchema_ArePopulated()
    {
        SqlQueryConnector connector = new(ProviderWith(null));

        ConnectorMetadata meta = connector.Metadata;
        meta.Type.Should().Be("sql");
        meta.DisplayName.Should().Be("SQL Database Query");
        meta.Category.Should().Be("Database");
        meta.IconSvg.Should().NotBeNullOrWhiteSpace();
        meta.Description.Should().NotBeNullOrWhiteSpace();
        meta.RequiresCredentials.Should().BeTrue();

        JsonElement schema = connector.GetConfigSchema();
        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("properties").TryGetProperty("query", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("parameters", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("readOnly", out _).Should().BeTrue();
    }

    [Theory]
    [InlineData("INSERT INTO users VALUES (1)")]
    [InlineData("  update users set a = 1")]
    [InlineData("DELETE FROM users")]
    [InlineData("DROP TABLE users")]
    [InlineData("ALTER TABLE users ADD c INT")]
    [InlineData("CREATE TABLE t (id INT)")]
    public async Task ExecuteAsync_BlockedWriteOperations_FailInReadOnlyMode(string query)
    {
        SqlQueryConnector connector = new(ProviderWith(new FakeDbConnection()));

        // Default readOnly (omitted -> true)
        ConnectorResult rDefault = await connector.ExecuteAsync(
            CreateContext($$"""{"query":"{{query}}"}"""),
            CancellationToken.None);
        rDefault.Success.Should().BeFalse();
        rDefault.ErrorMessage.Should().Contain("Write operations are blocked");

        // Explicit readOnly: true
        ConnectorResult rExplicit = await connector.ExecuteAsync(
            CreateContext($$"""{"query":"{{query}}","readOnly":true}"""),
            CancellationToken.None);
        rExplicit.Success.Should().BeFalse();
        rExplicit.ErrorMessage.Should().Contain("Write operations are blocked");
    }

    [Fact]
    public async Task ExecuteAsync_WriteOperationAllowed_WhenReadOnlyIsFalse()
    {
        FakeDbConnection conn = new(initialState: ConnectionState.Open);
        SqlQueryConnector connector = new(ProviderWith(conn));

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"query":"INSERT INTO items VALUES (@id)","readOnly":false,"parameters":{"id":42}}"""),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        conn.OpenCallCount.Should().Be(0);
        conn.LastCommand!.CommandText.Should().Be("INSERT INTO items VALUES (@id)");
        conn.LastCommand.CommandType.Should().Be(CommandType.Text);
        result.OutputFacts["sqlRowCount"].Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAsync_WhenNoConnectionRegistered_ReturnsFail()
    {
        SqlQueryConnector connector = new(ProviderWith(null));

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"query":"SELECT 1"}"""),
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Be("No IDbConnection registered in DI.");
    }

    [Fact]
    public async Task ExecuteAsync_OpensClosedConnection_BindsAllParameterTypes_AndReadsRowsWithDbNull()
    {
        FakeDbConnection conn = new(
            initialState: ConnectionState.Closed,
            columns: ["id", "name", "note"],
            rows:
            [
                [1, "Alice", DBNull.Value],
                [2, "Bob", "VIP"]
            ]);
        SqlQueryConnector connector = new(ProviderWith(conn));

        string configJson = """
            {
              "query": "SELECT id, name, note FROM users WHERE name = @s AND score = @n AND active = @t AND archived = @f AND extra = @nil AND arr = @arr",
              "parameters": {
                "s": "Alice",
                "n": 12.5,
                "t": true,
                "f": false,
                "nil": null,
                "arr": [1, 2]
              }
            }
            """;

        ConnectorResult result = await connector.ExecuteAsync(CreateContext(configJson), CancellationToken.None);

        result.Success.Should().BeTrue();
        conn.OpenCallCount.Should().Be(1);
        conn.State.Should().Be(ConnectionState.Open);

        List<FakeDbParameter> bound = conn.LastCommand!.BoundParameters;
        bound.Should().HaveCount(6);
        bound.Single(p => p.ParameterName == "s").Value.Should().Be("Alice");
        bound.Single(p => p.ParameterName == "n").Value.Should().Be(12.5d);
        bound.Single(p => p.ParameterName == "t").Value.Should().Be(true);
        bound.Single(p => p.ParameterName == "f").Value.Should().Be(false);
        bound.Single(p => p.ParameterName == "nil").Value.Should().Be(DBNull.Value);
        bound.Single(p => p.ParameterName == "arr").Value.Should().Be(DBNull.Value);

        result.OutputFacts["sqlRowCount"].Should().Be(2);
        List<Dictionary<string, object?>> rows = (List<Dictionary<string, object?>>)result.OutputFacts["sqlRows"]!;
        rows[0]["id"].Should().Be(1);
        rows[0]["name"].Should().Be("Alice");
        rows[0]["note"].Should().BeNull();
        rows[1]["note"].Should().Be("VIP");
    }

    [Fact]
    public async Task ExecuteAsync_WithoutParameters_ExecutesSuccessfully()
    {
        FakeDbConnection conn = new(initialState: ConnectionState.Open, columns: ["c"], rows: [[99]]);
        SqlQueryConnector connector = new(ProviderWith(conn));

        ConnectorResult result = await connector.ExecuteAsync(
            CreateContext("""{"query":"SELECT 99 AS c"}"""),
            CancellationToken.None);

        result.Success.Should().BeTrue();
        conn.LastCommand!.BoundParameters.Should().BeEmpty();
        result.OutputFacts["sqlRowCount"].Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_WhenQueryNullOrExecuteThrows_ReturnsFail()
    {
        FakeDbConnection throwingConn = new(throwOnExecute: new InvalidOperationException("syntax error"));
        SqlQueryConnector connector = new(ProviderWith(throwingConn));

        ConnectorResult nullQueryResult = await connector.ExecuteAsync(
            CreateContext("""{"query":null}"""),
            CancellationToken.None);
        nullQueryResult.Success.Should().BeFalse();
        nullQueryResult.ErrorMessage.Should().StartWith("SQL error:");

        ConnectorResult execErrorResult = await connector.ExecuteAsync(
            CreateContext("""{"query":"SELECT * FROM broken"}"""),
            CancellationToken.None);
        execErrorResult.Success.Should().BeFalse();
        execErrorResult.ErrorMessage.Should().Contain("SQL error: syntax error");
    }

    [Fact]
    public async Task TestConnectionAsync_CoversNullClosedOpenStaysClosedAndThrows()
    {
        SqlQueryConnector noConn = new(ProviderWith(null));
        (await noConn.TestConnectionAsync(CreateContext("{}"), CancellationToken.None)).Should().BeFalse();

        FakeDbConnection closedConn = new(initialState: ConnectionState.Closed);
        SqlQueryConnector closedConnector = new(ProviderWith(closedConn));
        (await closedConnector.TestConnectionAsync(CreateContext("{}"), CancellationToken.None)).Should().BeTrue();
        closedConn.OpenCallCount.Should().Be(1);

        FakeDbConnection alreadyOpen = new(initialState: ConnectionState.Open);
        SqlQueryConnector openConnector = new(ProviderWith(alreadyOpen));
        (await openConnector.TestConnectionAsync(CreateContext("{}"), CancellationToken.None)).Should().BeTrue();
        alreadyOpen.OpenCallCount.Should().Be(0);

        FakeDbConnection staysClosed = new(initialState: ConnectionState.Closed, keepClosedOnOpen: true);
        SqlQueryConnector staysClosedConnector = new(ProviderWith(staysClosed));
        (await staysClosedConnector.TestConnectionAsync(CreateContext("{}"), CancellationToken.None)).Should().BeFalse();

        FakeDbConnection throwsOnOpen = new(initialState: ConnectionState.Closed, throwOnOpen: new InvalidOperationException("cannot connect"));
        SqlQueryConnector throwingConnector = new(ProviderWith(throwsOnOpen));
        (await throwingConnector.TestConnectionAsync(CreateContext("{}"), CancellationToken.None)).Should().BeFalse();
    }

    // ---------------------------------------------------------------------------
    // Minimal in-memory ADO.NET fakes
    // ---------------------------------------------------------------------------

    private sealed class FakeDbConnection(
        ConnectionState initialState = ConnectionState.Closed,
        string[]? columns = null,
        object?[][]? rows = null,
        Exception? throwOnOpen = null,
        Exception? throwOnExecute = null,
        bool keepClosedOnOpen = false) : IDbConnection
    {
        private ConnectionState _state = initialState;

        public int OpenCallCount { get; private set; }
        public FakeDbCommand? LastCommand { get; private set; }

        [AllowNull]
        public string ConnectionString { get; set; } = string.Empty;
        public int ConnectionTimeout => 30;
        public string Database => "fake";
        public ConnectionState State => _state;

        public IDbTransaction BeginTransaction() => throw new NotSupportedException();
        public IDbTransaction BeginTransaction(IsolationLevel il) => throw new NotSupportedException();
        public void ChangeDatabase(string databaseName) { }
        public void Close() => _state = ConnectionState.Closed;

        public IDbCommand CreateCommand()
        {
            LastCommand = new FakeDbCommand(columns ?? [], rows ?? [], throwOnExecute);
            return LastCommand;
        }

        public void Open()
        {
            OpenCallCount++;
            if (throwOnOpen is not null)
            {
                throw throwOnOpen;
            }

            if (!keepClosedOnOpen)
            {
                _state = ConnectionState.Open;
            }
        }

        public void Dispose() { }
    }

    private sealed class FakeDbCommand(string[] columns, object?[][] rows, Exception? throwOnExecute) : IDbCommand
    {
        private readonly FakeParameterCollection _parameters = new();

        public List<FakeDbParameter> BoundParameters => _parameters.Items;
        [AllowNull]
        public string CommandText { get; set; } = string.Empty;
        public int CommandTimeout { get; set; }
        public CommandType CommandType { get; set; }
        public IDbConnection? Connection { get; set; }
        public IDataParameterCollection Parameters => _parameters;
        public IDbTransaction? Transaction { get; set; }
        public UpdateRowSource UpdatedRowSource { get; set; }

        public void Cancel() { }
        public IDbDataParameter CreateParameter() => new FakeDbParameter();
        public int ExecuteNonQuery() => 0;

        public IDataReader ExecuteReader()
        {
            if (throwOnExecute is not null)
            {
                throw throwOnExecute;
            }

            return new FakeDataReader(columns, rows);
        }

        public IDataReader ExecuteReader(CommandBehavior behavior) => ExecuteReader();
        public object? ExecuteScalar() => null;
        public void Prepare() { }
        public void Dispose() { }
    }

    private sealed class FakeParameterCollection : IDataParameterCollection
    {
        public List<FakeDbParameter> Items { get; } = [];
        public object this[string parameterName]
        {
            get => Items.First(p => p.ParameterName == parameterName);
            set { }
        }

        public object? this[int index]
        {
            get => Items[index];
            set => Items[index] = (FakeDbParameter)value!;
        }

        public bool IsFixedSize => false;
        public bool IsReadOnly => false;
        public int Count => Items.Count;
        public bool IsSynchronized => false;
        public object SyncRoot => this;

        public int Add(object? value)
        {
            Items.Add((FakeDbParameter)value!);
            return Items.Count - 1;
        }

        public void Clear() => Items.Clear();
        public bool Contains(string parameterName) => Items.Any(p => p.ParameterName == parameterName);
        public bool Contains(object? value) => value is FakeDbParameter p && Items.Contains(p);
        public void CopyTo(Array array, int index) => ((ICollection)Items).CopyTo(array, index);
        public IEnumerator GetEnumerator() => Items.GetEnumerator();
        public int IndexOf(string parameterName) => Items.FindIndex(p => p.ParameterName == parameterName);
        public int IndexOf(object? value) => value is FakeDbParameter p ? Items.IndexOf(p) : -1;
        public void Insert(int index, object? value) => Items.Insert(index, (FakeDbParameter)value!);
        public void Remove(object? value) { if (value is FakeDbParameter p) Items.Remove(p); }
        public void RemoveAt(string parameterName) => Items.RemoveAll(p => p.ParameterName == parameterName);
        public void RemoveAt(int index) => Items.RemoveAt(index);
    }

    private sealed class FakeDbParameter : IDbDataParameter
    {
        public byte Precision { get; set; }
        public byte Scale { get; set; }
        public int Size { get; set; }
        public DbType DbType { get; set; }
        public ParameterDirection Direction { get; set; }
        public bool IsNullable => true;
        [AllowNull]
        public string ParameterName { get; set; } = string.Empty;
        [AllowNull]
        public string SourceColumn { get; set; } = string.Empty;
        public DataRowVersion SourceVersion { get; set; }
        public object? Value { get; set; }
    }

    private sealed class FakeDataReader(string[] columns, object?[][] rows) : IDataReader
    {
        private int _index = -1;

        public int FieldCount => columns.Length;
        public int Depth => 0;
        public bool IsClosed => false;
        public int RecordsAffected => rows.Length;

        public object this[int i] => GetValue(i);
        public object this[string name] => GetValue(GetOrdinal(name));

        public bool Read() => ++_index < rows.Length;
        public string GetName(int i) => columns[i];
        public bool IsDBNull(int i) => rows[_index][i] is null or DBNull;
        public object GetValue(int i) => rows[_index][i] ?? DBNull.Value;
        public int GetOrdinal(string name) => Array.IndexOf(columns, name);

        public void Close() { }
        public void Dispose() { }
        public DataTable? GetSchemaTable() => null;
        public bool NextResult() => false;
        public bool GetBoolean(int i) => (bool)GetValue(i);
        public byte GetByte(int i) => (byte)GetValue(i);
        public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) => 0;
        public char GetChar(int i) => (char)GetValue(i);
        public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) => 0;
        public IDataReader GetData(int i) => throw new NotSupportedException();
        public string GetDataTypeName(int i) => GetFieldType(i).Name;
        public DateTime GetDateTime(int i) => (DateTime)GetValue(i);
        public decimal GetDecimal(int i) => (decimal)GetValue(i);
        public double GetDouble(int i) => (double)GetValue(i);
        public Type GetFieldType(int i) => typeof(object);
        public float GetFloat(int i) => (float)GetValue(i);
        public Guid GetGuid(int i) => (Guid)GetValue(i);
        public short GetInt16(int i) => (short)GetValue(i);
        public int GetInt32(int i) => (int)GetValue(i);
        public long GetInt64(int i) => (long)GetValue(i);
        public string GetString(int i) => (string)GetValue(i);
        public int GetValues(object[] values) => 0;
    }
}
