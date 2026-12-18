using FluentAssertions;
using Muonroi.Caching.Abstractions.Distributed;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Abstractions;
using Muonroi.RuleEngine.Abstractions;
using NSubstitute;

namespace Muonroi.AuthZ.Tests;

public class RuleRowFilterTests
{
    private static IRuleRowFilter<string> CreateFilter(
        IMRuleOrchestrator<RowFilterContext<string>> orchestrator,
        bool includeLogger = true)
    {
        ServiceCollection services = [];
        services.AddSingleton(Substitute.For<IMCacheService>());
        services.AddSingleton(orchestrator);

        if (includeLogger)
        {
            services.AddSingleton(typeof(IMLog<>), typeof(NullMLog<>));
        }

        services.AddMAuthorizationRuleEngine();

        ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IRuleRowFilter<string>>();
    }

    [Fact]
    public async Task ApplyAsync_WhenContextIsNull_ThrowsMArgumentException()
    {
        IMRuleOrchestrator<RowFilterContext<string>> orchestrator = Substitute.For<IMRuleOrchestrator<RowFilterContext<string>>>();
        IRuleRowFilter<string> filter = CreateFilter(orchestrator);

        Func<Task> act = () => filter.ApplyAsync(null!);

        await act.Should().ThrowAsync<MArgumentException>();
    }

    [Fact]
    public async Task ApplyAsync_WhenOrchestratorSucceeds_ReturnsFilteredQuery()
    {
        IMRuleOrchestrator<RowFilterContext<string>> orchestrator = Substitute.For<IMRuleOrchestrator<RowFilterContext<string>>>();
        orchestrator.ExecuteAsync(Arg.Any<RowFilterContext<string>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                RowFilterContext<string> ctx = callInfo.Arg<RowFilterContext<string>>();
                ctx.Query = ctx.Query.Where(item => item.StartsWith(ctx.TenantId, StringComparison.Ordinal));
                return Task.FromResult(OrchestratorResult.Success(
                    ExecutionMode.AllOrNothing,
                    new FactBag(),
                    new Dictionary<string, RuleResult>()));
            });

        IRuleRowFilter<string> filter = CreateFilter(orchestrator);
        RowFilterContext<string> context = new()
        {
            UserId = "u-1",
            TenantId = "t1:",
            Roles = ["member"],
            Query = new[] { "t1:order-1", "t2:order-2", "t1:order-3" }.AsQueryable()
        };

        IQueryable<string> filtered = await filter.ApplyAsync(context);

        filtered.ToList().Should().BeEquivalentTo(["t1:order-1", "t1:order-3"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyAsync_WhenOrchestratorFailsWithErrors_ReturnsEmptyQueryable(bool withLogger)
    {
        IMRuleOrchestrator<RowFilterContext<string>> orchestrator = Substitute.For<IMRuleOrchestrator<RowFilterContext<string>>>();
        orchestrator.ExecuteAsync(Arg.Any<RowFilterContext<string>>(), Arg.Any<CancellationToken>())
            .Returns(OrchestratorResult.Failure(
                ExecutionMode.AllOrNothing,
                new FactBag(),
                new Dictionary<string, RuleResult>(),
                ["Row policy denied"],
                []));

        IRuleRowFilter<string> filter = CreateFilter(orchestrator, includeLogger: withLogger);
        RowFilterContext<string> context = new()
        {
            UserId = "u-2",
            Query = new[] { "item-1", "item-2" }.AsQueryable()
        };

        IQueryable<string> filtered = await filter.ApplyAsync(context);

        filtered.Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyAsync_WhenOrchestratorFailsWithoutErrors_ReturnsEmptyQueryable()
    {
        IMRuleOrchestrator<RowFilterContext<string>> orchestrator = Substitute.For<IMRuleOrchestrator<RowFilterContext<string>>>();
        orchestrator.ExecuteAsync(Arg.Any<RowFilterContext<string>>(), Arg.Any<CancellationToken>())
            .Returns(OrchestratorResult.Failure(
                ExecutionMode.AllOrNothing,
                new FactBag(),
                new Dictionary<string, RuleResult>(),
                [],
                []));

        IRuleRowFilter<string> filter = CreateFilter(orchestrator, includeLogger: true);
        RowFilterContext<string> context = new()
        {
            UserId = "u-3",
            Query = new[] { "item-1" }.AsQueryable()
        };

        IQueryable<string> filtered = await filter.ApplyAsync(context);

        filtered.Should().BeEmpty();
    }
}
