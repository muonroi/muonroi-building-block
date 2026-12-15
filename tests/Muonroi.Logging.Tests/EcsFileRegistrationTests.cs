namespace Muonroi.Logging.Tests;

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Queueing;
using Muonroi.Logging.Tests.Support;
using Xunit;

public sealed class EcsFileRegistrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlog-ecsreg-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void AddMuonroiEcsFile_AfterAsyncLogging_ResolvesRequiredSink()
    {
        var (sp, _) = TestLogging.Build(async: true,
            after: s => s.AddLogging(b => b.AddMuonroiEcsFile(o => o.Directory = _dir)));

        IMLogRequiredSink sink = sp.GetRequiredService<IMLogRequiredSink>();

        Assert.IsType<MEcsFileSink>(sink);
        Assert.Same(sink, sp.GetRequiredService<MEcsFileSink>());
        Assert.Single(sp.GetServices<IHostedService>().OfType<LogBackgroundProcessor>());
        Assert.False(Directory.Exists(_dir), "the sink must not touch files before the first record");
    }

    [Fact]
    public void AddMuonroiEcsFile_InSyncMode_Throws()
    {
        var ex = Assert.Throws<MConfigurationException>(() =>
            TestLogging.Build(async: false, after: s => s.AddLogging(b => b.AddMuonroiEcsFile())));

        Assert.Equal("AddMuonroiEcsFile needs AddMuonroiLogging(useAsyncQueue: true) to be called first.", ex.Message);
    }

    [Fact]
    public void AddMuonroiEcsFile_BeforeAddMuonroiLogging_Throws()
    {
        var services = new ServiceCollection();

        Assert.Throws<MConfigurationException>(() => services.AddLogging(b => b.AddMuonroiEcsFile()));
    }
}
