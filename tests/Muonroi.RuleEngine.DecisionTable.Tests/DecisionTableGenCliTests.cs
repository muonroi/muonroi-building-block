using System.IO.Compression;
using System.Reflection;
using System.Security;
using System.Text;
using FluentAssertions;
using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.DecisionTable.Tests;

[CollectionDefinition("DecisionTableGenCli", DisableParallelization = true)]
public sealed class DecisionTableGenCliCollectionDefinition;

[Collection("DecisionTableGenCli")]
public sealed class DecisionTableGenCliTests : IDisposable
{
    private static readonly MethodInfo MainMethod =
        Assembly.Load("Muonroi.DecisionTableGen")
            .GetType("Muonroi.DecisionTableGen.Program", throwOnError: true)!
            .GetMethod("Main", BindingFlags.Static | BindingFlags.NonPublic)!;

    private readonly string _tempDir;

    public DecisionTableGenCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-dtgen-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Main_WithNoArgs_PrintsUsageAndReturnsOne()
    {
        (int exitCode, string stdout, string stderr) = InvokeCli();

        exitCode.Should().Be(1);
        stderr.Should().BeEmpty();
        stdout.Should().Contain("Muonroi.DecisionTableGen");
        stdout.Should().Contain("Usage:");
        stdout.Should().Contain("import-excel");
        stdout.Should().Contain("validate");
        stdout.Should().Contain("export-json");
        stdout.Should().Contain("export-dmn");
    }

    [Fact]
    public void Main_WithUnknownCommand_PrintsErrorAndUsageAndReturnsOne()
    {
        (int exitCode, string stdout, string stderr) = InvokeCli("  UNKNOWN-CMD  ");

        exitCode.Should().Be(1);
        stderr.Should().Contain("Unknown command 'unknown-cmd'.");
        stdout.Should().Contain("Usage:");
    }

    [Fact]
    public void ImportExcel_WithAndWithoutTenant_WritesDecisionTableJsonAndReturnsZero()
    {
        string xlsxPath = WriteSampleWorkbook("rules.xlsx");
        string outWithoutTenant = Path.Combine(_tempDir, "table-no-tenant.json");
        string outWithTenant = Path.Combine(_tempDir, "table-with-tenant.json");

        (int exit1, string stdout1, string stderr1) = InvokeCli(
            "import-excel", "--source", xlsxPath, "--output", outWithoutTenant);

        exit1.Should().Be(0);
        stderr1.Should().BeEmpty();
        stdout1.Should().Contain("Imported decision table");
        stdout1.Should().Contain("with 2 row(s).");
        File.Exists(outWithoutTenant).Should().BeTrue();

        DecisionTableModel importedWithoutTenant = DecisionTableJsonSerializer.Deserialize(
            File.ReadAllText(outWithoutTenant));
        importedWithoutTenant.TenantId.Should().BeNull();
        importedWithoutTenant.InputColumns.Select(c => c.Name).Should().Equal("Age", "Country");
        importedWithoutTenant.OutputColumns.Select(c => c.Name).Should().Equal("Approved");
        importedWithoutTenant.Rows.Should().HaveCount(2);

        (int exit2, string stdout2, string stderr2) = InvokeCli(
            "IMPORT-EXCEL", "--SOURCE", xlsxPath, "--OUTPUT", outWithTenant, "--TENANT", "tenant-42");

        exit2.Should().Be(0);
        stderr2.Should().BeEmpty();
        stdout2.Should().Contain("Imported decision table");
        File.Exists(outWithTenant).Should().BeTrue();

        DecisionTableModel importedWithTenant = DecisionTableJsonSerializer.Deserialize(
            File.ReadAllText(outWithTenant));
        importedWithTenant.TenantId.Should().Be("tenant-42");
        importedWithTenant.Rows.Should().HaveCount(2);
    }

    [Fact]
    public void ImportExcel_MissingOptionsOrMissingFile_ReturnsOneWithError()
    {
        string xlsxPath = WriteSampleWorkbook("exists.xlsx");
        string missingPath = Path.Combine(_tempDir, "does-not-exist.xlsx");
        string outputPath = Path.Combine(_tempDir, "out.json");

        (int missingBothExit, string missingBothOut, string missingBothErr) = InvokeCli("import-excel");
        missingBothExit.Should().Be(1);
        missingBothErr.Should().Contain("Missing required options --source and --output.");
        missingBothOut.Should().Contain("Usage:");

        (int missingOutputExit, _, string missingOutputErr) = InvokeCli(
            "import-excel", "--source", xlsxPath);
        missingOutputExit.Should().Be(1);
        missingOutputErr.Should().Contain("Missing required options --source and --output.");

        (int blankSourceExit, _, string blankSourceErr) = InvokeCli(
            "import-excel", "--source", "   ", "--output", outputPath);
        blankSourceExit.Should().Be(1);
        blankSourceErr.Should().Contain("Missing required options --source and --output.");

        (int missingFileExit, _, string missingFileErr) = InvokeCli(
            "import-excel", "--source", missingPath, "--output", outputPath);
        missingFileExit.Should().Be(1);
        missingFileErr.Should().Contain($"File not found: {missingPath}");
    }

    [Fact]
    public void Validate_ValidTableWithoutWarnings_PrintsPassedAndReturnsZero()
    {
        string tablePath = WriteDecisionTableJson("valid-clean.json", CreateValidTable());

        (int exitCode, string stdout, string stderr) = InvokeCli("validate", "--source", tablePath);

        exitCode.Should().Be(0);
        stderr.Should().BeEmpty();
        stdout.Should().Contain("Validation passed.");
        stdout.Should().NotContain("Warnings:");
    }

    [Fact]
    public void Validate_ValidTableWithWarnings_PrintsPassedAndWarningsAndReturnsZero()
    {
        DecisionTableModel tableWithWarnings = new()
        {
            Id = "warn-1",
            Name = "TableWithWarnings",
            HitPolicy = HitPolicy.First,
            InputColumns = [new DecisionTableColumn { Name = "Score", DataType = "number" }],
            OutputColumns = [new DecisionTableColumn { Name = "Grade", DataType = "string" }],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r1",
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = "[1..10]" }],
                    OutputCells = [new DecisionTableCell { Expression = "'A'" }]
                },
                new DecisionTableRow
                {
                    Id = "r2",
                    Order = 2,
                    InputCells = [new DecisionTableCell { Expression = "[2..5]" }],
                    OutputCells = [new DecisionTableCell { Expression = "'B'" }]
                },
                new DecisionTableRow
                {
                    Id = "r3",
                    Order = 3,
                    InputCells = [new DecisionTableCell { Expression = "[20..30]" }],
                    OutputCells = [new DecisionTableCell { Expression = "'C'" }]
                }
            ]
        };

        string tablePath = WriteDecisionTableJson("valid-warnings.json", tableWithWarnings);

        (int exitCode, string stdout, string stderr) = InvokeCli("validate", "--source", tablePath);

        exitCode.Should().Be(0);
        stderr.Should().BeEmpty();
        stdout.Should().Contain("Validation passed.");
        stdout.Should().Contain("Warnings:");
        stdout.Should().Contain("- ");
        stdout.Should().Contain("Unreachable row");
        stdout.Should().Contain("Gap detected");
    }

    [Fact]
    public void Validate_InvalidTable_PrintsErrorsToStderrAndReturnsTwo()
    {
        DecisionTableModel invalidTable = new()
        {
            Id = "inv-1",
            Name = "",
            HitPolicy = HitPolicy.First,
            InputColumns = [],
            OutputColumns = [],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "r1",
                    Order = 1,
                    InputCells = [new DecisionTableCell { Expression = "@@@" }],
                    OutputCells = [new DecisionTableCell { Expression = "  " }]
                }
            ]
        };

        string tablePath = WriteDecisionTableJson("invalid.json", invalidTable);

        (int exitCode, string stdout, string stderr) = InvokeCli("validate", "--source", tablePath);

        exitCode.Should().Be(2);
        stdout.Should().BeEmpty();
        stderr.Should().Contain("Validation failed:");
        stderr.Should().Contain("- Decision table name is required.");
    }

    [Fact]
    public void Validate_MissingOptionsOrMissingFile_ReturnsOneWithError()
    {
        string missingPath = Path.Combine(_tempDir, "missing-table.json");

        (int missingOptExit, string missingOptOut, string missingOptErr) = InvokeCli("validate");
        missingOptExit.Should().Be(1);
        missingOptErr.Should().Contain("Missing required option --source.");
        missingOptOut.Should().Contain("Usage:");

        (int blankOptExit, _, string blankOptErr) = InvokeCli("validate", "--source", "   ");
        blankOptExit.Should().Be(1);
        blankOptErr.Should().Contain("Missing required option --source.");

        (int missingFileExit, _, string missingFileErr) = InvokeCli("validate", "--source", missingPath);
        missingFileExit.Should().Be(1);
        missingFileErr.Should().Contain($"File not found: {missingPath}");
    }

    [Fact]
    public void ExportJson_ValidTable_WritesWorkflowJsonAndReturnsZero()
    {
        string tablePath = WriteDecisionTableJson("export-src.json", CreateValidTable());
        string workflowPath = Path.Combine(_tempDir, "workflow.json");

        (int exitCode, string stdout, string stderr) = InvokeCli(
            "export-json", "--source", tablePath, "--output", workflowPath);

        exitCode.Should().Be(0);
        stderr.Should().BeEmpty();
        stdout.Should().Contain($"Exported workflow JSON to '{workflowPath}'.");
        File.Exists(workflowPath).Should().BeTrue();

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(workflowPath));
        doc.RootElement.GetArrayLength().Should().Be(1);
        doc.RootElement[0].GetProperty("WorkflowName").GetString().Should().Be("Eligibility");
    }

    [Fact]
    public void ExportJson_MissingOptionsOrMissingFile_ReturnsOneWithError()
    {
        string tablePath = WriteDecisionTableJson("export-src-missing.json", CreateValidTable());
        string missingPath = Path.Combine(_tempDir, "no-such-table.json");
        string outputPath = Path.Combine(_tempDir, "workflow-out.json");

        (int missingSourceExit, _, string missingSourceErr) = InvokeCli("export-json");
        missingSourceExit.Should().Be(1);
        missingSourceErr.Should().Contain("Missing required options --source and --output.");

        (int missingOutputExit, _, string missingOutputErr) = InvokeCli(
            "export-json", "--source", tablePath);
        missingOutputExit.Should().Be(1);
        missingOutputErr.Should().Contain("Missing required options --source and --output.");

        (int missingFileExit, _, string missingFileErr) = InvokeCli(
            "export-json", "--source", missingPath, "--output", outputPath);
        missingFileExit.Should().Be(1);
        missingFileErr.Should().Contain($"File not found: {missingPath}");
    }

    [Fact]
    public void ExportDmn_ValidTable_WritesDmnXmlAndReturnsZero()
    {
        string tablePath = WriteDecisionTableJson("dmn-src.json", CreateValidTable());
        string dmnPath = Path.Combine(_tempDir, "workflow.dmn.xml");

        (int exitCode, string stdout, string stderr) = InvokeCli(
            "export-dmn", "--source", tablePath, "--output", dmnPath);

        exitCode.Should().Be(0);
        stderr.Should().BeEmpty();
        stdout.Should().Contain($"Exported DMN XML to '{dmnPath}'.");
        File.Exists(dmnPath).Should().BeTrue();

        XDocument doc = XDocument.Parse(File.ReadAllText(dmnPath));
        doc.Root.Should().NotBeNull();
        doc.Root!.Attribute("id")!.Value.Should().Be("def_dt-valid");
    }

    [Fact]
    public void ExportDmn_MissingOptionsOrMissingFile_ReturnsOneWithError()
    {
        string tablePath = WriteDecisionTableJson("dmn-src-missing.json", CreateValidTable());
        string missingPath = Path.Combine(_tempDir, "no-such-dmn.json");
        string outputPath = Path.Combine(_tempDir, "out.dmn.xml");

        (int missingSourceExit, _, string missingSourceErr) = InvokeCli("export-dmn");
        missingSourceExit.Should().Be(1);
        missingSourceErr.Should().Contain("Missing required options --source and --output.");

        (int missingOutputExit, _, string missingOutputErr) = InvokeCli(
            "export-dmn", "--source", tablePath);
        missingOutputExit.Should().Be(1);
        missingOutputErr.Should().Contain("Missing required options --source and --output.");

        (int missingFileExit, _, string missingFileErr) = InvokeCli(
            "export-dmn", "--source", missingPath, "--output", outputPath);
        missingFileExit.Should().Be(1);
        missingFileErr.Should().Contain($"File not found: {missingPath}");
    }

    [Fact]
    public void ParseOptions_HandlesPositionalArgsBareFlagsAndKeyEqualsValueSyntax()
    {
        string tablePath = WriteDecisionTableJson("opts-valid.json", CreateValidTable());

        // Positional args (non-"--") are skipped; bare flag before another "--" option and trailing bare flag default to "true".
        (int exitValid, string stdoutValid, string stderrValid) = InvokeCli(
            "validate", "positional", "-s", "--dry-run", "--source", tablePath, "--verbose");

        exitValid.Should().Be(0);
        stderrValid.Should().BeEmpty();
        stdoutValid.Should().Contain("Validation passed.");

        // "--key=value" is not split on '=', so "--source=<path>" is stored under key "source=<path>" rather than "source".
        (int exitEquals, _, string stderrEquals) = InvokeCli("validate", $"--source={tablePath}");

        exitEquals.Should().Be(1);
        stderrEquals.Should().Contain("Missing required option --source.");
    }

    private static (int ExitCode, string StdOut, string StdErr) InvokeCli(params string[] args)
    {
        TextWriter originalOut = Console.Out;
        TextWriter originalErr = Console.Error;
        using StringWriter stdout = new();
        using StringWriter stderr = new();

        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            object? result = MainMethod.Invoke(null, [args]);
            return ((int)result!, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

    private static DecisionTableModel CreateValidTable() => new()
    {
        Id = "dt-valid",
        Name = "Eligibility",
        HitPolicy = HitPolicy.First,
        InputColumns = [new DecisionTableColumn { Id = "ic1", Name = "Age", Label = "Age", DataType = "number" }],
        OutputColumns = [new DecisionTableColumn { Id = "oc1", Name = "Approved", Label = "Approved", DataType = "boolean" }],
        Rows =
        [
            new DecisionTableRow
            {
                Id = "r1",
                Order = 1,
                IsEnabled = true,
                InputCells = [new DecisionTableCell { Expression = ">= 18" }],
                OutputCells = [new DecisionTableCell { Expression = "true" }]
            }
        ]
    };

    private string WriteDecisionTableJson(string fileName, DecisionTableModel table)
    {
        string path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, DecisionTableJsonSerializer.Serialize(table));
        return path;
    }

    private string WriteSampleWorkbook(string fileName)
    {
        string path = Path.Combine(_tempDir, fileName);
        string[][] rows =
        [
            ["in:Age", "in:Country", "out:Approved"],
            [">= 18", "VN", "true"],
            ["< 18", "US", "false"]
        ];

        using FileStream fs = File.Create(path);
        using ZipArchive zip = new(fs, ZipArchiveMode.Create, leaveOpen: false);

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
                string escaped = SecurityElement.Escape(rows[r][c]) ?? string.Empty;
                sb.Append($"<c r=\"{colLetter}{r + 1}\" t=\"inlineStr\"><is><t>{escaped}</t></is></c>");
            }

            sb.Append("</row>");
        }

        sb.Append("</sheetData></worksheet>");
        AddZipEntry(zip, "xl/worksheets/sheet1.xml", sb.ToString());
        return path;
    }

    private static void AddZipEntry(ZipArchive zip, string path, string content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(path);
        using StreamWriter writer = new(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
