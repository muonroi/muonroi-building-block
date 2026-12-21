namespace Muonroi.RuleGen.Mcp.Tests;

[Collection("NonParallel")]
public sealed class PolicyAndDecisionTableToolTests
{
    private readonly MJsonSerializeService _jsonService = new();
    private readonly MDateTimeService _dateTimeService = new();

    [Fact]
    public async Task PolicyTools_Cover_Invalid_MissingSignature_Tampered_Expired_And_CurrentDirectory()
    {
        using TestWorkspace workspace = new();
        using RSA rsa = RSA.Create(2048);
        using RSA otherRsa = RSA.Create(2048);
        _ = workspace.WriteFile("private.pem", rsa.ExportPkcs8PrivateKeyPem());
        _ = workspace.WriteFile("public.pem", rsa.ExportSubjectPublicKeyInfoPem());
        _ = workspace.WriteFile("other-public.pem", otherRsa.ExportSubjectPublicKeyInfoPem());

        SignPolicyTool signTool = new(_jsonService, _dateTimeService);
        VerifyPolicyTool verifyTool = new(_jsonService, _dateTimeService);

        // 1. Null deserialized policy
        _ = workspace.WriteFile("null-policy.json", "null");
        JsonElement nullResult = JsonSerializer.Deserialize<JsonElement>(
            await verifyTool.ExecuteAsync("null-policy.json", "public.pem", workspace.RootPath, CancellationToken.None));
        Assert.False(nullResult.GetProperty("IsValid").GetBoolean());
        Assert.Contains("Unable to deserialize policy.json.", nullResult.GetProperty("Errors").EnumerateArray().Select(e => e.GetString()));

        // 2. Missing signature
        _ = workspace.WriteFile("unsigned.json", """{"PolicyId":"pol_1","LicenseId":"LIC-1","Signature":""}""");
        JsonElement unsignedResult = JsonSerializer.Deserialize<JsonElement>(
            await verifyTool.ExecuteAsync("unsigned.json", "public.pem", workspace.RootPath, CancellationToken.None));
        Assert.False(unsignedResult.GetProperty("IsValid").GetBoolean());
        Assert.Contains("Policy signature is missing.", unsignedResult.GetProperty("Errors").EnumerateArray().Select(e => e.GetString()));

        // 3. Sign expired policy with invalid failMode (falls back to Hard) and explicit expiresAtUtc
        DateTimeOffset pastExpiry = new DateTimeOffset(_dateTimeService.UtcNow(), TimeSpan.Zero).AddHours(-2);
        _ = await signTool.ExecuteAsync(
            "private.pem",
            "LIC-EXP",
            outputPath: "expired.json",
            expiresAtUtc: pastExpiry,
            failMode: "UnknownMode",
            workingDirectory: workspace.RootPath,
            ct: CancellationToken.None);

        JsonElement expiredResult = JsonSerializer.Deserialize<JsonElement>(
            await verifyTool.ExecuteAsync("expired.json", "public.pem", workspace.RootPath, CancellationToken.None));
        Assert.False(expiredResult.GetProperty("IsValid").GetBoolean());
        Assert.True(expiredResult.GetProperty("SignatureValid").GetBoolean());
        Assert.True(expiredResult.GetProperty("IsExpired").GetBoolean());
        Assert.Contains("Policy has expired.", expiredResult.GetProperty("Errors").EnumerateArray().Select(e => e.GetString()));

        // 4. Verify with wrong public key -> invalid signature
        JsonElement wrongKeyResult = JsonSerializer.Deserialize<JsonElement>(
            await verifyTool.ExecuteAsync("expired.json", "other-public.pem", workspace.RootPath, CancellationToken.None));
        Assert.False(wrongKeyResult.GetProperty("IsValid").GetBoolean());
        Assert.False(wrongKeyResult.GetProperty("SignatureValid").GetBoolean());
        Assert.Contains("RSA signature validation failed.", wrongKeyResult.GetProperty("Errors").EnumerateArray().Select(e => e.GetString()));

        // 5. Policy without ExpiresAt (tests ExpiresAt.HasValue == false)
        _ = workspace.WriteFile(
            "no-expiry.json",
            """{"PolicyId":"pol_2","LicenseId":"LIC-2","Signature":"AAAA"}""");
        JsonElement noExpiryResult = JsonSerializer.Deserialize<JsonElement>(
            await verifyTool.ExecuteAsync("no-expiry.json", "public.pem", workspace.RootPath, CancellationToken.None));
        Assert.False(noExpiryResult.GetProperty("IsExpired").GetBoolean());
        Assert.False(noExpiryResult.GetProperty("SignatureValid").GetBoolean());

        // 6. Default workingDirectory (null) uses Directory.GetCurrentDirectory()
        string originalCwd = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(workspace.RootPath);
            _ = await signTool.ExecuteAsync("private.pem", "LIC-CWD", outputPath: "cwd-policy.json", workingDirectory: null, ct: CancellationToken.None);
            JsonElement cwdVerify = JsonSerializer.Deserialize<JsonElement>(
                await verifyTool.ExecuteAsync("cwd-policy.json", "public.pem", workingDirectory: null, ct: CancellationToken.None));
            Assert.True(cwdVerify.GetProperty("IsValid").GetBoolean());
            Assert.Equal("LIC-CWD", cwdVerify.GetProperty("LicenseId").GetString());
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
        }
    }

    [Fact]
    public async Task DecisionTableTools_DefaultWorkingDirectory_Works_For_All_Four_Tools()
    {
        using TestWorkspace workspace = new();
        _ = workspace.WriteMinimalExcel(
            "rates.xlsx",
            [
                ["in:Score", "out:Tier"],
                [">=80", "Gold"],
                ["<80", "Standard"]
            ]);

        string originalCwd = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(workspace.RootPath);

            JsonElement importResult = JsonSerializer.Deserialize<JsonElement>(
                await new ImportExcelTool(_jsonService).ExecuteAsync("rates.xlsx", "rates.table.json", tenantId: "t1", workingDirectory: null, ct: CancellationToken.None));
            Assert.Equal("rates", importResult.GetProperty("TableName").GetString());

            JsonElement validateResult = JsonSerializer.Deserialize<JsonElement>(
                await new ValidateDecisionTableTool(_jsonService).ExecuteAsync("rates.table.json", workingDirectory: null, ct: CancellationToken.None));
            Assert.True(validateResult.GetProperty("IsValid").GetBoolean());

            JsonElement exportJsonResult = JsonSerializer.Deserialize<JsonElement>(
                await new ExportDecisionTableJsonTool(_jsonService).ExecuteAsync("rates.table.json", "rates.workflow.json", workingDirectory: null, ct: CancellationToken.None));
            Assert.Equal(2, exportJsonResult.GetProperty("RuleCount").GetInt32());

            JsonElement exportDmnResult = JsonSerializer.Deserialize<JsonElement>(
                await new ExportDecisionTableDmnTool(_jsonService).ExecuteAsync("rates.table.json", "rates.dmn.xml", workingDirectory: null, ct: CancellationToken.None));
            Assert.Equal(2, exportDmnResult.GetProperty("RuleCount").GetInt32());
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
        }
    }

    [Fact]
    public async Task ConsoleIsolationRunner_Isolates_Output_And_Restores_On_Exception()
    {
        ConsoleIsolationRunner runner = new();
        TextWriter originalOut = Console.Out;
        TextWriter originalErr = Console.Error;

        int value = await runner.RunAsync(() =>
        {
            Console.WriteLine("isolated stdout");
            Console.Error.WriteLine("isolated stderr");
            return Task.FromResult(42);
        }, CancellationToken.None);

        Assert.Equal(42, value);
        Assert.Same(originalOut, Console.Out);
        Assert.Same(originalErr, Console.Error);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync<int>(() =>
            throw new InvalidOperationException("boom"), CancellationToken.None));

        Assert.Same(originalOut, Console.Out);
        Assert.Same(originalErr, Console.Error);
    }
}
