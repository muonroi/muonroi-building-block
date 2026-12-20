using Google.Protobuf.WellKnownTypes;

namespace Muonroi.Data.Dapper.Tests;

[Collection("DapperSqlMapper")]
public sealed class MProtobufTimestampHandlerTests
{
    [Fact]
    public void Parse_DateTime_ReturnsUtcProtobufTimestamp()
    {
        MProtobufTimestampHandler handler = new();
        DateTime dt = new(2026, 5, 10, 12, 30, 45, DateTimeKind.Unspecified);

        Timestamp result = handler.Parse(dt);

        result.ToDateTime().Should().Be(new DateTime(2026, 5, 10, 12, 30, 45, DateTimeKind.Utc));
    }

    [Fact]
    public void SetValue_AssignsTimestampToParameterValue()
    {
        MProtobufTimestampHandler handler = new();
        IDbDataParameter param = Substitute.For<IDbDataParameter>();
        Timestamp ts = Timestamp.FromDateTime(new DateTime(2026, 5, 10, 0, 0, 0, DateTimeKind.Utc));

        handler.SetValue(param, ts);

        param.Value.Should().BeSameAs(ts);
    }

    [Fact]
    public void SetValue_WithNullTimestamp_AssignsNullToParameterValue()
    {
        MProtobufTimestampHandler handler = new();
        IDbDataParameter param = Substitute.For<IDbDataParameter>();

        handler.SetValue(param, null);

        param.Value.Should().BeNull();
    }

    [Fact]
    public void RegisterDapperHandlers_RegistersHandlersAndCleansUp()
    {
        try
        {
            Action act = () => MSqlMapperTypeExtensions.RegisterDapperHandlers();
            act.Should().NotThrow();

            SqlMapper.HasTypeHandler(typeof(Timestamp)).Should().BeTrue();
            SqlMapper.HasTypeHandler(typeof(string)).Should().BeTrue();
        }
        finally
        {
            // Restore default Dapper type handlers so MTrimStringHandler (whose SetValue throws)
            // does not interfere with any subsequent Dapper queries in this test process.
            SqlMapper.ResetTypeHandlers();
        }
    }
}
