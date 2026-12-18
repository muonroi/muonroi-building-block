using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;
using Muonroi.RuleEngine.DecisionTable.Models;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Web.Tests;

internal static class DecisionTableTestFixtures
{
    public static DecisionTableModel CreateValidTable(
        string id = "dt-1",
        string name = "PricingTable",
        HitPolicy hitPolicy = HitPolicy.First)
    {
        DecisionTableColumn inCol = new()
        {
            Id = "in-1",
            Name = "Age",
            Label = "Age",
            DataType = "number"
        };
        DecisionTableColumn outCol = new()
        {
            Id = "out-1",
            Name = "Discount",
            Label = "Discount",
            DataType = "number"
        };

        return new DecisionTableModel
        {
            Id = id,
            Name = name,
            Description = "Sample pricing table",
            HitPolicy = hitPolicy,
            Version = 1,
            TenantId = "tenant-1",
            InputColumns = [inCol],
            OutputColumns = [outCol],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "row-2",
                    Order = 2,
                    IsEnabled = true,
                    InputCells = [new DecisionTableCell { ColumnId = inCol.Id, Expression = ">= 60" }],
                    OutputCells = [new DecisionTableCell { ColumnId = outCol.Id, Expression = "20" }]
                },
                new DecisionTableRow
                {
                    Id = "row-1",
                    Order = 1,
                    IsEnabled = true,
                    InputCells = [new DecisionTableCell { ColumnId = inCol.Id, Expression = "< 60" }],
                    OutputCells = [new DecisionTableCell { ColumnId = outCol.Id, Expression = "5" }]
                }
            ]
        };
    }

    public static DecisionTableModel CreateInvalidTable() => new()
    {
        Id = "invalid-1",
        Name = string.Empty,
        InputColumns = [],
        OutputColumns = []
    };

    public static DecisionTableModel CreateCsvEscapingTable(bool includeNullCell = false)
    {
        DecisionTableColumn inCol1 = new() { Id = "in-1", Name = "Comma,Header", Label = "Comma", DataType = "string" };
        DecisionTableColumn inCol2 = new() { Id = "in-2", Name = "Quote\"Header", Label = "Quote", DataType = "string" };
        DecisionTableColumn outCol1 = new() { Id = "out-1", Name = "Newline\nHeader", Label = "NL", DataType = "string" };
        DecisionTableColumn outCol2 = new() { Id = "out-2", Name = "Cr\rHeader", Label = "CR", DataType = "string" };

        return new DecisionTableModel
        {
            Id = "csv-1",
            Name = "CsvEscape",
            InputColumns = [inCol1, inCol2],
            OutputColumns = [outCol1, outCol2],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r2",
                    Order = 2,
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = inCol1.Id, Expression = "a,b" },
                        new DecisionTableCell { ColumnId = inCol2.Id, Expression = "say \"hi\"" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = outCol1.Id, Expression = "line1\nline2" },
                        new DecisionTableCell { ColumnId = outCol2.Id, Expression = "cr1\rcr2" }
                    ]
                },
                new DecisionTableRow
                {
                    Id = "r1",
                    Order = 1,
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = inCol1.Id, Expression = "plain" },
                        new DecisionTableCell { ColumnId = inCol2.Id, Expression = includeNullCell ? null! : "normal" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = outCol1.Id, Expression = "ok" },
                        new DecisionTableCell { ColumnId = outCol2.Id, Expression = "done" }
                    ]
                }
            ]
        };
    }

    public static IFormFile CreateFormFile(byte[] content, string fileName, string contentType = "application/octet-stream")
    {
        MemoryStream stream = new(content);
        return new FormFile(stream, 0, content.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
    }

    public static byte[] CreateMinimalXlsxBytes()
    {
        using MemoryStream ms = new();
        using (ZipArchive archive = new(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "[Content_Types].xml",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """);

            AddEntry(archive, "_rels/.rels",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);

            AddEntry(archive, "xl/workbook.xml",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets>
                    <sheet name="Sheet1" sheetId="1" r:id="rId1"/>
                  </sheets>
                </workbook>
                """);

            AddEntry(archive, "xl/_rels/workbook.xml.rels",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                </Relationships>
                """);

            AddEntry(archive, "xl/worksheets/sheet1.xml",
                """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <sheetData>
                    <row r="1">
                      <c r="A1" t="inlineStr"><is><t>in:Tier</t></is></c>
                      <c r="B1" t="inlineStr"><is><t>out:Rate</t></is></c>
                    </row>
                    <row r="2">
                      <c r="A2" t="inlineStr"><is><t>"Gold"</t></is></c>
                      <c r="B2" t="inlineStr"><is><t>15</t></is></c>
                    </row>
                  </sheetData>
                </worksheet>
                """);
        }

        return ms.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string entryName, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName);
        using Stream entryStream = entry.Open();
        using StreamWriter writer = new(entryStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content.Trim());
    }
}
