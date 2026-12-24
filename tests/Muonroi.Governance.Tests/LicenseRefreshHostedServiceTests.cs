namespace Muonroi.Governance.Tests;

public sealed class LicenseRefreshHostedServiceTests
{
    [Fact]
    public async Task ExecuteAsync_Returns_Immediately_In_Offline_Mode_With_And_Without_Logger()
    {
        ILicenseActivationService activationService = Substitute.For<ILicenseActivationService>();
        LicenseStateNotifier notifier = new();
        IMLog<LicenseRefreshHostedService> logger = Substitute.For<IMLog<LicenseRefreshHostedService>>();
        LicenseConfigs configs = new()
        {
            Mode = LicenseMode.Offline,
            Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
        };

        LicenseRefreshHostedService withLogger = new(activationService, configs, notifier, logger);
        await withLogger.StartAsync(CancellationToken.None);
        if (withLogger.ExecuteTask != null)
        {
            await withLogger.ExecuteTask;
        }
        await withLogger.StopAsync(CancellationToken.None);

        logger.Received().Info("[License] Offline mode - background refresh disabled.");

        LicenseRefreshHostedService withoutLogger = new(activationService, configs, notifier, null);
        await withoutLogger.StartAsync(CancellationToken.None);
        if (withoutLogger.ExecuteTask != null)
        {
            await withoutLogger.ExecuteTask;
        }
        await withoutLogger.StopAsync(CancellationToken.None);

        await activationService.DidNotReceive().RefreshAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_Returns_Immediately_When_Online_But_Endpoint_Missing()
    {
        ILicenseActivationService activationService = Substitute.For<ILicenseActivationService>();
        LicenseStateNotifier notifier = new();
        IMLog<LicenseRefreshHostedService> logger = Substitute.For<IMLog<LicenseRefreshHostedService>>();
        LicenseConfigs configs = new()
        {
            Mode = LicenseMode.Online,
            Online = new OnlineLicenseConfigs { Endpoint = "   " }
        };

        LicenseRefreshHostedService service = new(activationService, configs, notifier, logger);
        await service.StartAsync(CancellationToken.None);
        if (service.ExecuteTask != null)
        {
            await service.ExecuteTask;
        }
        await service.StopAsync(CancellationToken.None);

        logger.Received().Info("[License] Offline mode - background refresh disabled.");
        await activationService.DidNotReceive().RefreshAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(0, false)]
    public async Task ExecuteAsync_Starts_Refresh_Schedule_In_Online_Mode_And_Stops_Cleanly(int refreshMinutes, bool withLogger)
    {
        ILicenseActivationService activationService = Substitute.For<ILicenseActivationService>();
        LicenseStateNotifier notifier = new();
        IMLog<LicenseRefreshHostedService>? logger = withLogger
            ? Substitute.For<IMLog<LicenseRefreshHostedService>>()
            : null;
        TaskCompletionSource loggedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (logger is not null)
        {
            logger
                .When(x => x.Info(
                    "[License] Background refresh enabled. Interval: {Interval}",
                    Arg.Any<object?[]>()))
                .Do(_ => loggedSignal.TrySetResult());
        }

        LicenseConfigs configs = new()
        {
            Mode = LicenseMode.Online,
            Online = new OnlineLicenseConfigs
            {
                Endpoint = "https://license.example",
                RefreshMinutes = refreshMinutes
            }
        };

        LicenseRefreshHostedService service = new(activationService, configs, notifier, logger);
        await service.StartAsync(CancellationToken.None);

        if (withLogger)
        {
            await loggedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        else if (service.ExecuteTask is not null)
        {
            await Task.WhenAny(service.ExecuteTask, Task.Delay(50));
        }

        await service.StopAsync(CancellationToken.None);

        if (withLogger)
        {
            logger!.Received().Info(
                "[License] Background refresh enabled. Interval: {Interval}",
                TimeSpan.FromMinutes(refreshMinutes));
        }
    }
}
