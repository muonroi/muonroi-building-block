using Muonroi.RuleEngine.Testing.Golden;

namespace Muonroi.RuleEngine.Testing.Tests;

/// <summary>Golden-set capture / persistence / replay regression reporting.</summary>
public sealed class GoldenSetTests
{
    private static GoldenCase Case(string name, decimal subtotal, string tier) => new()
    {
        Name = name,
        Inputs = new Dictionary<string, object?> { ["subtotal"] = subtotal, ["tier"] = tier }
    };

    // Stand-in pricing rule: VIP gets 15% off, others 5%.
    private static Task<IReadOnlyDictionary<string, object?>> Price(
        GoldenCase goldenCase, CancellationToken _)
    {
        decimal subtotal = Convert.ToDecimal(goldenCase.Inputs["subtotal"]);
        string tier = (string)goldenCase.Inputs["tier"]!;
        decimal rate = tier == "VIP" ? 0.15m : 0.05m;
        IReadOnlyDictionary<string, object?> outputs = new Dictionary<string, object?>
        {
            ["discount"] = subtotal * rate,
            ["total"] = subtotal * (1 - rate),
            ["tier"] = tier
        };
        return Task.FromResult(outputs);
    }

    [Fact]
    public async Task Capture_JsonRoundTrip_ReplayPasses()
    {
        GoldenSet captured = await GoldenSetRunner.CaptureAsync(
            "pricing",
            [Case("vip-large", 2_000_000m, "VIP"), Case("regular-small", 200_000m, "REGULAR")],
            Price,
            version: "3");

        GoldenSet loaded = GoldenSet.FromJson(captured.ToJson());
        GoldenRunReport report = await GoldenSetRunner.RunAsync(loaded, Price);

        report.Passed.Should().BeTrue();
        report.SetVersion.Should().Be("3");
        report.EnsurePassed(); // must not throw
    }

    [Fact]
    public async Task Replay_ChangedAmount_ReportsCaseAndDelta()
    {
        GoldenSet baseline = await GoldenSetRunner.CaptureAsync(
            "pricing", [Case("vip-large", 2_000_000m, "VIP"), Case("regular", 200_000m, "REGULAR")], Price);

        // Rule change: VIP discount drops to 10% -> total rises by 100,000.
        static Task<IReadOnlyDictionary<string, object?>> ChangedPrice(
            GoldenCase goldenCase, CancellationToken ct)
        {
            decimal subtotal = Convert.ToDecimal(goldenCase.Inputs["subtotal"]);
            string tier = (string)goldenCase.Inputs["tier"]!;
            decimal rate = tier == "VIP" ? 0.10m : 0.05m;
            IReadOnlyDictionary<string, object?> outputs = new Dictionary<string, object?>
            {
                ["discount"] = subtotal * rate,
                ["total"] = subtotal * (1 - rate),
                ["tier"] = tier
            };
            return Task.FromResult(outputs);
        }

        GoldenRunReport report = await GoldenSetRunner.RunAsync(baseline, ChangedPrice);

        report.Passed.Should().BeFalse();
        report.Changed.Should().ContainSingle().Which.Name.Should().Be("vip-large");
        GoldenDiff totalDiff = report.Changed[0].Diffs.Single(d => d.Key == "total");
        totalDiff.NumericDelta.Should().Be(100_000m);
        report.Format().Should().Contain("vip-large").And.Contain("delta +100000");
        Assert.Throws<GoldenRegressionException>(() => report.EnsurePassed());
    }

    [Fact]
    public async Task Replay_NumericTolerance_AbsorbsSmallDrift()
    {
        GoldenSet baseline = await GoldenSetRunner.CaptureAsync(
            "pricing", [Case("vip", 1_000m, "VIP")], Price);

        static Task<IReadOnlyDictionary<string, object?>> SlightlyOff(
            GoldenCase goldenCase, CancellationToken _)
        {
            IReadOnlyDictionary<string, object?> outputs = new Dictionary<string, object?>
            {
                ["discount"] = 150.004m,
                ["total"] = 849.996m,
                ["tier"] = "VIP"
            };
            return Task.FromResult(outputs);
        }

        GoldenRunReport exact = await GoldenSetRunner.RunAsync(baseline, SlightlyOff);
        GoldenRunReport tolerant = await GoldenSetRunner.RunAsync(
            baseline, SlightlyOff, new GoldenRunOptions { NumericTolerance = 0.01m });

        exact.Passed.Should().BeFalse();
        tolerant.Passed.Should().BeTrue();
    }

    [Fact]
    public async Task Replay_MissingExtraAndErrorCases_AreReportedPerCase()
    {
        GoldenSet baseline = await GoldenSetRunner.CaptureAsync(
            "pricing", [Case("a", 100m, "VIP"), Case("b", 100m, "VIP"), Case("c", 100m, "VIP")], Price);

        static Task<IReadOnlyDictionary<string, object?>> Broken(
            GoldenCase goldenCase, CancellationToken _)
        {
            if (goldenCase.Name == "b")
            {
                throw new InvalidOperationException("boom");
            }

            IReadOnlyDictionary<string, object?> outputs = goldenCase.Name == "a"
                ? new Dictionary<string, object?> { ["discount"] = 15m, ["tier"] = "VIP", ["surprise"] = 1 }
                : new Dictionary<string, object?> { ["discount"] = 15m, ["total"] = 85m, ["tier"] = "VIP" };
            return Task.FromResult(outputs);
        }

        GoldenRunReport report = await GoldenSetRunner.RunAsync(baseline, Broken);

        report.Results.Single(r => r.Name == "a").Diffs.Select(d => d.Key)
            .Should().BeEquivalentTo(["total", "surprise"]);
        report.Errors.Should().ContainSingle().Which.Name.Should().Be("b");
        report.Results.Single(r => r.Name == "c").Status.Should().Be(GoldenCaseStatus.Passed);

        GoldenRunReport ignoringExtra = await GoldenSetRunner.RunAsync(
            baseline, Broken, new GoldenRunOptions { IgnoreExtraOutputs = true });
        ignoringExtra.Results.Single(r => r.Name == "a").Diffs.Select(d => d.Key)
            .Should().Equal("total");
    }

    [Fact]
    public async Task SaveAndLoad_FileRoundTrip()
    {
        string path = Path.Combine(Path.GetTempPath(), $"golden-{Guid.NewGuid():N}", "pricing.json");
        try
        {
            GoldenSet captured = await GoldenSetRunner.CaptureAsync(
                "pricing", [Case("vip", 500m, "VIP")], Price);
            await captured.SaveAsync(path);

            GoldenSet loaded = await GoldenSet.LoadAsync(path);
            GoldenRunReport report = await GoldenSetRunner.RunAsync(loaded, Price);

            report.Passed.Should().BeTrue();
        }
        finally
        {
            string? dir = Path.GetDirectoryName(path);
            if (dir is not null && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void FromJson_HandWrittenSample_NormalizesValueTypes()
    {
        const string json = """
            {
              "name": "pricing",
              "version": "1",
              "cases": [
                {
                  "name": "vip-large",
                  "inputs": { "subtotal": 2000000, "tier": "VIP", "rate": 0.15 },
                  "expectedOutputs": { "discount": 300000, "total": 1700000, "tier": "VIP" }
                }
              ]
            }
            """;

        GoldenSet set = GoldenSet.FromJson(json);

        set.Cases[0].Inputs["subtotal"].Should().Be(2_000_000L);
        set.Cases[0].Inputs["rate"].Should().Be(0.15m);
        set.Cases[0].ExpectedOutputs["total"].Should().Be(1_700_000L);
    }

    [Fact]
    public void Validate_DuplicateCaseNames_Rejected()
    {
        GoldenSet set = new()
        {
            Name = "pricing",
            Cases = [Case("dup", 1m, "VIP"), Case("DUP", 2m, "VIP")]
        };

        Assert.ThrowsAny<Exception>(() => set.Validate());
    }
}
