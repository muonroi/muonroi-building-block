using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions.Models;
using Muonroi.RuleEngine.DecisionTable.Import;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

public sealed class ConvertersAndSerializersTests
{
    private sealed class SampleContext
    {
        public int Score { get; set; }
        public string? Region { get; set; }
    }

    [Fact]
    public void DecisionTableToJsonConverter_CoversAllExpressionFormatsAndFallbacks()
    {
        DecisionTableModel table = new()
        {
            Id = "t-json",
            Name = "", // triggers DefaultWorkflowNamePrefix fallback
            TenantId = "tenant-a",
            HitPolicy = HitPolicy.First,
            InputColumns =
            [
                new DecisionTableColumn { Name = "Score", DataType = "number" },
                new DecisionTableColumn { Name = "Region", DataType = "string" }
            ],
            OutputColumns =
            [
                new DecisionTableColumn { Name = "Flag", DataType = "boolean" },
                new DecisionTableColumn { Name = "Count", DataType = "number" },
                new DecisionTableColumn { Name = "Rate", DataType = "number" },
                new DecisionTableColumn { Name = "Label", DataType = "string" }
            ],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r1",
                    Order = 1,
                    IsEnabled = true,
                    InputCells =
                    [
                        new DecisionTableCell { Expression = "between 10 and 20" },
                        new DecisionTableCell { Expression = "('US', 'EU')" },
                        new DecisionTableCell { Expression = "extra-cell-beyond-columns" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { Expression = "true" },
                        new DecisionTableCell { Expression = "42" },
                        new DecisionTableCell { Expression = "3.14" },
                        new DecisionTableCell { Expression = "'gold'" }
                    ]
                },
                new DecisionTableRow
                {
                    Id = "r2",
                    Order = 2,
                    IsEnabled = true,
                    InputCells =
                    [
                        new DecisionTableCell { Expression = "-" },
                        new DecisionTableCell { Expression = "APAC" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { Expression = "false" },
                        new DecisionTableCell { Expression = "0" },
                        new DecisionTableCell { Expression = "1.5" },
                        new DecisionTableCell { Expression = "silver" }
                    ]
                },
                new DecisionTableRow
                {
                    Id = "r3",
                    Order = 3,
                    IsEnabled = false,
                    InputCells = [new DecisionTableCell { Expression = "*" }, new DecisionTableCell { Expression = "any" }],
                    OutputCells = [new DecisionTableCell { Expression = "false" }]
                }
            ]
        };

        DecisionTableToJsonConverter converter = new();
        string json = converter.Convert(table);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement wf = doc.RootElement[0];
        wf.GetProperty("WorkflowName").GetString().Should().Be("DecisionTable_t-json");
        wf.GetProperty("Tenant").GetString().Should().Be("tenant-a");

        JsonElement rules = wf.GetProperty("Rules");
        rules.GetArrayLength().Should().Be(2);

        string expr1 = rules[0].GetProperty("Expression").GetString()!;
        expr1.Should().Contain("input1.value.Score >= 10 && input1.value.Score <= 20");
        expr1.Should().Contain("Contains(input1.value.Region.ToString())");
        expr1.Should().EndWith("true");

        string expr2 = rules[1].GetProperty("Expression").GetString()!;
        expr2.Should().Contain("true && input1.value.Region.ToString() == \"APAC\"");
    }

    [Fact]
    public async Task DecisionTableToRuleConverter_EvaluateAndExecute_WithAndWithoutProjector()
    {
        DecisionTableModel table = new()
        {
            Name = "ScoreRules",
            InputColumns = [new DecisionTableColumn { Name = "Score", DataType = "number" }],
            OutputColumns = [new DecisionTableColumn { Name = "Tier", DataType = "string" }],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r1",
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = ">= 80" }],
                    OutputCells = [new DecisionTableCell { Expression = "'Gold'" }]
                }
            ]
        };

        // Without projector (reflection path)
        IReadOnlyList<IRule<SampleContext>> rules = DecisionTableToRuleConverter.Convert<SampleContext>(table);
        IRule<SampleContext> rule = rules.Single();
        rule.Code.Should().Be("r1");
        rule.Order.Should().Be(1);
        rule.DependsOn.Should().BeEmpty();
        rule.HookPoint.Should().Be(HookPoint.BeforeRule);
        rule.Type.Should().Be(RuleType.Validation);
        rule.Name.Should().Be("ScoreRules_r1");
        rule.Dependencies.Should().BeEmpty();

        RuleResult failResult = await rule.EvaluateAsync(new SampleContext { Score = 50 }, new FactBag(), CancellationToken.None);
        failResult.IsSuccess.Should().BeFalse();

        await rule.ExecuteAsync(new SampleContext { Score = 90 }, CancellationToken.None);

        // With custom projector (mutable dictionary captures outputs)
        Dictionary<string, object?> projected = new() { ["Score"] = 95 };
        IReadOnlyList<IRule<SampleContext>> projectedRules = DecisionTableToRuleConverter.Convert<SampleContext>(
            table, _ => projected);
        RuleResult passResult = await projectedRules[0].EvaluateAsync(new SampleContext(), new FactBag(), CancellationToken.None);
        passResult.IsSuccess.Should().BeTrue();

        await projectedRules[0].ExecuteAsync(new SampleContext(), CancellationToken.None);
        projected["Tier"].Should().Be("Gold");
    }

    [Fact]
    public void DecisionTableXmlSerializer_SerializesDmnStructure()
    {
        DecisionTableModel table = new()
        {
            Id = "xml-1",
            Name = "LegacyXml",
            Description = "Desc",
            HitPolicy = HitPolicy.First,
            InputColumns = [new DecisionTableColumn { Id = "ic1", Name = "Age", Label = "Age" }],
            OutputColumns = [new DecisionTableColumn { Id = "oc1", Name = "Res", Label = "Result" }],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "row-1",
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = ">= 18" }],
                    OutputCells = [new DecisionTableCell { Expression = "OK" }]
                }
            ]
        };

        string xml = DecisionTableXmlSerializer.SerializeToDmnXml(table);
        XDocument doc = XDocument.Parse(xml);
        doc.Root.Should().NotBeNull();
        doc.Root!.Attribute("id")!.Value.Should().Be("def_xml-1");
        xml.Should().Contain("LegacyXml");
        xml.Should().Contain("FIRST");
        xml.Should().Contain("&gt;= 18");
        doc.Descendants().Should().Contain(e => e.Name.LocalName == "text" && e.Value == ">= 18");
    }

    [Fact]
    public void DecisionTableImporterAndExporter_RoundTripAndOverlapDetection()
    {
        string csv = """
            HitPolicy,Unique
            Score,Grade,Note
            [0..50],F,Fail
            [40..80],C,OverlapWithFirst
            >= 80,A,OverlapAtBoundary
            > 100,S,Above
            <= 0,Z,OverlapAtZero
            < -10,N,NoOverlapWithZero
            50,Mid,PointOverlap
            VIP,Special,NonNumeric
            """;

        RawDecisionTable imported = DecisionTableImporter.ImportCsv(csv);
        imported.HitPolicy.Should().Be(RawHitPolicy.Unique);
        imported.InputHeaders.Should().Equal("Score");
        imported.OutputHeaders.Should().Equal("Grade", "Note");
        imported.Rules.Should().HaveCount(8);
        imported.Warnings.Should().NotBeEmpty();

        string exported = DecisionTableExporter.ExportCsv(imported);
        exported.Should().Contain("HitPolicy,Unique");
        exported.Should().Contain("Score,Grade,Note");
        exported.Should().Contain("[0..50],F,Fail");

        // Non-overlapping intervals cover all boundary branches of IntervalsOverlap
        string cleanCsv = """
            HitPolicy,First
            Score,Grade
            < 10,Low
            10,Exact
            > 10,High
            """;
        RawDecisionTable clean = DecisionTableImporter.ImportCsv(cleanCsv);
        clean.Warnings.Should().BeEmpty();

        // Validation error branches
        Assert.ThrowsAny<Exception>(() => DecisionTableImporter.ImportCsv(""));
        Assert.ThrowsAny<Exception>(() => DecisionTableImporter.ImportCsv("HitPolicy,First\nA,B"));
        Assert.ThrowsAny<Exception>(() => DecisionTableImporter.ImportCsv("BadHeader,First\nA,B\n1,2"));
        Assert.ThrowsAny<Exception>(() => DecisionTableImporter.ImportCsv("HitPolicy,UnknownPolicy\nA,B\n1,2"));
        Assert.ThrowsAny<Exception>(() => DecisionTableImporter.ImportCsv("HitPolicy,First\nOnlyOneHeader\n1"));
        Assert.ThrowsAny<Exception>(() => DecisionTableImporter.ImportCsv("HitPolicy,First\nA,B\n1,2,3"));
    }

    [Fact]
    public void ExcelToDecisionTableConverter_ConvertsStreamAndFileAndRejectsInvalidSheets()
    {
        // Valid workbook with empty header column, blank data row, and valid rows
        using MemoryStream validStream = BuildXlsxStream(
        [
            ["in:Age", "", "out:Approved"],
            [">= 18", "", "true"],
            ["", "", ""],
            ["< 18", "", "false"]
        ]);

        // Note: empty header column is skipped in headers, so use clean contiguous headers for data test
        using MemoryStream contiguousStream = BuildXlsxStream(
        [
            ["in:Age", "in:Country", "out:Approved", "out:Tier"],
            [">= 18", "VN", "true", "Gold"],
            ["", "", "", ""],
            ["< 18", "US", "false", "None"]
        ]);

        DecisionTableModel fromStream = ExcelToDecisionTableConverter.Convert(contiguousStream, "Eligibility", "t1");
        fromStream.Name.Should().Be("Eligibility");
        fromStream.TenantId.Should().Be("t1");
        fromStream.InputColumns.Select(c => c.Name).Should().Equal("Age", "Country");
        fromStream.OutputColumns.Select(c => c.Name).Should().Equal("Approved", "Tier");
        fromStream.Rows.Should().HaveCount(2);
        fromStream.Rows[0].InputCells[0].Expression.Should().Be(">= 18");
        fromStream.Rows[1].OutputCells[1].Expression.Should().Be("None");

        // File path overload
        string tempPath = Path.Combine(Path.GetTempPath(), $"dt-test-{Guid.NewGuid():N}.xlsx");
        try
        {
            File.WriteAllBytes(tempPath, validStream.ToArray());
            ExcelToDecisionTableConverter instance = new();
            DecisionTableModel fromFile = instance.Convert(tempPath, "t2");
            fromFile.TenantId.Should().Be("t2");
            fromFile.InputColumns.Should().ContainSingle(c => c.Name == "Age");
            fromFile.OutputColumns.Should().ContainSingle(c => c.Name == "Approved");
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        // Invalid header format
        using MemoryStream invalidHeaderStream = BuildXlsxStream(
        [
            ["BadColumn", "out:Approved"],
            ["1", "true"]
        ]);
        Assert.ThrowsAny<Exception>(() => ExcelToDecisionTableConverter.Convert(invalidHeaderStream, "Bad"));

        // Empty worksheet
        using MemoryStream emptyStream = BuildXlsxStream([]);
        Assert.ThrowsAny<Exception>(() => ExcelToDecisionTableConverter.Convert(emptyStream, "Empty"));
    }

    private static MemoryStream BuildXlsxStream(string[][] rows)
    {
        MemoryStream ms = new();
        using (ZipArchive zip = new(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddZipEntry(zip, "[Content_Types].xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """);

            AddZipEntry(zip, "_rels/.rels",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);

            AddZipEntry(zip, "xl/workbook.xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);

            AddZipEntry(zip, "xl/_rels/workbook.xml.rels",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                </Relationships>
                """);

            StringBuilder sb = new();
            sb.Append("""<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>""");
            for (int r = 0; r < rows.Length; r++)
            {
                sb.Append($"<row r=\"{r + 1}\">");
                for (int c = 0; c < rows[r].Length; c++)
                {
                    char colLetter = (char)('A' + c);
                    string escaped = System.Security.SecurityElement.Escape(rows[r][c]) ?? string.Empty;
                    sb.Append($"<c r=\"{colLetter}{r + 1}\" t=\"inlineStr\"><is><t>{escaped}</t></is></c>");
                }

                sb.Append("</row>");
            }

            sb.Append("</sheetData></worksheet>");
            AddZipEntry(zip, "xl/worksheets/sheet1.xml", sb.ToString());
        }

        ms.Position = 0;
        return ms;
    }

    private static void AddZipEntry(ZipArchive zip, string path, string content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(path);
        using StreamWriter writer = new(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
