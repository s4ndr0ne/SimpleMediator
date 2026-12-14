using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Configuration;
using SimpleMediator.Infrastructure;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Core;

internal static class RequestHandlerResolver
{
    public static HandlerLease<TRequest, TResponse> Resolve<TRequest, TResponse>(
        IServiceProvider serviceProvider,
        MediatorConfiguration? configuration = null)
        where TRequest : IRequest<TResponse>
    {
        var state = 0;
        return Resolve<TRequest, TResponse>(serviceProvider, configuration, ref state);
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The adapter owns no resources when it wraps a container-owned handler. " +
                        "Custom-mapped adapters are owned and disposed by the lease or lifetime store.")]
    public static HandlerLease<TRequest, TResponse> Resolve<TRequest, TResponse>(
        IServiceProvider serviceProvider,
        MediatorConfiguration? configuration,
        ref int resolutionState)
        where TRequest : IRequest<TResponse>
    {
        // Once the first request for (TRequest, TResponse) has confirmed that the container holds
        // exactly one closed DI handler and zero custom open-generic matches, resolve the single
        // service directly to avoid the T[1] array allocation of GetServices<T>() on every Send.
        var state = Volatile.Read(ref resolutionState);
        if (state == 1)
        {
            var singleHandler = serviceProvider.GetService<IRequestHandler<TRequest, TResponse>>();
            if (singleHandler is not null)
            {
                return new HandlerLease<TRequest, TResponse>(singleHandler);
            }

            // A constrained open-generic registration after the closed/matching handler can cause
            // GetService<T>() to return null while GetServices<T>() succeeds; demote to full path.
            Volatile.Write(ref resolutionState, 2);
        }
        else if (state == 3)
        {
            var singleVtHandler = serviceProvider.GetService<IValueTaskRequestHandler<TRequest, TResponse>>();
            if (singleVtHandler is not null)
            {
                return new HandlerLease<TRequest, TResponse>(new ValueTaskRequestHandlerAdapter<TRequest, TResponse>(singleVtHandler));
            }

            Volatile.Write(ref resolutionState, 2);
        }

        // Avoid materializing the DI result with ToList(). Requests normally have one
        // closed handler, so keeping only the first instance and a count saves a temporary
        // List allocation while preserving the multiple-handler validation. Microsoft DI
        // materializes an array: indexing it directly avoids the boxed array enumerator that
        // a foreach over the IEnumerable interface would allocate on every request. This path
        // covers closed handlers and native-compatible open-generic handlers registered in DI,
        // so lifetime and disposal follow the container. Only custom-mapped open generics fall
        // through to the factory path below.
        IRequestHandler<TRequest, TResponse>? closedHandler = null;
        var closedHandlerCount = 0;
        var candidates = serviceProvider.GetServices<IRequestHandler<TRequest, TResponse>>();
        if (candidates is IReadOnlyList<IRequestHandler<TRequest, TResponse>> candidateList)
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

        var vtCandidates = serviceProvider.GetServices<IValueTaskRequestHandler<TRequest, TResponse>>();
        if (vtCandidates is IReadOnlyList<IValueTaskRequestHandler<TRequest, TResponse>> vtCandidateList)
        {
            if (closedHandlerCount == 0 && vtCandidateList.Count > 0)
            {
                closedHandler = new ValueTaskRequestHandlerAdapter<TRequest, TResponse>(vtCandidateList[0]);
            }
            closedHandlerCount += vtCandidateList.Count;
        }
        else
        {
            foreach (var candidate in vtCandidates)
            {
                closedHandlerCount++;
                if (closedHandlerCount == 1)
                {
                    closedHandler = new ValueTaskRequestHandlerAdapter<TRequest, TResponse>(candidate);
                }
            }
        }

        configuration ??= serviceProvider.GetService<MediatorConfiguration>();
        var openMatches = configuration is { CustomOpenGenericRequestHandlers.Count: > 0 }
            ? ResolveCustomOpenGeneric(configuration, typeof(TRequest), typeof(TResponse))
            : Array.Empty<OpenGenericHandlerFactory>();

        var total = closedHandlerCount + openMatches.Count;

        if (total == 0)
        {
            throw new RequestHandlerResolutionException(
                $"No request handler registered for '{typeof(TRequest).FullName}' with response '{typeof(TResponse).FullName}'.",
                isResolutionError: true);
        }

        if (total > 1)
        {
            throw new RequestHandlerResolutionException(
                $"Multiple request handlers registered for '{typeof(TRequest).FullName}' with response '{typeof(TResponse).FullName}'. " +
                "A request can only have one handler.",
                isResolutionError: true);
        }

        if (Volatile.Read(ref resolutionState) == 0)
        {
            Volatile.Write(ref resolutionState, closedHandlerCount == 1
                ? closedHandler is ValueTaskRequestHandlerAdapter<TRequest, TResponse> ? 3 : 1
                : 2);
        }

        if (closedHandlerCount == 1)
        {
            return new HandlerLease<TRequest, TResponse>(closedHandler!);
        }

        // Exactly one custom-mapped open-generic match: resolve it through the lifetime store
        // that matches the configured lifetime. Transient instances belong to this request and are
        // disposed by the lease; scoped instances belong to the current DI scope; singleton
        // instances are always built from the ROOT provider so a handler can never capture a
        // request scope (see OpenGenericSingletonLifetimeStore).
        var match = openMatches[0];
        object openGenericHandler;
        object? ownedInstance = null;
        bool created;
        switch (match.Lifetime)
        {
            case ServiceLifetime.Singleton:
            {
                var store = serviceProvider.GetRequiredService<OpenGenericSingletonLifetimeStore>();
                openGenericHandler = store.GetOrAdd(
                    (typeof(IRequestHandler<,>), match.ImplementationType, match.RequestType, match.ResponseType),
                    match.Factory,
                    store.RootProvider,
                    out created);
                if (created)
                {
                    // The disposer is resolved from the root provider *after* activation so its
                    // reverse-order disposal runs before the handler's dependencies.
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
                    (typeof(IRequestHandler<,>), match.ImplementationType, match.RequestType, match.ResponseType),
                    match.Factory,
                    serviceProvider,
                    out created);
                if (created)
                {
                    // Captured after activation so reverse-order scope disposal tears the handler
                    // down before the scoped/transient services it captured.
                    OpenGenericHandlerDisposer.TrackOrDispose<ScopedOpenGenericHandlerDisposer>(
                        serviceProvider,
                        openGenericHandler);
                }

                break;
            }

            default:
                openGenericHandler = match.Factory(serviceProvider, arguments: null);
                ownedInstance = openGenericHandler;
                break;
        }

        return new HandlerLease<TRequest, TResponse>(
            (IRequestHandler<TRequest, TResponse>)openGenericHandler,
            ownedInstance);
    }

    // Custom-mapped open-generic handlers are only ever recorded by assembly scanning in the
    // reflection-based AddSimpleMediator, whose [RequiresUnreferencedCode]/[RequiresDynamicCode]
    // already warned the application at the composition root. Source-generated registrations close
    // those handlers at compile time and never populate the list.
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = ReflectionWrapperFactory.Justification)]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = ReflectionWrapperFactory.Justification)]
    private static IReadOnlyList<OpenGenericHandlerFactory> ResolveCustomOpenGeneric(
        MediatorConfiguration configuration,
        Type requestType,
        Type responseType)
        => configuration.ResolveOpenGeneric(requestType, responseType).Factories;

    internal readonly struct HandlerLease<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
    {
        private readonly object? _ownedInstance;

        public HandlerLease(IRequestHandler<TRequest, TResponse> handler, object? ownedInstance = null)
        {
            Handler = handler;
            _ownedInstance = ownedInstance;
        }

        public IRequestHandler<TRequest, TResponse> Handler { get; }

        public bool HasOwnedInstance => _ownedInstance is not null;

        public ValueTask DisposeAsync()
        {
            switch (_ownedInstance)
            {
                case IAsyncDisposable asyncDisposable:
                    return asyncDisposable.DisposeAsync();
                case IDisposable disposable:
                    disposable.Dispose();
                    return default;
                default:
                    return default;
            }
        }
    }

    /// <summary>
    /// Adapts an <see cref="IValueTaskRequestHandler{TRequest, TResponse}"/> to the
    /// <see cref="IRequestHandler{TRequest, TResponse}"/> contract used by the dispatcher.
    /// </summary>
    /// <remarks>
    /// When the adapter is built for a custom-mapped open-generic handler it owns the inner
    /// instance, so it forwards disposal to it. Adapters that wrap a container-owned handler are
    /// never disposed by the mediator and the container disposes the inner handler directly.
    /// </remarks>
    internal sealed class ValueTaskRequestHandlerAdapter<TRequest, TResponse> :
        IRequestHandler<TRequest, TResponse>, IDisposable, IAsyncDisposable
        where TRequest : IRequest<TResponse>
    {
        private readonly IValueTaskRequestHandler<TRequest, TResponse> _inner;

        public ValueTaskRequestHandlerAdapter(IValueTaskRequestHandler<TRequest, TResponse> inner)
            => _inner = inner;

        public Task<TResponse> Handle(TRequest request, CancellationToken cancellationToken)
        {
            var vt = _inner.Handle(request, cancellationToken);
            return vt.IsCompletedSuccessfully ? Task.FromResult(vt.Result) : vt.AsTask();
        }

        public void Dispose()
        {
            if (_inner is IDisposable disposable)
            {
                disposable.Dispose();
            }
            else if (_inner is IAsyncDisposable asyncDisposable)
            {
                OpenGenericLifetimeStore.DisposeAsyncSync(asyncDisposable);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_inner is IAsyncDisposable asyncDisposable)
            {
                return asyncDisposable.DisposeAsync();
            }

            if (_inner is IDisposable disposable)
            {
                disposable.Dispose();
            }

            return default;
        }
    }
}
