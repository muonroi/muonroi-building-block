using Microsoft.Extensions.Hosting;

namespace ExternalVendor.Logging;

internal sealed class LogBackgroundProcessor : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
