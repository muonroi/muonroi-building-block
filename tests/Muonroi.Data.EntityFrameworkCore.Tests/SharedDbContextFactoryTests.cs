namespace Muonroi.Data.EntityFrameworkCore.Tests;

public class SharedDbContextFactoryTests
{
    private sealed class FactoryTestDbContext(
        DbContextOptions<FactoryTestDbContext> options,
        IMediator mediator,
        ILicenseGuard? licenseGuard = null)
        : MDbContext(options, mediator, licenseGuard, null, new MDateTimeService())
    {
    }

    private sealed class FullCtorDbContext(
        DbContextOptions<FullCtorDbContext> options,
        IMediator mediator,
        ILicenseGuard? licenseGuard,
        IMLog<FullCtorDbContext>? logger)
        : MDbContext(options, mediator, licenseGuard, null, new MDateTimeService())
    {
        public IMLog<FullCtorDbContext>? CaptLogger { get; } = logger;
    }

    private sealed class BaseCtorDbContext(
        DbContextOptions options,
        IMediator mediator,
        ILicenseGuard? licenseGuard,
        IMLog<BaseCtorDbContext>? logger)
        : MDbContext(options, mediator, licenseGuard, null, new MDateTimeService())
    {
        public IMLog<BaseCtorDbContext>? CaptLogger { get; } = logger;
    }

    private sealed class FallbackNonDefaultCtorDbContext(
        DbContextOptions<FallbackNonDefaultCtorDbContext> options,
        IMediator mediator,
        object? extraNonDefault,
        string? extraDefault = "abc")
        : MDbContext(options, mediator, new TestLicenseGuard(), null, new MDateTimeService())
    {
        public object? ExtraNonDefault { get; } = extraNonDefault;
        public string? ExtraDefault { get; } = extraDefault;
    }

    private sealed class NoCtorDbContext()
        : MDbContext(
            new DbContextOptionsBuilder<NoCtorDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options,
            new NoMediator(),
            new TestLicenseGuard(),
            null,
            new MDateTimeService())
    {
    }

    [Fact]
    public void CreateDbContext_ValidConfig_Returns_Context()
    {
        const string json = """
                            {
                              "EnableEncryption": false,
                              "DatabaseConfigs": {
                                "DbType": "Sqlite",
                                "ConnectionStrings": { "SqliteConnectionString": "Data Source=test.db" }
                              }
                            }
                            """;

        RunInTempConfigDirectory(
            json,
            () =>
            {
                SharedDbContextFactory<FactoryTestDbContext> factory = new();
                using FactoryTestDbContext context = factory.CreateDbContext([]);
                Assert.NotNull(context);
            });
    }

    [Fact]
    public void CreateDbContext_MissingConfig_Throws()
    {
        RunInTempConfigDirectory(
            "{}",
            () =>
            {
                SharedDbContextFactory<FactoryTestDbContext> factory = new();
                MInternalException exception = Assert.Throws<MInternalException>(() => factory.CreateDbContext([]));
                Assert.Equal("Database configuration is not properly set.", exception.Message);
            });
    }

    [Fact]
    public void CreateDbContext_Uses_EnvironmentSpecific_Config()
    {
        const string baseJson = """
                                {
                                  "EnableEncryption": false,
                                  "DatabaseConfigs": {
                                    "DbType": "Sqlite",
                                    "ConnectionStrings": { "SqliteConnectionString": "Data Source=base.db" }
                                  }
                                }
                                """;

        const string envJson = """
                               {
                                 "DatabaseConfigs": {
                                   "ConnectionStrings": { "SqliteConnectionString": "Data Source=env.db" }
                                 }
                               }
                               """;

        RunInTempConfigDirectory(
            baseJson,
            () =>
            {
                SharedDbContextFactory<FactoryTestDbContext> factory = new();
                using FactoryTestDbContext context = factory.CreateDbContext([]);
                Assert.Contains("env.db", context.Database.GetDbConnection().ConnectionString, StringComparison.OrdinalIgnoreCase);
            },
            "EnvTest",
            envJson);
    }

    [Fact]
    public void CreateDbContext_Unsupported_DbType_Throws()
    {
        const string json = """
                            {
                              "EnableEncryption": false,
                              "DatabaseConfigs": {
                                "DbType": "MongoDb",
                                "ConnectionStrings": { }
                              }
                            }
                            """;

        RunInTempConfigDirectory(
            json,
            () =>
            {
                SharedDbContextFactory<FactoryTestDbContext> factory = new();
                MInternalException exception = Assert.Throws<MInternalException>(() => factory.CreateDbContext([]));
                Assert.Equal("Unsupported database type: MongoDb", exception.Message);
            });
    }

    [Fact]
    public void CreateDbContext_Unsupported_ContextConstructor_Throws()
    {
        const string json = """
                            {
                              "EnableEncryption": false,
                              "DatabaseConfigs": {
                                "DbType": "Sqlite",
                                "ConnectionStrings": { "SqliteConnectionString": "Data Source=test.db" }
                              }
                            }
                            """;

        RunInTempConfigDirectory(
            json,
            () =>
            {
                SharedDbContextFactory<NoCtorDbContext> factory = new();
                Assert.Throws<MInternalException>(() => factory.CreateDbContext([]));
            });
    }

    [Fact]
    public void CreateDbContext_Decrypts_Encrypted_ConnectionString()
    {
        const string secret = "secret";
        const string plain = "Data Source=enc.db";
        string cipher = MCryptographyExtension.Encrypt(secret, plain);
        string json = $$"""
                        {
                          "EnableEncryption": true,
                          "SecretKey": "{{secret}}",
                          "DatabaseConfigs": {
                            "DbType": "Sqlite",
                            "ConnectionStrings": { "SqliteConnectionString": "{{cipher}}" }
                          }
                        }
                        """;

        RunInTempConfigDirectory(
            json,
            () =>
            {
                SharedDbContextFactory<FactoryTestDbContext> factory = new();
                using FactoryTestDbContext context = factory.CreateDbContext([]);
                string used = context.Database.GetDbConnection().ConnectionString;
                Assert.Contains("enc.db", used, StringComparison.OrdinalIgnoreCase);
                Assert.NotEqual(cipher, used);
            });
    }

    [Theory]
    [MemberData(nameof(ArgsData))]
    public void CreateDbContext_Ignores_Args(string[] args)
    {
        const string json = """
                            {
                              "EnableEncryption": false,
                              "DatabaseConfigs": {
                                "DbType": "Sqlite",
                                "ConnectionStrings": { "SqliteConnectionString": "Data Source=test.db" }
                              }
                            }
                            """;

        RunInTempConfigDirectory(
            json,
            () =>
            {
                SharedDbContextFactory<FactoryTestDbContext> factory = new();
                using FactoryTestDbContext context = factory.CreateDbContext(args);
                Assert.NotNull(context);
            });
    }

    public static TheoryData<string[]> ArgsData()
    {
        return
        [
            [],
            ["one", "two"]
        ];
    }

    [Theory]
    [InlineData("SqlServer", "SqlServerConnectionString", "Server=localhost;Database=TestDb;Trusted_Connection=True;")]
    [InlineData("PostgreSql", "PostgreSqlConnectionString", "Host=localhost;Database=TestDb;Username=postgres;Password=pwd")]
    public void CreateDbContext_Supports_SqlServer_And_PostgreSql(string dbType, string key, string connStr)
    {
        string json = $$"""
                        {
                          "EnableEncryption": false,
                          "DatabaseConfigs": {
                            "DbType": "{{dbType}}",
                            "ConnectionStrings": { "{{key}}": "{{connStr}}" }
                          }
                        }
                        """;

        RunInTempConfigDirectory(
            json,
            () =>
            {
                SharedDbContextFactory<FactoryTestDbContext> factory = new();
                using FactoryTestDbContext context = factory.CreateDbContext([]);
                context.Should().NotBeNull();
            });
    }

    [Fact]
    public void CreateDbContext_Supports_MySql_Via_AutoDetect()
    {
        using FakeMySqlHandshakeServer server = new("8.0.35");
        string json = $$"""
                        {
                          "EnableEncryption": false,
                          "DatabaseConfigs": {
                            "DbType": "MySql",
                            "ConnectionStrings": { "MySqlConnectionString": "{{server.ConnectionString}}" }
                          }
                        }
                        """;

        RunInTempConfigDirectory(
            json,
            () =>
            {
                SharedDbContextFactory<FactoryTestDbContext> factory = new();
                using FactoryTestDbContext context = factory.CreateDbContext([]);
                context.Should().NotBeNull();
            });
    }

    [Fact]
    public void CreateDbContext_Missing_ConnectionString_Throws()
    {
        const string json = """
                            {
                              "EnableEncryption": false,
                              "DatabaseConfigs": {
                                "DbType": "Sqlite",
                                "ConnectionStrings": { }
                              }
                            }
                            """;

        RunInTempConfigDirectory(
            json,
            () =>
            {
                SharedDbContextFactory<FactoryTestDbContext> factory = new();
                Action act = () => factory.CreateDbContext([]);
                act.Should().Throw<MInternalException>()
                    .WithMessage("*Connection string is not provided*");
            });
    }

    [Fact]
    public void CreateDbContext_Resolves_FullCtor_BaseCtor_And_FallbackCtor()
    {
        const string json = """
                            {
                              "EnableEncryption": false,
                              "DatabaseConfigs": {
                                "DbType": "Sqlite",
                                "ConnectionStrings": { "SqliteConnectionString": "Data Source=test.db" }
                              }
                            }
                            """;

        RunInTempConfigDirectory(
            json,
            () =>
            {
                using FullCtorDbContext full = new SharedDbContextFactory<FullCtorDbContext>().CreateDbContext([]);
                full.Should().NotBeNull();
                full.CaptLogger.Should().BeNull();

                using BaseCtorDbContext baseCtx = new SharedDbContextFactory<BaseCtorDbContext>().CreateDbContext([]);
                baseCtx.Should().NotBeNull();
                baseCtx.CaptLogger.Should().BeNull();

                using FallbackNonDefaultCtorDbContext fallback = new SharedDbContextFactory<FallbackNonDefaultCtorDbContext>().CreateDbContext([]);
                fallback.Should().NotBeNull();
                fallback.ExtraNonDefault.Should().BeNull();
                fallback.ExtraDefault.Should().Be("abc");
            });
    }

    private static void RunInTempConfigDirectory(
        string appsettingsJson,
        Action action,
        string? environmentName = null,
        string? environmentJson = null)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "appsettings.json"), appsettingsJson);

        if (!string.IsNullOrEmpty(environmentName) && environmentJson != null)
        {
            File.WriteAllText(Path.Combine(tempDir, $"appsettings.{environmentName}.json"), environmentJson);
        }

        string originalDir = Directory.GetCurrentDirectory();
        string? originalEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");

        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", environmentName);
            Directory.SetCurrentDirectory(tempDir);
            action();
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDir);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", originalEnv);
            try
            {
                Directory.Delete(tempDir, true);
            }
            catch
            {
                //empty catch to ignore cleanup errors in tests
            }
        }
    }
}
