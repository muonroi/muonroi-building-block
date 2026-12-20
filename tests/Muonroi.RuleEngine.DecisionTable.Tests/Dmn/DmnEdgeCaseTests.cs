using System.Text;
using FluentAssertions;
using Muonroi.Core.Abstractions.Exceptions;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests.Dmn;

public sealed class DmnEdgeCaseTests
{
    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Simulated stream failure.");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void DmnHitPolicyMapper_CoversUnknownEnumAndNullStrings()
    {
        (string policy, string? agg) = DmnHitPolicyMapper.ToDmnString((HitPolicy)999);
        policy.Should().Be("UNIQUE");
        agg.Should().BeNull();

        DmnHitPolicyMapper.FromDmnString(null!, null).Should().Be(HitPolicy.Unique);
        DmnHitPolicyMapper.FromDmnString("COLLECT", "UNKNOWN").Should().Be(HitPolicy.Collect);
        DmnHitPolicyMapper.FromDmnString("UNKNOWN", null).Should().Be(HitPolicy.Unique);
    }

    [Fact]
    public void DmnImporter_CoversStreamErrorsExtraEntriesAndMissingOptionalAttributes()
    {
        Assert.Throws<MArgumentException>(() => DmnImporter.ImportFromDmnXml((Stream)null!));

        // Malformed XML via stream
        using MemoryStream badXml = new(Encoding.UTF8.GetBytes("<not-closed"));
        DmnImportResult xmlErr = DmnImporter.ImportFromDmnXml(badXml);
        xmlErr.IsSuccess.Should().BeFalse();
        xmlErr.Errors.Should().Contain(e => e.Contains("Failed to parse XML stream"));

        // Non-XmlException via stream
        using ThrowingStream throwingStream = new();
        DmnImportResult ioErr = DmnImporter.ImportFromDmnXml(throwingStream);
        ioErr.IsSuccess.Should().BeFalse();
        ioErr.Errors.Should().Contain(e => e.Contains("Unexpected error during import"));

        // Custom/unknown namespace, missing optional id/name/label/typeRef/hitPolicy/text, extra entries > columns
        string minimalXml = """
            <definitions xmlns="http://custom.example/dmn">
              <decision>
                <decisionTable>
                  <input><inputExpression /></input>
                  <output />
                  <rule>
                    <description></description>
                    <inputEntry />
                    <inputEntry><text>extra-in</text></inputEntry>
                    <outputEntry />
                    <outputEntry><text>extra-out</text></outputEntry>
                  </rule>
                </decisionTable>
              </decision>
            </definitions>
            """;

        DmnImportResult minimal = DmnImporter.ImportFromDmnXml(minimalXml);
        minimal.IsSuccess.Should().BeTrue();
        minimal.Table!.HitPolicy.Should().Be(HitPolicy.Unique);
        minimal.Table.InputColumns[0].DataType.Should().Be("string");
        minimal.Table.OutputColumns[0].DataType.Should().Be("string");
        minimal.Table.Rows[0].Description.Should().BeNull();
        minimal.Table.Rows[0].InputCells.Should().HaveCount(2);
        minimal.Table.Rows[0].InputCells[1].ColumnId.Should().BeEmpty();
        minimal.Table.Rows[0].OutputCells.Should().HaveCount(2);
        minimal.Table.Rows[0].OutputCells[1].ColumnId.Should().BeEmpty();
    }

    [Fact]
    public void DmnExporter_HandlesNullOptionalProperties()
    {
        DecisionTableModel table = new()
        {
            Id = "dmn-nulls",
            Name = null!,
            HitPolicy = HitPolicy.CollectSum,
            InputColumns = [new DecisionTableColumn { Id = "i1", Name = null!, Label = null!, DataType = null! }],
            OutputColumns = [new DecisionTableColumn { Id = "o1", Name = null!, Label = null!, DataType = null! }],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r1",
                    Order = 1,
                    Description = "with desc",
                    InputCells = [new DecisionTableCell { Expression = null! }],
                    OutputCells = [new DecisionTableCell { Expression = null! }]
                }
            ]
        };

        string xml = DmnExporter.ExportToDmnXml(table);
        xml.Should().Contain("aggregation=\"SUM\"");
        xml.Should().Contain("with desc");
    }
}
