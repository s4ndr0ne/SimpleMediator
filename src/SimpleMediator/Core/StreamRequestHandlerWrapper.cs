using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Configuration;
using SimpleMediator.Infrastructure;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Core;

internal abstract class StreamRequestHandlerWrapper<TResponse>
{
    public abstract IAsyncEnumerable<TResponse> Handle(object request, IServiceProvider serviceProvider, CancellationToken cancellationToken);
}

internal sealed class StreamRequestHandlerWrapperImpl<TRequest, TResponse> : StreamRequestHandlerWrapper<TResponse>
    where TRequest : IStreamRequest<TResponse>
{
    private readonly MediatorConfiguration? _configuration;
    private readonly BehaviorOrderCache _behaviorOrder = new();
    private int _handlerResolutionState;
    private volatile int _behaviorState;

    public StreamRequestHandlerWrapperImpl()
    {
    }

    public StreamRequestHandlerWrapperImpl(MediatorConfiguration? configuration)
    {
        _configuration = configuration;
    }

    public override IAsyncEnumerable<TResponse> Handle(object request, IServiceProvider serviceProvider, CancellationToken cancellationToken)
    {
        var typedRequest = (TRequest)request;
        var configuration = _configuration ?? serviceProvider.GetService<MediatorConfiguration>();
        var handlerLease = StreamRequestHandlerResolver.Resolve<TRequest, TResponse>(
            serviceProvider,
            configuration,
            ref _handlerResolutionState);

        IReadOnlyList<IStreamPipelineBehavior<TRequest, TResponse>> behaviorList = Array.Empty<IStreamPipelineBehavior<TRequest, TResponse>>();
        if (_behaviorState != 1)
        {
            var behaviors = serviceProvider.GetServices<IStreamPipelineBehavior<TRequest, TResponse>>();
            behaviorList = behaviors as IReadOnlyList<IStreamPipelineBehavior<TRequest, TResponse>>
                           ?? behaviors.ToArray();
            if (_behaviorState == 0)
            {
                _behaviorState = behaviorList.Count == 0 ? 1 : 2;
            }
        }

#if !NETSTANDARD2_0
        if (configuration is { EnableTelemetry: true } && SimpleMediatorDiagnostics.HasTelemetryListeners())
        {
            return HandleWithTelemetry(typedRequest, serviceProvider, handlerLease, behaviorList, cancellationToken);
        }
#endif

        return IterateStreamAsync(typedRequest, serviceProvider, handlerLease, behaviorList, cancellationToken);
    }

#if !NETSTANDARD2_0
    // Separate method so the tracing closure is only allocated when telemetry is active; capturing
    // the stream state in Handle would hoist its locals into a display class allocated per call.
    private IAsyncEnumerable<TResponse> HandleWithTelemetry(
        TRequest typedRequest,
        IServiceProvider serviceProvider,
        StreamRequestHandlerResolver.StreamHandlerLease<TRequest, TResponse> handlerLease,
        IReadOnlyList<IStreamPipelineBehavior<TRequest, TResponse>> behaviorList,
        CancellationToken cancellationToken)
        => SimpleMediatorDiagnostics.TraceStreamAsync<TRequest, TResponse>(
            effectiveToken => ExecuteCore(typedRequest, serviceProvider, handlerLease, behaviorList, effectiveToken),
            cancellationToken);
#endif

    private IAsyncEnumerable<TResponse> ExecuteCore(
        TRequest typedRequest,
        IServiceProvider serviceProvider,
        StreamRequestHandlerResolver.StreamHandlerLease<TRequest, TResponse> handlerLease,
        IReadOnlyList<IStreamPipelineBehavior<TRequest, TResponse>> behaviorList,
        CancellationToken effectiveToken)
    {
        if (!handlerLease.IsDeferredTransient && behaviorList.Count == 0)
        {
            return handlerLease.Handler!.Handle(typedRequest, effectiveToken)
                   ?? throw NullStreamException(handlerLease.Handler);
        }

        return IterateStreamCoreAsync(typedRequest, serviceProvider, handlerLease, behaviorList, effectiveToken);
    }

    private async IAsyncEnumerable<TResponse> IterateStreamAsync(
        TRequest typedRequest,
        IServiceProvider serviceProvider,
        StreamRequestHandlerResolver.StreamHandlerLease<TRequest, TResponse> handlerLease,
        IReadOnlyList<IStreamPipelineBehavior<TRequest, TResponse>> behaviorList,
        CancellationToken createStreamToken,
        [EnumeratorCancellation] CancellationToken enumeratorToken = default)
    {
        var (effectiveToken, linkedCts) = CombineTokens(createStreamToken, enumeratorToken);
        try
        {
            var stream = ExecuteCore(typedRequest, serviceProvider, handlerLease, behaviorList, effectiveToken);
            await foreach (var item in stream.WithCancellation(effectiveToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            linkedCts?.Dispose();
        }
    }

    private async IAsyncEnumerable<TResponse> IterateStreamCoreAsync(
        TRequest typedRequest,
        IServiceProvider serviceProvider,
        StreamRequestHandlerResolver.StreamHandlerLease<TRequest, TResponse> handlerLease,
        IReadOnlyList<IStreamPipelineBehavior<TRequest, TResponse>> behaviorList,
        [EnumeratorCancellation] CancellationToken effectiveToken)
    {
        object? ownedInstance = null;
        try
        {
            IStreamRequestHandler<TRequest, TResponse> handler;
            if (handlerLease.IsDeferredTransient)
            {
                ownedInstance = handlerLease.TransientFactory!(serviceProvider, arguments: null);
                handler = (IStreamRequestHandler<TRequest, TResponse>)ownedInstance;
            }
            else
            {
                handler = handlerLease.Handler!;
            }

            StreamHandlerDelegate<TResponse> aggregate = () =>
                handler.Handle(typedRequest, effectiveToken)
                ?? throw NullStreamException(handler);

            if (behaviorList.Count > 0)
            {
                var order = _behaviorOrder.GetStreamOrder(behaviorList);
                for (var index = 0; index < order.Length; index++)
                {
                    var behavior = behaviorList[order[index]];
                    var next = aggregate;
                    aggregate = () => behavior.Handle(typedRequest, next, effectiveToken)
                                      ?? throw NullStreamException(behavior);
                }
            }

            var stream = aggregate();
            await foreach (var item in stream.WithCancellation(effectiveToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            switch (ownedInstance)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }

    private static (CancellationToken Token, CancellationTokenSource? LinkedCts) CombineTokens(
        CancellationToken first,
        CancellationToken second)
    {
        if (!second.CanBeCanceled || second.Equals(first))
        {
            return (first, null);
        }

        if (!first.CanBeCanceled)
        {
            return (second, null);
        }

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(first, second);
        return (linkedCts.Token, linkedCts);
    }

    private static InvalidOperationException NullStreamException(object source)
        => new($"'{source.GetType().FullName}' returned a null IAsyncEnumerable. Every stream handler and behavior must return a non-null stream.");
}

internal static class StreamRequestHandlerResolver
{
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = ReflectionWrapperFactory.Justification)]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = ReflectionWrapperFactory.Justification)]
    public static StreamHandlerLease<TRequest, TResponse> Resolve<TRequest, TResponse>(
        IServiceProvider serviceProvider,
        MediatorConfiguration? configuration,
        ref int resolutionState)
        where TRequest : IStreamRequest<TResponse>
    {
        if (Volatile.Read(ref resolutionState) == 1)
        {
            var singleHandler = serviceProvider.GetService<IStreamRequestHandler<TRequest, TResponse>>();
            if (singleHandler is not null)
            {
                return new StreamHandlerLease<TRequest, TResponse>(singleHandler);
            }

            Volatile.Write(ref resolutionState, 2);
        }

        IStreamRequestHandler<TRequest, TResponse>? closedHandler = null;
        var closedHandlerCount = 0;
        var candidates = serviceProvider.GetServices<IStreamRequestHandler<TRequest, TResponse>>();
        if (candidates is IReadOnlyList<IStreamRequestHandler<TRequest, TResponse>> candidateList)
        {
            closedHandlerCount = candidateList.Count;
            if (closedHandlerCount > 0)
            {
                closedHandler = candidateList[0];
            }
        }
        else
        {
            foreach (var candidate in candidates)
            {
                closedHandlerCount++;
                if (closedHandlerCount == 1)
                {
                    closedHandler = candidate;
                }
            }
        }

        configuration ??= serviceProvider.GetService<MediatorConfiguration>();
        var openMatches = configuration is { CustomOpenGenericRequestHandlers.Count: > 0 }
            ? configuration.ResolveStreamOpenGeneric(typeof(TRequest), typeof(TResponse)).Factories
            : Array.Empty<OpenGenericHandlerFactory>();

        var total = closedHandlerCount + openMatches.Count;

        if (total == 0)
        {
            throw new RequestHandlerResolutionException(
                $"No stream request handler registered for '{typeof(TRequest).FullName}' with response '{typeof(TResponse).FullName}'.",
                isResolutionError: true);
        }

        if (total > 1)
        {
            throw new RequestHandlerResolutionException(
                $"Multiple stream request handlers registered for '{typeof(TRequest).FullName}' with response '{typeof(TResponse).FullName}'. " +
                "A stream request can only have one handler.",
                isResolutionError: true);
        }

        if (Volatile.Read(ref resolutionState) == 0)
        {
            Volatile.Write(ref resolutionState, closedHandlerCount == 1 ? 1 : 2);
        }

        if (closedHandlerCount == 1)
        {
            return new StreamHandlerLease<TRequest, TResponse>(closedHandler!);
        }

        // Exactly one custom-mapped open-generic match: resolve it through the lifetime store
        // that matches the configured lifetime.
        var match = openMatches[0];
        object openGenericHandler;
        bool created;
        switch (match.Lifetime)
        {
            case ServiceLifetime.Singleton:
            {
                var store = serviceProvider.GetRequiredService<OpenGenericSingletonLifetimeStore>();
                openGenericHandler = store.GetOrAdd(
                    (typeof(IStreamRequestHandler<,>), match.ImplementationType, match.RequestType, match.ResponseType),
                    match.Factory,
                    store.RootProvider,
                    out created);
                if (created)
                {
                    OpenGenericHandlerDisposer.TrackOrDispose<SingletonOpenGenericHandlerDisposer>(
                        store.RootProvider,
                        openGenericHandler);
                }

                break;
            }

            case ServiceLifetime.Scoped:
            {
                var store = serviceProvider.GetRequiredService<OpenGenericScopedLifetimeStore>();
                openGenericHandler = store.GetOrAdd(
                    (typeof(IStreamRequestHandler<,>), match.ImplementationType, match.RequestType, match.ResponseType),
                    match.Factory,
                    serviceProvider,
                    out created);
                if (created)
                {
                    OpenGenericHandlerDisposer.TrackOrDispose<ScopedOpenGenericHandlerDisposer>(
                        serviceProvider,
                        openGenericHandler);
                }

                break;
            }

            default:
                return new StreamHandlerLease<TRequest, TResponse>(match.Factory);
        }

        return new StreamHandlerLease<TRequest, TResponse>(
            (IStreamRequestHandler<TRequest, TResponse>)openGenericHandler);
    }

    internal readonly struct StreamHandlerLease<TRequest, TResponse>
        where TRequest : IStreamRequest<TResponse>
    {
        public StreamHandlerLease(IStreamRequestHandler<TRequest, TResponse> handler)
        {
            Handler = handler;
            TransientFactory = null;
        }

        public StreamHandlerLease(ObjectFactory transientFactory)
        {
            Handler = null;
            TransientFactory = transientFactory;
        }

        public IStreamRequestHandler<TRequest, TResponse>? Handler { get; }

        public ObjectFactory? TransientFactory { get; }

        public bool IsDeferredTransient => TransientFactory is not null;
    }
}
