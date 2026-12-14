using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Configuration;
using SimpleMediator.Infrastructure;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Core;

/// <summary>
/// Default implementation of <see cref="IMediator"/> using Microsoft DI.
/// </summary>
public class Mediator : IMediator
{
    private readonly IServiceProvider _serviceProvider;
    // Wrapper caches belong to the DI configuration. This avoids a process-wide static cache
    // retaining types from collectible plugin AssemblyLoadContexts.
    private readonly WrapperCache<(Type Request, Type Response)> _requestHandlerWrappers;
    private readonly WrapperCache<(Type Request, Type Response)> _streamRequestHandlerWrappers;
    private readonly WrapperCache<Type> _notificationHandlerWrappers;
    private readonly Func<(Type Request, Type Response), object> _requestWrapperFactory;
    private readonly Func<(Type Request, Type Response), object> _streamRequestWrapperFactory;
    private readonly Func<Type, object> _notificationWrapperFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="Mediator"/> class.
    /// </summary>
    /// <param name="serviceProvider">The service provider used to resolve handlers and configuration.</param>
    /// <remarks>
    /// The mediator takes its dispatch strategy from the SimpleMediator configuration registered in
    /// <paramref name="serviceProvider"/>: a container composed with <c>AddSimpleMediatorGenerated</c>
    /// dispatches through the source-generated table (trim/AOT-safe), one composed with
    /// <c>AddSimpleMediator</c> through reflection. A provider without any SimpleMediator registration
    /// falls back to reflection, which is not available under Native AOT; call
    /// <c>AddSimpleMediatorGenerated()</c> (it registers no handler by itself) to use a directly
    /// constructed mediator with manually registered handlers in an AOT application.
    /// </remarks>
    /// <exception cref="MediatorScopeException">
    /// Thrown when <paramref name="serviceProvider"/> is the application's root provider and
    /// <see cref="SimpleMediatorOptions.RequireScopedMediator"/> is enabled (the default).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown under Native AOT when <paramref name="serviceProvider"/> has no SimpleMediator registration,
    /// so no dispatch wrapper could be created.
    /// </exception>
    public Mediator(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        // When AddSimpleMediator / AddSimpleMediatorGenerated was called, MediatorRuntimeCache is
        // registered as a singleton and already owns EffectiveConfiguration, so resolving it first
        // avoids a second DI lookup on every transient IMediator/ISender/IPublisher resolution.
        var runtimeCache = serviceProvider.GetService<MediatorRuntimeCache>();
        var effectiveConfiguration = runtimeCache?.EffectiveConfiguration ?? serviceProvider.GetService<MediatorConfiguration>();

        // A mediator resolved from the root provider keeps using the root provider forever, so
        // every scoped service it touches (DbContext, unit of work, tenant context) collapses into
        // one process-wide instance shared by concurrent requests. Fail fast instead of letting
        // that happen silently in production.
        if (effectiveConfiguration is { RequireScopedMediator: true } &&
            ServiceProviderScopeFacts.IsRootProvider(serviceProvider))
        {
            throw new MediatorScopeException(
                "SimpleMediator resolved 'IMediator' from the root service provider. A root-owned mediator " +
                "resolves handlers from the root provider, which turns every scoped service (for example a " +
                "DbContext or a unit of work) into a single process-wide instance shared by concurrent requests. " +
                "Resolve 'IMediator' inside the request or operation scope instead, for example: " +
                "'using var scope = rootProvider.CreateScope(); var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();'. " +
                "To accept this trade-off explicitly, set 'SimpleMediatorOptions.RequireScopedMediator = false'.");
        }

#if NET
        // Without any registration the only way to build wrappers is reflection, and under Native AOT
        // that fails on the first value-type request or response with an opaque NotSupportedException.
        // Fail here instead, with the fix.
        if (effectiveConfiguration is null && !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
        {
            throw new InvalidOperationException(
                "SimpleMediator 'Mediator' was constructed from a service provider without any SimpleMediator registration. " +
                "Without a registration it can only build dispatch wrappers through reflection, which Native AOT does not support. " +
                "Call 'services.AddSimpleMediatorGenerated()' (from the s4ndr0ne.SimpleMediator.SourceGenerator package) when " +
                "building the container; it registers the source-generated dispatch table and no handler, so manually " +
                "registered handlers keep working.");
        }
#endif

        // Without AddSimpleMediator there is no configuration singleton to share the caches through,
        // so a directly constructed mediator keeps its own. When AddSimpleMediator registered
        // MediatorRuntimeCache, each built ServiceProvider owns an isolated cache instance even if
        // multiple providers were built from the same IServiceCollection.
        _requestHandlerWrappers = runtimeCache?.RequestHandlerWrappers
            ?? effectiveConfiguration?.RequestHandlerWrappers
            ?? new WrapperCache<(Type Request, Type Response)>();
        _streamRequestHandlerWrappers = runtimeCache?.StreamRequestHandlerWrappers
            ?? effectiveConfiguration?.StreamRequestHandlerWrappers
            ?? new WrapperCache<(Type Request, Type Response)>();
        _notificationHandlerWrappers = runtimeCache?.NotificationHandlerWrappers
            ?? effectiveConfiguration?.NotificationHandlerWrappers
            ?? new WrapperCache<Type>();

        // The configuration decides how a missing wrapper is built: from the source-generated table
        // (trim/AOT-safe), or through reflection for the reflection-based registration. Only a provider
        // without any SimpleMediator registration has no configuration; it uses reflection on JIT runtimes.
        _requestWrapperFactory = effectiveConfiguration?.RequestWrapperFactory ?? ReflectionWrapperFactory.Request;
        _streamRequestWrapperFactory = effectiveConfiguration?.StreamRequestWrapperFactory ?? ReflectionWrapperFactory.StreamRequest;
        _notificationWrapperFactory = effectiveConfiguration?.NotificationWrapperFactory ?? ReflectionWrapperFactory.Notification;
    }

    // Send/Publish are deliberately not async pass-throughs: awaiting a nested call here, or
    // awaiting the wrapper, would add one async state machine and one Task per dispatch purely
    // to forward an already-existing task. Returning the task directly lets the caller's await
    // observe completion, faults and cancellation exactly as before — only failures raised
    // *synchronously* before any task exists (argument validation, wrapper construction) now
    // surface as a synchronous throw instead of a faulted task; both reach `await` identically.
    /// <inheritdoc />
    public Task Send(IRequest request, CancellationToken cancellationToken = default)
    {
        ThrowHelper.ThrowIfNull(request);
        return Send<Unit>(request, cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        ThrowHelper.ThrowIfNull(request);

        var requestType = request.GetType();

        // Fast lookup by requestType alone for the common single-response-per-request case, with
        // automatic fallback to the full (requestType, typeof(TResponse)) key when a request type
        // implements multiple IRequest<TResponse> contracts.
        var handler = _requestHandlerWrappers.GetOrAddByPrimaryType<RequestHandlerWrapper<TResponse>>(
            requestType,
            (requestType, typeof(TResponse)),
            _requestWrapperFactory);

        return handler.Handle(request, _serviceProvider, cancellationToken);
    }

    /// <summary>
    /// Asynchronously sends a request to its handler returning a <see cref="ValueTask{TResponse}"/>.
    /// Enables zero-allocation execution for handlers implementing <see cref="IValueTaskRequestHandler{TRequest, TResponse}"/>.
    /// </summary>
    /// <typeparam name="TResponse">The type of the expected response.</typeparam>
    /// <param name="request">The request to process.</param>
    /// <param name="cancellationToken">An optional cancellation token.</param>
    /// <returns>A value task representing the asynchronous operation that yields the response.</returns>
    public ValueTask<TResponse> SendValueTask<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        ThrowHelper.ThrowIfNull(request);

        var requestType = request.GetType();

        var handler = _requestHandlerWrappers.GetOrAddByPrimaryType<RequestHandlerWrapper<TResponse>>(
            requestType,
            (requestType, typeof(TResponse)),
            _requestWrapperFactory);

        return handler.HandleValueTask(request, _serviceProvider, cancellationToken);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        ThrowHelper.ThrowIfNull(request);

        var requestType = request.GetType();

        var handler = _streamRequestHandlerWrappers.GetOrAddByPrimaryType<StreamRequestHandlerWrapper<TResponse>>(
            requestType,
            (requestType, typeof(TResponse)),
            _streamRequestWrapperFactory);

        return handler.Handle(request, _serviceProvider, cancellationToken);
    }

    /// <inheritdoc />
    public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification
    {
        // Value types cannot be null, so avoid boxing in ThrowHelper.ThrowIfNull(object?)
        if (!typeof(TNotification).IsValueType)
        {
            ThrowHelper.ThrowIfNull(notification);
        }

        if (typeof(TNotification).IsValueType)
        {
            var typedHandler = (NotificationHandlerWrapperImpl<TNotification>)_notificationHandlerWrappers.GetOrAdd(
                typeof(TNotification),
                _notificationWrapperFactory);
            return typedHandler.HandleTyped(notification, _serviceProvider, cancellationToken);
        }

        var notificationType = notification.GetType();

        var handler = (NotificationHandlerWrapper)_notificationHandlerWrappers.GetOrAdd(notificationType, _notificationWrapperFactory);
        if (ReferenceEquals(notificationType, typeof(TNotification)))
        {
            return ((NotificationHandlerWrapperImpl<TNotification>)handler).HandleTyped(notification, _serviceProvider, cancellationToken);
        }

        return handler.Handle(notification, _serviceProvider, cancellationToken);
    }
}
