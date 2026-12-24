namespace Muonroi.Mediator.SourceGenerators;

/// <summary>
/// Roslyn incremental source generator that discovers concrete CQRS handler, notification handler,
/// stream handler, pre-processor, post-processor, and exception handler classes at compile time and emits
/// <c>Muonroi.Mediator.Generated.GeneratedMediatorExtensions.AddGeneratedMediator</c> alongside a
/// reflection-free <c>GeneratedMediatorDispatcher</c> implementing <c>IMediatorDispatcher</c> for full NativeAOT compatibility.
/// </summary>
[Generator]
public sealed class MediatorDispatcherGenerator : IIncrementalGenerator
{
    private const string MediatorDispatcherMetadataName = "Muonroi.Mediator.Mediator.IMediatorDispatcher";
    private const string MediatorInterfacesNamespace = "Muonroi.Mediator.Mediator.Interfaces";

    private const string RequestHandler2MetadataName = "IRequestHandler`2";
    private const string RequestHandler1MetadataName = "IRequestHandler`1";
    private const string NotificationHandlerMetadataName = "INotificationHandler`1";
    private const string StreamHandlerMetadataName = "IStreamRequestHandler`2";
    private const string PreProcessorMetadataName = "IRequestPreProcessor`1";
    private const string PostProcessorMetadataName = "IRequestPostProcessor`2";
    private const string ExceptionHandlerMetadataName = "IRequestExceptionHandler`3";

    private static readonly SymbolDisplayFormat FullyQualifiedFormat = SymbolDisplayFormat.FullyQualifiedFormat;

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValueProvider<bool> hasMediatorCore = context.CompilationProvider
            .Select(static (compilation, _) =>
                compilation.GetTypeByMetadataName(MediatorDispatcherMetadataName) is not null);

        IncrementalValuesProvider<HandlerRegistration> discovered = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => IsCandidateTypeDeclaration(node),
                transform: static (ctx, ct) => DiscoverHandlers(ctx, ct))
            .SelectMany(static (entries, _) => entries);

        IncrementalValueProvider<(bool Left, ImmutableArray<HandlerRegistration> Right)> combined =
            hasMediatorCore.Combine(discovered.Collect());

        context.RegisterSourceOutput(combined, static (spc, data) =>
        {
            if (!data.Left)
            {
                return;
            }

            string source = EmitGeneratedSource(data.Right);
            spc.AddSource("GeneratedMediatorExtensions.g.cs", SourceText.From(source, Encoding.UTF8));
        });
    }

    private static bool IsCandidateTypeDeclaration(SyntaxNode node)
    {
        return node is ClassDeclarationSyntax { BaseList.Types.Count: > 0 }
            or RecordDeclarationSyntax { BaseList.Types.Count: > 0 };
    }

    private static ImmutableArray<HandlerRegistration> DiscoverHandlers(
        GeneratorSyntaxContext ctx,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is not INamedTypeSymbol symbol)
        {
            return ImmutableArray<HandlerRegistration>.Empty;
        }

        if (symbol.TypeKind != TypeKind.Class
            || symbol.IsAbstract
            || symbol.IsGenericType
            || symbol.TypeParameters.Length > 0
            || !IsAccessibleFromAssembly(symbol))
        {
            return ImmutableArray<HandlerRegistration>.Empty;
        }

        string implType = symbol.ToDisplayString(FullyQualifiedFormat);
        ImmutableArray<HandlerRegistration>.Builder? builder = null;

        foreach (INamedTypeSymbol iface in symbol.AllInterfaces)
        {
            if (!iface.IsGenericType)
            {
                continue;
            }

            INamedTypeSymbol original = iface.OriginalDefinition;
            string? ns = original.ContainingNamespace?.ToDisplayString();
            if (!string.Equals(ns, MediatorInterfacesNamespace, StringComparison.Ordinal))
            {
                continue;
            }

            string metadataName = original.MetadataName;

            if (string.Equals(metadataName, RequestHandler2MetadataName, StringComparison.Ordinal)
                && iface.TypeArguments.Length == 2
                && IsAccessibleFromAssembly(iface.TypeArguments[0])
                && IsAccessibleFromAssembly(iface.TypeArguments[1]))
            {
                string reqType = iface.TypeArguments[0].ToDisplayString(FullyQualifiedFormat);
                string resType = iface.TypeArguments[1].ToDisplayString(FullyQualifiedFormat);
                builder ??= ImmutableArray.CreateBuilder<HandlerRegistration>();
                builder.Add(new HandlerRegistration(
                    HandlerKind.RequestHandler,
                    iface.ToDisplayString(FullyQualifiedFormat),
                    implType,
                    reqType,
                    resType,
                    string.Empty));
            }
            else if (string.Equals(metadataName, RequestHandler1MetadataName, StringComparison.Ordinal)
                && iface.TypeArguments.Length == 1
                && IsAccessibleFromAssembly(iface.TypeArguments[0]))
            {
                string reqType = iface.TypeArguments[0].ToDisplayString(FullyQualifiedFormat);
                builder ??= ImmutableArray.CreateBuilder<HandlerRegistration>();
                builder.Add(new HandlerRegistration(
                    HandlerKind.VoidRequestHandlerInterface,
                    iface.ToDisplayString(FullyQualifiedFormat),
                    implType,
                    reqType,
                    "global::Muonroi.Mediator.Mediator.Unit",
                    string.Empty));
            }
            else if (string.Equals(metadataName, NotificationHandlerMetadataName, StringComparison.Ordinal)
                && iface.TypeArguments.Length == 1
                && IsAccessibleFromAssembly(iface.TypeArguments[0]))
            {
                string notifType = iface.TypeArguments[0].ToDisplayString(FullyQualifiedFormat);
                builder ??= ImmutableArray.CreateBuilder<HandlerRegistration>();
                builder.Add(new HandlerRegistration(
                    HandlerKind.NotificationHandler,
                    iface.ToDisplayString(FullyQualifiedFormat),
                    implType,
                    notifType,
                    string.Empty,
                    string.Empty));
            }
            else if (string.Equals(metadataName, StreamHandlerMetadataName, StringComparison.Ordinal)
                && iface.TypeArguments.Length == 2
                && IsAccessibleFromAssembly(iface.TypeArguments[0])
                && IsAccessibleFromAssembly(iface.TypeArguments[1]))
            {
                string reqType = iface.TypeArguments[0].ToDisplayString(FullyQualifiedFormat);
                string resType = iface.TypeArguments[1].ToDisplayString(FullyQualifiedFormat);
                builder ??= ImmutableArray.CreateBuilder<HandlerRegistration>();
                builder.Add(new HandlerRegistration(
                    HandlerKind.StreamHandler,
                    iface.ToDisplayString(FullyQualifiedFormat),
                    implType,
                    reqType,
                    resType,
                    string.Empty));
            }
            else if (string.Equals(metadataName, PreProcessorMetadataName, StringComparison.Ordinal)
                && iface.TypeArguments.Length == 1
                && IsAccessibleFromAssembly(iface.TypeArguments[0]))
            {
                string reqType = iface.TypeArguments[0].ToDisplayString(FullyQualifiedFormat);
                builder ??= ImmutableArray.CreateBuilder<HandlerRegistration>();
                builder.Add(new HandlerRegistration(
                    HandlerKind.PreProcessor,
                    iface.ToDisplayString(FullyQualifiedFormat),
                    implType,
                    reqType,
                    string.Empty,
                    string.Empty));
            }
            else if (string.Equals(metadataName, PostProcessorMetadataName, StringComparison.Ordinal)
                && iface.TypeArguments.Length == 2
                && IsAccessibleFromAssembly(iface.TypeArguments[0])
                && IsAccessibleFromAssembly(iface.TypeArguments[1]))
            {
                string reqType = iface.TypeArguments[0].ToDisplayString(FullyQualifiedFormat);
                string resType = iface.TypeArguments[1].ToDisplayString(FullyQualifiedFormat);
                builder ??= ImmutableArray.CreateBuilder<HandlerRegistration>();
                builder.Add(new HandlerRegistration(
                    HandlerKind.PostProcessor,
                    iface.ToDisplayString(FullyQualifiedFormat),
                    implType,
                    reqType,
                    resType,
                    string.Empty));
            }
            else if (string.Equals(metadataName, ExceptionHandlerMetadataName, StringComparison.Ordinal)
                && iface.TypeArguments.Length == 3
                && IsAccessibleFromAssembly(iface.TypeArguments[0])
                && IsAccessibleFromAssembly(iface.TypeArguments[1])
                && IsAccessibleFromAssembly(iface.TypeArguments[2]))
            {
                string reqType = iface.TypeArguments[0].ToDisplayString(FullyQualifiedFormat);
                string resType = iface.TypeArguments[1].ToDisplayString(FullyQualifiedFormat);
                string exType = iface.TypeArguments[2].ToDisplayString(FullyQualifiedFormat);
                builder ??= ImmutableArray.CreateBuilder<HandlerRegistration>();
                builder.Add(new HandlerRegistration(
                    HandlerKind.ExceptionHandler,
                    iface.ToDisplayString(FullyQualifiedFormat),
                    implType,
                    reqType,
                    resType,
                    exType));
            }
        }

        return builder is null ? ImmutableArray<HandlerRegistration>.Empty : builder.ToImmutable();
    }

    private static bool IsAccessibleFromAssembly(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol arrayType)
        {
            return IsAccessibleFromAssembly(arrayType.ElementType);
        }

        if (type is IDynamicTypeSymbol)
        {
            return true;
        }

        if (type is ITypeParameterSymbol or IPointerTypeSymbol or IFunctionPointerTypeSymbol)
        {
            return false;
        }

        if (type is INamedTypeSymbol named)
        {
            if (named.IsFileLocal)
            {
                return false;
            }

            if (named.DeclaredAccessibility != Accessibility.Public
                && named.DeclaredAccessibility != Accessibility.Internal
                && named.DeclaredAccessibility != Accessibility.ProtectedOrInternal)
            {
                return false;
            }

            if (named.ContainingType is not null && !IsAccessibleFromAssembly(named.ContainingType))
            {
                return false;
            }

            foreach (ITypeSymbol arg in named.TypeArguments)
            {
                if (!IsAccessibleFromAssembly(arg))
                {
                    return false;
                }
            }

            return true;
        }

        return true;
    }

    private static string EmitGeneratedSource(ImmutableArray<HandlerRegistration> rawEntries)
    {
        List<HandlerRegistration> entries = rawEntries
            .Distinct()
            .OrderBy(static e => (int)e.Kind)
            .ThenBy(static e => e.ServiceType, StringComparer.Ordinal)
            .ThenBy(static e => e.ImplementationType, StringComparer.Ordinal)
            .ToList();

        List<(string RequestType, string ResponseType)> requestPairs = entries
            .Where(static e => e.Kind == HandlerKind.RequestHandler)
            .Select(static e => (e.RequestType, e.ResponseType))
            .Distinct()
            .OrderBy(static p => p.RequestType, StringComparer.Ordinal)
            .ThenBy(static p => p.ResponseType, StringComparer.Ordinal)
            .ToList();

        List<string> notificationTypes = entries
            .Where(static e => e.Kind == HandlerKind.NotificationHandler)
            .Select(static e => e.RequestType)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToList();

        List<(string RequestType, string ResponseType)> streamPairs = entries
            .Where(static e => e.Kind == HandlerKind.StreamHandler)
            .Select(static e => (e.RequestType, e.ResponseType))
            .Distinct()
            .OrderBy(static p => p.RequestType, StringComparer.Ordinal)
            .ThenBy(static p => p.ResponseType, StringComparer.Ordinal)
            .ToList();

        HashSet<string> preProcessorRequests = new(
            entries.Where(static e => e.Kind == HandlerKind.PreProcessor).Select(static e => e.RequestType),
            StringComparer.Ordinal);

        HashSet<(string RequestType, string ResponseType)> postProcessorPairs = new(
            entries.Where(static e => e.Kind == HandlerKind.PostProcessor).Select(static e => (e.RequestType, e.ResponseType)));

        HashSet<(string RequestType, string ResponseType)> exceptionHandlerPairs = new(
            entries.Where(static e => e.Kind == HandlerKind.ExceptionHandler).Select(static e => (e.RequestType, e.ResponseType)));

        StringBuilder sb = new(4096);
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Muonroi.Mediator.Generated");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// Compile-time NativeAOT dependency injection registrations generated by <c>Muonroi.Mediator.SourceGenerators</c>.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    public static class GeneratedMediatorExtensions");
        sb.AppendLine("    {");
        sb.AppendLine("        /// <summary>");
        sb.AppendLine("        /// Registers <see cref=\"global::Muonroi.Mediator.Mediator.Interfaces.IMediator\"/>, the reflection-free");
        sb.AppendLine("        /// compile-time <see cref=\"global::Muonroi.Mediator.Mediator.IMediatorDispatcher\"/>, and every discovered");
        sb.AppendLine("        /// handler, pre-processor, post-processor, and exception handler without runtime assembly scanning.");
        sb.AppendLine("        /// </summary>");
        sb.AppendLine("        /// <param name=\"services\">The service collection to configure.</param>");
        sb.AppendLine("        /// <returns>The configured service collection.</returns>");
        sb.AppendLine("        public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddGeneratedMediator(");
        sb.AppendLine("            this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        sb.AppendLine("        {");
        sb.AppendLine("            global::System.ArgumentNullException.ThrowIfNull(services);");
        sb.AppendLine();
        sb.AppendLine("            global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<global::Muonroi.Mediator.Mediator.Interfaces.IMediator, global::Muonroi.Mediator.Mediator.MMediator>(services);");
        sb.AppendLine("            global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<global::Muonroi.Mediator.Mediator.ServiceFactory>(services, static sp => new global::Muonroi.Mediator.Mediator.ServiceFactory(sp.GetService));");
        sb.AppendLine("            global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<global::Muonroi.Mediator.Mediator.Context.IRequestContextBag, global::Muonroi.Mediator.Mediator.Context.MRequestContextBag>(services);");
        sb.AppendLine("            global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<global::Muonroi.Mediator.Mediator.IMediatorDispatcher, GeneratedMediatorDispatcher>(services);");

        if (entries.Count > 0)
        {
            sb.AppendLine();
            foreach (HandlerRegistration entry in entries)
            {
                sb.Append("            global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddTransient<")
                  .Append(entry.ServiceType)
                  .Append(", ")
                  .Append(entry.ImplementationType)
                  .AppendLine(">(services);");
            }
        }

        // Register closed-generic AOT-safe pipeline behaviors for requests that have discovered
        // exception handlers, pre-processors, or post-processors (outermost -> innermost order).
        bool emittedBehaviorHeader = false;
        foreach ((string reqType, string resType) in requestPairs)
        {
            bool hasEx = exceptionHandlerPairs.Contains((reqType, resType));
            bool hasPre = preProcessorRequests.Contains(reqType);
            bool hasPost = postProcessorPairs.Contains((reqType, resType));

            if (!hasEx && !hasPre && !hasPost)
            {
                continue;
            }

            if (!emittedBehaviorHeader)
            {
                sb.AppendLine();
                emittedBehaviorHeader = true;
            }

            if (hasEx)
            {
                sb.Append("            global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddEnumerable(services, global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Transient<global::Muonroi.Mediator.Mediator.Interfaces.IPipelineBehavior<")
                  .Append(reqType).Append(", ").Append(resType)
                  .Append(">, global::Muonroi.Mediator.Behaviours.MExceptionHandlerBehavior<")
                  .Append(reqType).Append(", ").Append(resType)
                  .AppendLine(">>());");
            }

            if (hasPre)
            {
                sb.Append("            global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddEnumerable(services, global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Transient<global::Muonroi.Mediator.Mediator.Interfaces.IPipelineBehavior<")
                  .Append(reqType).Append(", ").Append(resType)
                  .Append(">, global::Muonroi.Mediator.Behaviours.MPreProcessorBehavior<")
                  .Append(reqType).Append(", ").Append(resType)
                  .AppendLine(">>());");
            }

            if (hasPost)
            {
                sb.Append("            global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddEnumerable(services, global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Transient<global::Muonroi.Mediator.Mediator.Interfaces.IPipelineBehavior<")
                  .Append(reqType).Append(", ").Append(resType)
                  .Append(">, global::Muonroi.Mediator.Behaviours.MPostProcessorBehavior<")
                  .Append(reqType).Append(", ").Append(resType)
                  .AppendLine(">>());");
            }
        }

        sb.AppendLine();
        sb.AppendLine("            return services;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// Compile-time generated <see cref=\"global::Muonroi.Mediator.Mediator.IMediatorDispatcher\"/> invoking discovered handlers");
        sb.AppendLine("    /// and pipeline behaviors directly without <c>Type.MakeGenericType</c> reflection.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    internal sealed class GeneratedMediatorDispatcher : global::Muonroi.Mediator.Mediator.IMediatorDispatcher");
        sb.AppendLine("    {");

        // TrySend
        sb.AppendLine("        public bool TrySend<TResponse>(");
        sb.AppendLine("            global::Muonroi.Mediator.Mediator.Interfaces.IRequest<TResponse> request,");
        sb.AppendLine("            global::Muonroi.Mediator.Mediator.ServiceFactory serviceFactory,");
        sb.AppendLine("            global::System.Threading.CancellationToken cancellationToken,");
        sb.AppendLine("            out global::System.Threading.Tasks.Task<TResponse> result)");
        sb.AppendLine("        {");
        if (requestPairs.Count > 0)
        {
            sb.AppendLine("            global::System.Type runtimeType = request.GetType();");
            for (int i = 0; i < requestPairs.Count; i++)
            {
                (string reqType, string resType) = requestPairs[i];
                sb.Append("            if (runtimeType == typeof(").Append(reqType).Append(") && typeof(TResponse) == typeof(").Append(resType).AppendLine("))");
                sb.AppendLine("            {");
                sb.Append("                result = (global::System.Threading.Tasks.Task<TResponse>)(object)DispatchRequestAsync<")
                  .Append(reqType).Append(", ").Append(resType)
                  .Append(">((").Append(reqType).AppendLine(")(object)request, serviceFactory, cancellationToken);");
                sb.AppendLine("                return true;");
                sb.AppendLine("            }");
                sb.AppendLine();
            }
        }
        sb.AppendLine("            result = default!;");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();

        // TryPublish
        sb.AppendLine("        public bool TryPublish(");
        sb.AppendLine("            global::Muonroi.Mediator.Mediator.Interfaces.INotification notification,");
        sb.AppendLine("            global::Muonroi.Mediator.Mediator.ServiceFactory serviceFactory,");
        sb.AppendLine("            global::Muonroi.Mediator.Mediator.Interfaces.MNotificationStrategy strategy,");
        sb.AppendLine("            global::System.Threading.CancellationToken cancellationToken,");
        sb.AppendLine("            out global::System.Threading.Tasks.Task result)");
        sb.AppendLine("        {");
        if (notificationTypes.Count > 0)
        {
            sb.AppendLine("            global::System.Type runtimeType = notification.GetType();");
            for (int i = 0; i < notificationTypes.Count; i++)
            {
                string notifType = notificationTypes[i];
                sb.Append("            if (runtimeType == typeof(").Append(notifType).AppendLine("))");
                sb.AppendLine("            {");
                sb.Append("                result = DispatchNotificationAsync<").Append(notifType)
                  .Append(">((").Append(notifType).AppendLine(")notification, serviceFactory, strategy, cancellationToken);");
                sb.AppendLine("                return true;");
                sb.AppendLine("            }");
                sb.AppendLine();
            }
        }
        sb.AppendLine("            result = default!;");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();

        // TryCreateStream
        sb.AppendLine("        public bool TryCreateStream<TResponse>(");
        sb.AppendLine("            global::Muonroi.Mediator.Mediator.Interfaces.IStreamRequest<TResponse> request,");
        sb.AppendLine("            global::Muonroi.Mediator.Mediator.ServiceFactory serviceFactory,");
        sb.AppendLine("            global::System.Threading.CancellationToken cancellationToken,");
        sb.AppendLine("            out global::System.Collections.Generic.IAsyncEnumerable<TResponse> result)");
        sb.AppendLine("        {");
        if (streamPairs.Count > 0)
        {
            sb.AppendLine("            global::System.Type runtimeType = request.GetType();");
            for (int i = 0; i < streamPairs.Count; i++)
            {
                (string reqType, string resType) = streamPairs[i];
                sb.Append("            if (runtimeType == typeof(").Append(reqType).Append(") && typeof(TResponse) == typeof(").Append(resType).AppendLine("))");
                sb.AppendLine("            {");
                sb.Append("                result = (global::System.Collections.Generic.IAsyncEnumerable<TResponse>)(object)DispatchStreamAsync<")
                  .Append(reqType).Append(", ").Append(resType)
                  .Append(">((").Append(reqType).AppendLine(")(object)request, serviceFactory, cancellationToken);");
                sb.AppendLine("                return true;");
                sb.AppendLine("            }");
                sb.AppendLine();
            }
        }
        sb.AppendLine("            result = default!;");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");

        if (requestPairs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("        private static async global::System.Threading.Tasks.Task<TResponse> DispatchRequestAsync<TRequest, TResponse>(");
            sb.AppendLine("            TRequest request,");
            sb.AppendLine("            global::Muonroi.Mediator.Mediator.ServiceFactory serviceFactory,");
            sb.AppendLine("            global::System.Threading.CancellationToken cancellationToken)");
            sb.AppendLine("            where TRequest : global::Muonroi.Mediator.Mediator.Interfaces.IRequest<TResponse>");
            sb.AppendLine("        {");
            sb.AppendLine("            var handler = serviceFactory(typeof(global::Muonroi.Mediator.Mediator.Interfaces.IRequestHandler<TRequest, TResponse>))");
            sb.AppendLine("                as global::Muonroi.Mediator.Mediator.Interfaces.IRequestHandler<TRequest, TResponse>");
            sb.AppendLine("                ?? throw new global::System.InvalidOperationException(");
            sb.AppendLine("                    $\"No handler registered for request type '{typeof(TRequest).FullName}'. Register an IRequestHandler<{typeof(TRequest).Name},{typeof(TResponse).Name}> in DI.\");");
            sb.AppendLine();
            sb.AppendLine("            global::Muonroi.Mediator.Mediator.Interfaces.RequestHandlerDelegate<TResponse> handlerDelegate =");
            sb.AppendLine("                () => handler.Handle(request, cancellationToken);");
            sb.AppendLine();
            sb.AppendLine("            if (serviceFactory(typeof(global::System.Collections.Generic.IEnumerable<global::Muonroi.Mediator.Mediator.Interfaces.IPipelineBehavior<TRequest, TResponse>>))");
            sb.AppendLine("                is global::System.Collections.Generic.IEnumerable<global::Muonroi.Mediator.Mediator.Interfaces.IPipelineBehavior<TRequest, TResponse>> behaviors)");
            sb.AppendLine("            {");
            sb.AppendLine("                foreach (var behavior in global::System.Linq.Enumerable.Reverse(behaviors))");
            sb.AppendLine("                {");
            sb.AppendLine("                    var next = handlerDelegate;");
            sb.AppendLine("                    handlerDelegate = () => behavior.Handle(request, next, cancellationToken);");
            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine();
            sb.AppendLine("            return await handlerDelegate().ConfigureAwait(false);");
            sb.AppendLine("        }");
        }

        if (notificationTypes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("        private static async global::System.Threading.Tasks.Task DispatchNotificationAsync<TNotification>(");
            sb.AppendLine("            TNotification notification,");
            sb.AppendLine("            global::Muonroi.Mediator.Mediator.ServiceFactory serviceFactory,");
            sb.AppendLine("            global::Muonroi.Mediator.Mediator.Interfaces.MNotificationStrategy strategy,");
            sb.AppendLine("            global::System.Threading.CancellationToken cancellationToken)");
            sb.AppendLine("            where TNotification : global::Muonroi.Mediator.Mediator.Interfaces.INotification");
            sb.AppendLine("        {");
            sb.AppendLine("            if (serviceFactory(typeof(global::System.Collections.Generic.IEnumerable<global::Muonroi.Mediator.Mediator.Interfaces.INotificationHandler<TNotification>>))");
            sb.AppendLine("                is not global::System.Collections.Generic.IEnumerable<global::Muonroi.Mediator.Mediator.Interfaces.INotificationHandler<TNotification>> handlers)");
            sb.AppendLine("            {");
            sb.AppendLine("                return;");
            sb.AppendLine("            }");
            sb.AppendLine();
            sb.AppendLine("            var handlerArray = global::System.Linq.Enumerable.ToArray(handlers);");
            sb.AppendLine("            switch (strategy)");
            sb.AppendLine("            {");
            sb.AppendLine("                case global::Muonroi.Mediator.Mediator.Interfaces.MNotificationStrategy.Sequential:");
            sb.AppendLine("                    foreach (var h in handlerArray)");
            sb.AppendLine("                    {");
            sb.AppendLine("                        await h.Handle(notification, cancellationToken).ConfigureAwait(false);");
            sb.AppendLine("                    }");
            sb.AppendLine("                    break;");
            sb.AppendLine();
            sb.AppendLine("                case global::Muonroi.Mediator.Mediator.Interfaces.MNotificationStrategy.ParallelWaitAll:");
            sb.AppendLine("                    await global::System.Threading.Tasks.Task.WhenAll(");
            sb.AppendLine("                        global::System.Linq.Enumerable.Select(handlerArray, h => h.Handle(notification, cancellationToken))).ConfigureAwait(false);");
            sb.AppendLine("                    break;");
            sb.AppendLine();
            sb.AppendLine("                case global::Muonroi.Mediator.Mediator.Interfaces.MNotificationStrategy.ParallelNoWait:");
            sb.AppendLine("                    foreach (var h in handlerArray)");
            sb.AppendLine("                    {");
            sb.AppendLine("                        _ = global::System.Threading.Tasks.Task.Run(() => h.Handle(notification, cancellationToken), cancellationToken);");
            sb.AppendLine("                    }");
            sb.AppendLine("                    break;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
        }

        if (streamPairs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("        private static async global::System.Collections.Generic.IAsyncEnumerable<TResponse> DispatchStreamAsync<TRequest, TResponse>(");
            sb.AppendLine("            TRequest request,");
            sb.AppendLine("            global::Muonroi.Mediator.Mediator.ServiceFactory serviceFactory,");
            sb.AppendLine("            [global::System.Runtime.CompilerServices.EnumeratorCancellation] global::System.Threading.CancellationToken cancellationToken)");
            sb.AppendLine("            where TRequest : global::Muonroi.Mediator.Mediator.Interfaces.IStreamRequest<TResponse>");
            sb.AppendLine("        {");
            sb.AppendLine("            if (serviceFactory(typeof(global::Muonroi.Mediator.Mediator.Interfaces.IStreamRequestHandler<TRequest, TResponse>))");
            sb.AppendLine("                is not global::Muonroi.Mediator.Mediator.Interfaces.IStreamRequestHandler<TRequest, TResponse> handler)");
            sb.AppendLine("            {");
            sb.AppendLine("                yield break;");
            sb.AppendLine("            }");
            sb.AppendLine();
            sb.AppendLine("            await foreach (var item in global::System.Threading.Tasks.TaskAsyncEnumerableExtensions.WithCancellation(handler.Handle(request, cancellationToken), cancellationToken))");
            sb.AppendLine("            {");
            sb.AppendLine("                yield return item;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }

    private enum HandlerKind
    {
        RequestHandler = 0,
        VoidRequestHandlerInterface = 1,
        NotificationHandler = 2,
        StreamHandler = 3,
        PreProcessor = 4,
        PostProcessor = 5,
        ExceptionHandler = 6
    }

    private sealed record HandlerRegistration(
        HandlerKind Kind,
        string ServiceType,
        string ImplementationType,
        string RequestType,
        string ResponseType,
        string ExceptionType);
}
