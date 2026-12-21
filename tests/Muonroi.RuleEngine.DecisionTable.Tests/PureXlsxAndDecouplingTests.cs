using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Mediator.Mediator.Interfaces;
using NSubstitute;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

public sealed class PureXlsxAndDecouplingTests
{
    [Fact]
    public void Assembly_HasZeroReferencesToExcelDataReaderAndEfDbProviders()
    {
        Assembly assembly = typeof(MDecisionTable).Assembly;
        string[] referencedNames = [.. assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty)];

        string[] forbiddenTokens = ["ExcelDataReader", "Npgsql", "SqlServer", "MySql", "Sqlite", "Pomelo"];
        foreach (string token in forbiddenTokens)
        {
            referencedNames.Should().NotContain(
                name => name.Contains(token, StringComparison.OrdinalIgnoreCase),
                because: $"Muonroi.RuleEngine.DecisionTable must not reference '{token}'");
        }
    }

    [Fact]
    public void PureXlsx_EndToEnd_SharedStringsInlineStrNumbersBooleansAndSparseCells_ConvertsAndEvaluates()
    {
        using MemoryStream xlsxStream = BuildRichWorkbookStream();

        DecisionTableModel table = ExcelToDecisionTableConverter.Convert(xlsxStream, "Eligibility", "tenant-x");

        table.Name.Should().Be("Eligibility");
        table.TenantId.Should().Be("tenant-x");
        table.InputColumns.Select(c => c.Name).Should().Equal("Age", "Country", "Score");
        table.OutputColumns.Select(c => c.Name).Should().Equal("Approved", "Tier", "Bonus");
        table.Rows.Should().HaveCount(2);

        // Row 1: inlineStr, rich-text shared string, numeric, boolean, formula string, numeric
        table.Rows[0].InputCells.Select(c => c.Expression).Should().Equal(">= 21", "VN", "80");
        table.Rows[0].OutputCells.Select(c => c.Expression).Should().Equal("true", "Gold", "100");

        // Row 2: sparse cells (B3 & C3 omitted -> empty wildcard cells, D3/E3/F3 aligned accurately)
        table.Rows[1].InputCells.Select(c => c.Expression).Should().Equal("< 21", "", "");
        table.Rows[1].OutputCells.Select(c => c.Expression).Should().Equal("false", "Standard", "0");

        // Evaluate row 1 via zero-DI MDecisionTable facade
        DecisionTableExecutionResult matchGold = MDecisionTable.Evaluate(
            table,
            new Dictionary<string, object?>
            {
                ["Age"] = 25,
                ["Country"] = "VN",
                ["Score"] = 80
            });

        matchGold.Matched.Should().BeTrue();
        matchGold.Outputs.Should().HaveCount(1);
        matchGold.Outputs[0].Outputs["Approved"].Should().Be(true);
        matchGold.Outputs[0].Outputs["Tier"].Should().Be("Gold");
        Convert.ToDecimal(matchGold.Outputs[0].Outputs["Bonus"], CultureInfo.InvariantCulture).Should().Be(100m);

        // Evaluate row 2 (sparse wildcard Country & Score match any value when Age < 21)
        DecisionTableExecutionResult matchStandard = MDecisionTable.Evaluate(
            table,
            new Dictionary<string, object?>
            {
                ["Age"] = 16,
                ["Country"] = "JP",
                ["Score"] = 10
            });

        matchStandard.Matched.Should().BeTrue();
        matchStandard.Outputs.Should().HaveCount(1);
        matchStandard.Outputs[0].Outputs["Approved"].Should().Be(false);
        matchStandard.Outputs[0].Outputs["Tier"].Should().Be("Standard");
        Convert.ToDecimal(matchStandard.Outputs[0].Outputs["Bonus"], CultureInfo.InvariantCulture).Should().Be(0m);
    }

    [Fact]
    public void MDecisionTable_FromXlsxAndFromJson_WorkWithoutDiOrDatabase()
    {
        using MemoryStream xlsxStream = BuildRichWorkbookStream();
        DecisionTableModel fromXlsx = MDecisionTable.FromXlsx(xlsxStream, "ZeroDiTable");

        string json = MDecisionTable.ToJson(fromXlsx);
        DecisionTableModel fromJson = MDecisionTable.FromJson(json);

        fromJson.Name.Should().Be("ZeroDiTable");
        fromJson.Rows.Should().HaveCount(2);

        IDictionary<string, object?> inputs = new Dictionary<string, object?>
        {
            ["Age"] = 30,
            ["Country"] = "VN",
            ["Score"] = 80
        };

        DecisionTableExecutionResult result = MDecisionTable.Evaluate(fromJson, inputs);
        result.Matched.Should().BeTrue();
        result.Outputs[0].Outputs["Tier"].Should().Be("Gold");
    }

    [Fact]
    public void PureXlsx_WithoutWorkbookRels_FallsBackToSheet1AndDecodesMultiLetterColumns()
    {
        using MemoryStream ms = new();
        using (ZipArchive zip = new(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            // Deliberately omit xl/workbook.xml and xl/_rels/workbook.xml.rels to verify sheet1.xml fallback
            // and place cells in A, B, AA (column index 26) to verify multi-letter column decoding & rectangular padding.
            AddZipEntry(zip, "xl/worksheets/sheet1.xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <sheetData>
                    <row r="1">
                      <c r="A1" t="inlineStr"><is><t>in:Age</t></is></c>
                      <c r="B1" t="inlineStr"><is><t>out:Label</t></is></c>
                    </row>
                    <row r="2">
                      <c r="A2" t="inlineStr"><is><t>&gt;= 18</t></is></c>
                      <c r="B2" t="inlineStr"><is><t>Adult</t></is></c>
                      <c r="AA2" t="inlineStr"><is><t>ExtraWide</t></is></c>
                    </row>
                  </sheetData>
                </worksheet>
                """);
        }

        ms.Position = 0;

        DecisionTableModel table = MDecisionTable.FromXlsx(ms, "FallbackSheet");
        table.InputColumns.Select(c => c.Name).Should().Equal("Age");
        table.OutputColumns.Select(c => c.Name).Should().Equal("Label");
        table.Rows.Should().HaveCount(1);

        DecisionTableExecutionResult result = MDecisionTable.Evaluate(
            table,
            new Dictionary<string, object?> { ["Age"] = 22 });

        result.Matched.Should().BeTrue();
        result.Outputs[0].Outputs["Label"].Should().Be("Adult");
    }

    [Fact]
    public void AddDecisionTableEngine_WithConfigureDbContext_UsesProvidedCallback()
    {
        bool callbackInvoked = false;
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IMediator>());
        services.AddDecisionTableEngine(opt =>
        {
            opt.AutoMigrateDatabase = false;
            opt.ConfigureDbContext = db =>
            {
                callbackInvoked = true;
                db.UseInMemoryDatabase($"dt-configure-test-{Guid.NewGuid():N}");
            };
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        IDecisionTableStore store = scope.ServiceProvider.GetRequiredService<IDecisionTableStore>();

        callbackInvoked.Should().BeTrue();
        store.GetType().Name.Should().Be("EfCoreDecisionTableStore");
    }

    [Fact]
    public void AddDecisionTableEngine_WithMissingEfProvider_ThrowsActionableInvalidOperationException()
    {
        ServiceCollection pgServices = new();
        pgServices.AddSingleton(Substitute.For<IMediator>());
        pgServices.AddDecisionTableEngine(opt =>
        {
            opt.AutoMigrateDatabase = false;
            opt.PostgresConnectionString = "Host=localhost;Database=test";
        });

        using ServiceProvider pgProvider = pgServices.BuildServiceProvider();
        using IServiceScope pgScope = pgProvider.CreateScope();
        Action resolvePg = () => pgScope.ServiceProvider.GetRequiredService<IDecisionTableStore>();

        resolvePg.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*Npgsql.EntityFrameworkCore.PostgreSQL*")
            .WithMessage("*ConfigureDbContext*");

        ServiceCollection sqlServices = new();
        sqlServices.AddSingleton(Substitute.For<IMediator>());
        sqlServices.AddDecisionTableEngine(opt =>
        {
            opt.AutoMigrateDatabase = false;
            opt.SqlServerConnectionString = "Server=localhost;Database=test";
        });

        using ServiceProvider sqlProvider = sqlServices.BuildServiceProvider();
        using IServiceScope sqlScope = sqlProvider.CreateScope();
        Action resolveSql = () => sqlScope.ServiceProvider.GetRequiredService<IDecisionTableStore>();

        resolveSql.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*Microsoft.EntityFrameworkCore.SqlServer*")
            .WithMessage("*ConfigureDbContext*");
    }

    private static MemoryStream BuildRichWorkbookStream()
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
                  <Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/>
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
                  <sheets>
                    <sheet name="Eligibility" sheetId="1" r:id="rId1"/>
                  </sheets>
                </workbook>
                """);

            AddZipEntry(zip, "xl/_rels/workbook.xml.rels",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                </Relationships>
                """);

            // Shared string table:
            // 0: in:Age, 1: in:Country, 2: in:Score, 3: out:Approved, 4: out:Tier, 5: out:Bonus
            // 6: rich text "VN" split across two <r><t> runs
            // 7: "Standard"
            AddZipEntry(zip, "xl/sharedStrings.xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" count="8" uniqueCount="8">
                  <si><t>in:Age</t></si>
                  <si><t>in:Country</t></si>
                  <si><t>in:Score</t></si>
                  <si><t>out:Approved</t></si>
                  <si><t>out:Tier</t></si>
                  <si><t>out:Bonus</t></si>
                  <si><r><t>V</t></r><r><t>N</t></r></si>
                  <si><t>Standard</t></si>
                </sst>
                """);

            AddZipEntry(zip, "xl/worksheets/sheet1.xml",
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <sheetData>
                    <row r="1">
                      <c r="A1" t="s"><v>0</v></c>
                      <c r="B1" t="s"><v>1</v></c>
                      <c r="C1" t="s"><v>2</v></c>
                      <c r="D1" t="s"><v>3</v></c>
                      <c r="E1" t="s"><v>4</v></c>
                      <c r="F1" t="s"><v>5</v></c>
                    </row>
                    <row r="2">
                      <c r="A2" t="inlineStr"><is><t>&gt;= 21</t></is></c>
                      <c r="B2" t="s"><v>6</v></c>
                      <c r="C2"><v>80</v></c>
                      <c r="D2" t="b"><v>1</v></c>
                      <c r="E2" t="str"><v>Gold</v></c>
                      <c r="F2"><v>100</v></c>
                    </row>
                    <row r="3">
                      <c r="A3" t="inlineStr"><is><t>&lt; 21</t></is></c>
                      <c r="D3" t="b"><v>0</v></c>
                      <c r="E3" t="s"><v>7</v></c>
                      <c r="F3"><v>0</v></c>
                    </row>
                  </sheetData>
                </worksheet>
                """);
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
