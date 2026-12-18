namespace Muonroi.RuleEngine.CEP.Tests;

public class CepWindowBuilderTests
{
    [Fact]
    public void ConfigBuilder_BuildsNormalizedConfig()
    {
        CepConfig config = CepWindowBuilder
            .Named("High Velocity Cards")
            .ForTenant("tenant-a")
            .Describe("Detects bursts per card.")
            .Sliding(TimeSpan.FromSeconds(30))
            .KeepEventsFor(TimeSpan.FromMinutes(5))
            .CorrelateBy("cardId")
            .WithMetadata("threshold", "3")
            .Build();

        Assert.Equal("high-velocity-cards", config.Id);
        Assert.Equal("tenant-a", config.TenantId);
        Assert.Equal(WindowType.Sliding, config.WindowType);
        Assert.Equal("3", config.Metadata["threshold"]);
    }

    [Fact]
    public void RuntimeBuilder_CreatesWindowFromPersistedConfig()
    {
        CepConfig config = CepWindowBuilder
            .Named("Fraud")
            .Sliding(TimeSpan.FromSeconds(20))
            .KeepEventsFor(TimeSpan.FromSeconds(60))
            .CorrelateBy("cardId")
            .Build("fraud-window");

        CepWindow<PaymentEvent> window = CepWindowBuilder
            .For<PaymentEvent>(config)
            .CorrelateBy(x => x.CardId)
            .Build();

        DateTime t0 = new(2026, 3, 9, 10, 0, 0, DateTimeKind.Utc);
        IReadOnlyList<CepEvent<PaymentEvent>> events = window.Add(new PaymentEvent("card-01", 50m), t0);

        Assert.Single(events);
        Assert.Equal("card-01", events[0].Key);
        Assert.Equal(config.Id, window.Config.Id);
    }

    [Fact]
    public void KeepEventsFor_RejectsTtlSmallerThanWindow()
    {
        CepConfigBuilder builder = CepWindowBuilder
            .Named("Fraud")
            .Sliding(TimeSpan.FromSeconds(30));

        MArgumentException ex = Assert.Throws<MArgumentException>(() => builder.KeepEventsFor(TimeSpan.FromSeconds(10)));

        Assert.Contains("Time to live", ex.Message);
    }

    [Fact]
    public void Sliding_LargerThanDefaultTtl_RaisesTimeToLiveToWindowSize()
    {
        CepConfig config = CepWindowBuilder
            .Named("Large Sliding")
            .Sliding(TimeSpan.FromMinutes(10))
            .Build();

        Assert.Equal(WindowType.Sliding, config.WindowType);
        Assert.Equal(TimeSpan.FromMinutes(10), config.WindowSize);
        Assert.Equal(TimeSpan.FromMinutes(10), config.TimeToLive);
    }

    [Fact]
    public void Tumbling_ConfiguresWindowAndAdjustsTtlWhenSmaller()
    {
        CepConfig smallTumbling = CepWindowBuilder
            .Named("Small Tumbling")
            .Tumbling(TimeSpan.FromSeconds(30))
            .Build();

        Assert.Equal(WindowType.Tumbling, smallTumbling.WindowType);
        Assert.Equal(TimeSpan.FromSeconds(30), smallTumbling.WindowSize);
        Assert.Equal(TimeSpan.FromMinutes(5), smallTumbling.TimeToLive);

        CepConfig largeTumbling = CepWindowBuilder
            .Named("Large Tumbling")
            .Tumbling(TimeSpan.FromMinutes(15))
            .Build();

        Assert.Equal(WindowType.Tumbling, largeTumbling.WindowType);
        Assert.Equal(TimeSpan.FromMinutes(15), largeTumbling.WindowSize);
        Assert.Equal(TimeSpan.FromMinutes(15), largeTumbling.TimeToLive);
    }

    [Fact]
    public void Build_WithObservedAtUtcAndNonAlphanumericName_NormalizesIdAndTimestamp()
    {
        DateTime utc = new(2026, 3, 9, 10, 0, 0, DateTimeKind.Utc);
        CepConfig utcConfig = CepWindowBuilder
            .Named("---!!!")
            .Build(observedAtUtc: utc);

        Assert.Equal("cep-window", utcConfig.Id);
        Assert.Equal(utc, utcConfig.CreatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, utcConfig.CreatedAtUtc.Kind);

        DateTime local = new(2026, 3, 9, 10, 0, 0, DateTimeKind.Local);
        CepConfig localConfig = CepWindowBuilder
            .Named("Local Time Window")
            .Build(observedAtUtc: local);

        Assert.Equal(local.ToUniversalTime(), localConfig.CreatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, localConfig.CreatedAtUtc.Kind);
    }

    [Fact]
    public void RuntimeBuilder_WithoutKeySelector_ThrowsMInternalException()
    {
        CepConfig config = CepWindowBuilder.Named("Fraud").Build();

        Assert.Throws<MInternalException>(() =>
            CepWindowBuilder.For<PaymentEvent>(config).Build());
    }

    [Fact]
    public void DurationValidation_RejectsZeroOrNegative()
    {
        Assert.Throws<MArgumentException>(() => CepWindowBuilder.Named("Bad").Sliding(TimeSpan.Zero));
        Assert.Throws<MArgumentException>(() => CepWindowBuilder.Named("Bad").Tumbling(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void RuntimeWindow_HandlesNonUtcTimestampAndBlankKey()
    {
        CepConfig config = CepWindowBuilder
            .Named("Fraud")
            .Sliding(TimeSpan.FromSeconds(20))
            .Build("fraud-window");

        CepWindow<PaymentEvent> window = CepWindowBuilder
            .For<PaymentEvent>(config)
            .CorrelateBy(x => x.CardId)
            .Build();

        DateTime local = new(2026, 3, 9, 10, 0, 0, DateTimeKind.Local);
        IReadOnlyList<CepEvent<PaymentEvent>> events = window.Add(new PaymentEvent("   ", 10m), local);

        Assert.Single(events);
        Assert.Equal("default", events[0].Key);
        Assert.Equal(DateTimeKind.Utc, events[0].Timestamp.Kind);
    }

    private sealed record PaymentEvent(string CardId, decimal Amount);
}
