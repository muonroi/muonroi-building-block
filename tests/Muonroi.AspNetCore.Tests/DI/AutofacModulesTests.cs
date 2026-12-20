using Autofac;
using Muonroi.AspNetCore.DI.Autofac;
using Muonroi.Http.Http;
using Muonroi.Mediator.Behaviours;

namespace Muonroi.AspNetCore.Tests.DI;

public sealed class AutofacModulesTests
{
    [Fact]
    public void AuthContextModule_RegistersAndResolvesHandlersAndContexts()
    {
        ContainerBuilder builder = new();
        IMLog<AuthenticateHeaderHandler> logger = Substitute.For<IMLog<AuthenticateHeaderHandler>>();
        IConfiguration configuration = new ConfigurationBuilder().Build();
        IAuthenticateInfoContext authContext = Substitute.For<IAuthenticateInfoContext>();
        IAuthContextFactory factory = Substitute.For<IAuthContextFactory>();
        factory.Create().Returns(authContext);

        builder.RegisterInstance(logger).As<IMLog<AuthenticateHeaderHandler>>();
        builder.RegisterInstance(configuration).As<IConfiguration>();
        builder.RegisterInstance(factory).As<IAuthContextFactory>();
        builder.RegisterModule(new AuthContextModule());

        using IContainer container = builder.Build();
        using ILifetimeScope scope = container.BeginLifetimeScope();

        IAuthenticateInfoContext resolvedAuth = scope.Resolve<IAuthenticateInfoContext>();
        ICurrentUserContext resolvedCurrentUser = scope.Resolve<ICurrentUserContext>();
        AuthenticateHeaderHandler handler = scope.Resolve<AuthenticateHeaderHandler>();

        resolvedAuth.Should().BeSameAs(authContext);
        resolvedCurrentUser.Should().BeSameAs(authContext);
        handler.Should().NotBeNull();
        handler.Configuration.Should().BeSameAs(configuration);
        factory.Received(1).Create();
    }

    [Fact]
    public void MediatorModule_RegistersMediatorAndPipelineBehaviors()
    {
        ContainerBuilder builder = new();
        builder.RegisterInstance<Muonroi.Mediator.Mediator.ServiceFactory>(_ => null!);
        builder.RegisterInstance(Substitute.For<IMLog<LoggingBehavior<SampleRequest, string>>>())
            .As<IMLog<LoggingBehavior<SampleRequest, string>>>();
        builder.RegisterModule(new MediatorModule());

        using IContainer container = builder.Build();

        IMediator mediator = container.Resolve<IMediator>();
        IEnumerable<IPipelineBehavior<SampleRequest, string>> behaviors =
            container.Resolve<IEnumerable<IPipelineBehavior<SampleRequest, string>>>();

        mediator.Should().NotBeNull();
        behaviors.Select(b => b.GetType().GetGenericTypeDefinition())
            .Should()
            .Contain(typeof(ValidationBehavior<,>))
            .And.Contain(typeof(LoggingBehavior<,>));
    }

    public sealed class SampleRequest : IRequest<string> { }
}
