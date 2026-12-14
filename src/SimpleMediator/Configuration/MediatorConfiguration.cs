using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Core;
using SimpleMediator.Infrastructure;
using SimpleMediator.Interfaces;
using SimpleMediator;

namespace SimpleMediator.Configuration;

/// <summary>
/// Runtime configuration resolved by the mediator core from DI.
/// Registered as a singleton by <c>AddSimpleMediator</c>.
/// </summary>
internal sealed class MediatorConfiguration
{
    private static readonly OpenGenericHandlerRegistration[] NoRegistrations = Array.Empty<OpenGenericHandlerRegistration>();

    public NotificationPublishStrategy NotificationPublishStrategy { get; }
    public int ResolutionCacheCapacity { get; }
    public bool ValidationRequested { get; private set; }
    public bool EnableTelemetry { get; }

    /// <summary>
    /// When <c>true</c> (the default) the mediator refuses to be resolved from the root service
    /// provider. See <see cref="SimpleMediatorOptions.RequireScopedMediator"/>.
    /// </summary>
    public bool RequireScopedMediator { get; }

    /// <summary>
    /// Whether <see cref="RequireScopedMediator"/> was set explicitly by at least one
    /// <c>AddSimpleMediator</c> call, as opposed to being the default.
    /// </summary>
    public bool RequireScopedMediatorIsExplicit { get; }

    /// <summary>
    /// Open-generic request-handler implementation types that need custom type-argument
    /// inference (e.g. <c>EchoHandler&lt;T&gt; : IRequestHandler&lt;EchoRequest&lt;T&gt;, T&gt;</c>).
    /// Handlers compatible with native open-generic DI registration are registered directly
    /// in the service collection instead. See <see cref="OpenGenericMatcher"/>.
    /// </summary>
    public IReadOnlyList<OpenGenericHandlerRegistration> CustomOpenGenericRequestHandlers { get; }

    // Caches the *resolution plan* (matched closed types + compiled factories) per
    // request/response pair — never the handler instance, so scoped dependencies stay correct.
    private readonly BoundedFactoryCache<(Type Request, Type Response), OpenGenericResolution> _resolutionCache;
    private readonly BoundedFactoryCache<(Type Request, Type Response), OpenGenericResolution> _streamResolutionCache;
    private object? _containerOwner;
    internal readonly WrapperCache<(Type Request, Type Response)> RequestHandlerWrappers = new();
    internal readonly WrapperCache<(Type Request, Type Response)> StreamRequestHandlerWrappers = new();
    internal readonly WrapperCache<Type> NotificationHandlerWrappers = new();

    /// <summary>
    /// Dispatch wrapper factories emitted by the source generator, keyed by (request, response) type.
    /// <c>null</c> when only the reflection-based registration was used.
    /// </summary>
    public IReadOnlyDictionary<(Type Request, Type Response), Func<MediatorConfiguration?, object>>? GeneratedRequestWrappers { get; }

    /// <summary>
    /// Source-generated stream request wrapper factories, keyed by (request, response) type.
    /// </summary>
    public IReadOnlyDictionary<(Type Request, Type Response), Func<MediatorConfiguration?, object>>? GeneratedStreamRequestWrappers { get; }

    /// <summary>Source-generated notification wrapper factories, keyed by the concrete notification type.</summary>
    public IReadOnlyDictionary<Type, Func<MediatorConfiguration?, object>>? GeneratedNotificationWrappers { get; }

    /// <summary>
    /// Whether dispatch may fall back to building wrappers through reflection. <c>true</c> as soon as
    /// the reflection-based <c>AddSimpleMediator</c> contributed to the configuration; <c>false</c>
    /// for a purely source-generated (trim/AOT-safe) configuration, where an unknown request type is a
    /// configuration error rather than a silent reflection path.
    /// </summary>
    public bool AllowsReflectionDispatch { get; }

    internal Func<(Type Request, Type Response), object> RequestWrapperFactory { get; }

    internal Func<(Type Request, Type Response), object> StreamRequestWrapperFactory { get; }

    internal Func<Type, object> NotificationWrapperFactory { get; }

    public MediatorConfiguration(
        NotificationPublishStrategy notificationPublishStrategy,
        IReadOnlyList<OpenGenericHandlerRegistration>? customOpenGenericRequestHandlers = null,
        int resolutionCacheCapacity = 1024,
        bool validationRequested = false,
        bool requireScopedMediator = true,
        bool requireScopedMediatorIsExplicit = false,
        IReadOnlyDictionary<(Type Request, Type Response), Func<MediatorConfiguration?, object>>? generatedRequestWrappers = null,
        IReadOnlyDictionary<(Type Request, Type Response), Func<MediatorConfiguration?, object>>? generatedStreamRequestWrappers = null,
        IReadOnlyDictionary<Type, Func<MediatorConfiguration?, object>>? generatedNotificationWrappers = null,
        bool allowsReflectionDispatch = true,
        bool enableTelemetry = false)
    {
        ThrowHelper.ThrowIfNegativeOrZero(resolutionCacheCapacity);
        NotificationPublishStrategy = notificationPublishStrategy;
        ResolutionCacheCapacity = resolutionCacheCapacity;
        ValidationRequested = validationRequested;
        RequireScopedMediator = requireScopedMediator;
        RequireScopedMediatorIsExplicit = requireScopedMediatorIsExplicit;
        CustomOpenGenericRequestHandlers = customOpenGenericRequestHandlers ?? NoRegistrations;
        _resolutionCache = new BoundedFactoryCache<(Type Request, Type Response), OpenGenericResolution>(resolutionCacheCapacity);
        _streamResolutionCache = new BoundedFactoryCache<(Type Request, Type Response), OpenGenericResolution>(resolutionCacheCapacity);
        GeneratedRequestWrappers = generatedRequestWrappers;
        GeneratedStreamRequestWrappers = generatedStreamRequestWrappers;
        GeneratedNotificationWrappers = generatedNotificationWrappers;
        AllowsReflectionDispatch = allowsReflectionDispatch;
        EnableTelemetry = enableTelemetry;
        RequestWrapperFactory = CreateRequestWrapper;
        StreamRequestWrapperFactory = CreateStreamRequestWrapper;
        NotificationWrapperFactory = CreateNotificationWrapper;
    }

    private object CreateRequestWrapper((Type Request, Type Response) key)
    {
        if (GeneratedRequestWrappers is not null && GeneratedRequestWrappers.TryGetValue(key, out var factory))
        {
            return factory(this);
        }

        if (!AllowsReflectionDispatch)
        {
            throw new RequestHandlerResolutionException(
                $"No source-generated dispatch exists for request '{key.Request.FullName}' with response '{key.Response.FullName}'. " +
                "The SimpleMediator source generator registers every concrete request type declared in, handled in, or sent from " +
                "the project that calls AddSimpleMediatorGenerated; a request type that only exists at runtime (created through " +
                "reflection, or sent through a generic type parameter) cannot be discovered. Declare or send the closed request " +
                "type in that project, or use the reflection-based AddSimpleMediator.",
                isResolutionError: true);
        }

        return ReflectionWrapperFactory.CreateRequestWrapper(key, this);
    }

    private object CreateStreamRequestWrapper((Type Request, Type Response) key)
    {
        if (GeneratedStreamRequestWrappers is not null && GeneratedStreamRequestWrappers.TryGetValue(key, out var factory))
        {
            return factory(this);
        }

        if (!AllowsReflectionDispatch)
        {
            throw new RequestHandlerResolutionException(
                $"No source-generated dispatch exists for stream request '{key.Request.FullName}' with response '{key.Response.FullName}'. " +
                "The SimpleMediator source generator registers every concrete stream request type declared in, handled in, or streamed from " +
                "the project that calls AddSimpleMediatorGenerated; a stream request type that only exists at runtime cannot be discovered. " +
                "Declare or stream the closed request type in that project, or use the reflection-based AddSimpleMediator.",
                isResolutionError: true);
        }

        return ReflectionWrapperFactory.CreateStreamRequestWrapper(key, this);
    }

    private object CreateNotificationWrapper(Type notificationType)
    {
        if (GeneratedNotificationWrappers is not null && GeneratedNotificationWrappers.TryGetValue(notificationType, out var factory))
        {
            return factory(this);
        }

        if (!AllowsReflectionDispatch)
        {
            throw new InvalidOperationException(
                $"No source-generated dispatch exists for notification '{notificationType.FullName}'. The SimpleMediator " +
                "source generator registers every concrete notification type declared in, handled in, or published from the " +
                "project that calls AddSimpleMediatorGenerated. Declare or publish the closed notification type in that " +
                "project, or use the reflection-based AddSimpleMediator.");
        }

        return ReflectionWrapperFactory.CreateNotificationWrapper(notificationType, this);
    }

    internal void RequestValidation() => ValidationRequested = true;

    internal bool TryClaimPrimaryContainer(object owner)
        => Interlocked.CompareExchange(ref _containerOwner, owner, null) is null;

    internal MediatorConfiguration CreateContainerIsolatedCopy()
        => new(
            NotificationPublishStrategy,
            CustomOpenGenericRequestHandlers,
            ResolutionCacheCapacity,
            ValidationRequested,
            RequireScopedMediator,
            RequireScopedMediatorIsExplicit,
            GeneratedRequestWrappers,
            GeneratedStreamRequestWrappers,
            GeneratedNotificationWrappers,
            AllowsReflectionDispatch,
            EnableTelemetry);

    /// <summary>
    /// Returns the cached set of open-generic handlers that match the given request/response
    /// pair, as pre-compiled object factories. Empty when none match.
    /// </summary>
    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    public OpenGenericResolution ResolveOpenGeneric(Type requestType, Type responseType)
        => _resolutionCache.GetOrAdd((requestType, responseType), key => BuildResolution(key.Request, key.Response));

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    private OpenGenericResolution BuildResolution(Type requestType, Type responseType)
    {
        if (CustomOpenGenericRequestHandlers.Count == 0)
        {
            return OpenGenericResolution.Empty;
        }

        List<OpenGenericHandlerFactory>? factories = null;
        foreach (var registration in CustomOpenGenericRequestHandlers)
        {
            if (OpenGenericMatcher.TryClose(
                    registration.ImplementationType,
                    typeof(IRequestHandler<,>),
                    requestType,
                    responseType,
                    out var closedImplementation))
            {
                factories ??= new List<OpenGenericHandlerFactory>(1);
                factories.Add(new OpenGenericHandlerFactory(
                    closedImplementation!,
                    CreateHandlerFactory(closedImplementation!),
                    registration.Lifetime,
                    requestType,
                    responseType));
            }

            if (OpenGenericMatcher.TryClose(
                    registration.ImplementationType,
                    typeof(IValueTaskRequestHandler<,>),
                    requestType,
                    responseType,
                    out var closedValueTaskImplementation))
            {
                // A custom-mapped ValueTask handler is not registered in DI, so wrap it in the
                // adapter the dispatcher expects. The adapter owns the inner handler and forwards
                // disposal, which keeps the custom lifetime stores' disposal semantics intact.
                factories ??= new List<OpenGenericHandlerFactory>(1);
                factories.Add(new OpenGenericHandlerFactory(
                    closedValueTaskImplementation!,
                    CreateValueTaskAdapterFactory(closedValueTaskImplementation!, requestType, responseType),
                    registration.Lifetime,
                    requestType,
                    responseType));
            }
        }

        return factories is null ? OpenGenericResolution.Empty : new OpenGenericResolution(factories);
    }

    /// <summary>
    /// Returns the cached set of open-generic stream request handlers that match the given
    /// request/response pair, as pre-compiled object factories. Empty when none match.
    /// </summary>
    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    public OpenGenericResolution ResolveStreamOpenGeneric(Type requestType, Type responseType)
        => _streamResolutionCache.GetOrAdd((requestType, responseType), key => BuildStreamResolution(key.Request, key.Response));

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    private OpenGenericResolution BuildStreamResolution(Type requestType, Type responseType)
    {
        if (CustomOpenGenericRequestHandlers.Count == 0)
        {
            return OpenGenericResolution.Empty;
        }

        List<OpenGenericHandlerFactory>? factories = null;
        foreach (var registration in CustomOpenGenericRequestHandlers)
        {
            if (OpenGenericMatcher.TryClose(
                    registration.ImplementationType,
                    typeof(IStreamRequestHandler<,>),
                    requestType,
                    responseType,
                    out var closedImplementation))
            {
                factories ??= new List<OpenGenericHandlerFactory>(1);
                factories.Add(new OpenGenericHandlerFactory(
                    closedImplementation!,
                    CreateHandlerFactory(closedImplementation!),
                    registration.Lifetime,
                    requestType,
                    responseType));
            }
        }

        return factories is null ? OpenGenericResolution.Empty : new OpenGenericResolution(factories);
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    private static ObjectFactory CreateValueTaskAdapterFactory(
        Type closedImplementation,
        Type requestType,
        Type responseType)
    {
        var innerFactory = CreateHandlerFactory(closedImplementation);
        var innerServiceType = typeof(IValueTaskRequestHandler<,>).MakeGenericType(requestType, responseType);
        var adapterType = typeof(RequestHandlerResolver.ValueTaskRequestHandlerAdapter<,>)
            .MakeGenericType(requestType, responseType);
        var adapterFactory = ActivatorUtilities.CreateFactory(adapterType, new[] { innerServiceType });

        return (provider, arguments) =>
        {
            var inner = innerFactory(provider, arguments);
            return adapterFactory(provider, new[] { inner });
        };
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    private static ObjectFactory CreateHandlerFactory(Type closedImplementation)
    {
        var publicCtors = closedImplementation.GetConstructors(BindingFlags.Instance | BindingFlags.Public);
        if (closedImplementation.IsValueType && publicCtors.Length == 0)
        {
            return (provider, _) =>
            {
                ThrowHelper.ThrowIfNull(provider);
                return Activator.CreateInstance(closedImplementation)!;
            };
        }

        var markedCtors = publicCtors
            .Where(static c => c.IsDefined(typeof(ActivatorUtilitiesConstructorAttribute), inherit: false))
            .ToArray();

        // Standard single-constructor reference types (without keyed parameters) use the compiled
        // expression factory from ActivatorUtilities for fast allocation-free invocation.
        if (!closedImplementation.IsValueType &&
            (publicCtors.Length == 1 || markedCtors.Length == 1))
        {
            var singleCtor = markedCtors.Length == 1 ? markedCtors[0] : publicCtors[0];
            if (!singleCtor.GetParameters().Any(static p => p.IsDefined(typeof(FromKeyedServicesAttribute), inherit: false)))
            {
                return ActivatorUtilities.CreateFactory(closedImplementation, Type.EmptyTypes);
            }
        }

        var candidates = markedCtors.Length > 0
            ? markedCtors
            : publicCtors.OrderByDescending(static c => c.GetParameters().Length).ToArray();

        if (candidates.Length == 0)
        {
            throw new InvalidOperationException(
                $"A suitable constructor for type '{closedImplementation.FullName}' could not be located. Ensure the type is concrete and has a public constructor.");
        }

        if (markedCtors.Length > 1)
        {
            throw new InvalidOperationException(
                $"Multiple constructors for type '{closedImplementation.FullName}' were marked with '[ActivatorUtilitiesConstructor]'.");
        }

        return (provider, _) => ActivateWithContainerRules(provider, closedImplementation, candidates, markedCtors.Length == 1);
    }

    private static object ActivateWithContainerRules(
        IServiceProvider provider,
        Type closedImplementation,
        ConstructorInfo[] candidates,
        bool isExplicitlyMarked)
    {
        ThrowHelper.ThrowIfNull(provider);

        if (candidates.Length == 1 || isExplicitlyMarked)
        {
            return InvokeConstructor(provider, candidates[0]);
        }

        var isService = provider.GetService<IServiceProviderIsService>();
        var isKeyedService = provider as IServiceProviderIsKeyedService ?? provider.GetService<IServiceProviderIsKeyedService>();

        ConstructorInfo? bestConstructor = null;
        HashSet<ParameterIdentity>? bestParameterTypes = null;

        foreach (var candidate in candidates)
        {
            var parameters = candidate.GetParameters();
            if (!CanSatisfyAllParameters(provider, isService, isKeyedService, parameters))
            {
                continue;
            }

            if (bestConstructor is null)
            {
                bestConstructor = candidate;
            }
            else
            {
                bestParameterTypes ??= BuildParameterSet(bestConstructor.GetParameters());
                if (!bestParameterTypes.IsSupersetOf(BuildParameterSet(parameters)))
                {
                    throw new InvalidOperationException(
                        $"Unable to activate type '{closedImplementation.FullName}'. The following constructors are ambiguous:" +
                        Environment.NewLine + bestConstructor + Environment.NewLine + candidate);
                }
            }
        }

        if (bestConstructor is null)
        {
            throw new InvalidOperationException(
                $"Unable to resolve service for type '{closedImplementation.FullName}' while attempting to activate custom open-generic handler.");
        }

        return InvokeConstructor(provider, bestConstructor);
    }

    private static bool CanSatisfyAllParameters(
        IServiceProvider provider,
        IServiceProviderIsService? isService,
        IServiceProviderIsKeyedService? isKeyedService,
        ParameterInfo[] parameters)
    {
        foreach (var parameter in parameters)
        {
            if (parameter.HasDefaultValue)
            {
                continue;
            }

            var keyed = parameter.GetCustomAttribute<FromKeyedServicesAttribute>(inherit: false);
            if (keyed is not null)
            {
                if (isKeyedService is not null)
                {
                    if (!isKeyedService.IsKeyedService(parameter.ParameterType, keyed.Key))
                    {
                        return false;
                    }
                }
                else if (provider is IKeyedServiceProvider keyedProvider)
                {
                    if (keyedProvider.GetKeyedService(parameter.ParameterType, keyed.Key) is null)
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }
            else if (isService is not null)
            {
                if (!isService.IsService(parameter.ParameterType))
                {
                    return false;
                }
            }
            else if (provider.GetService(parameter.ParameterType) is null)
            {
                return false;
            }
        }

        return true;
    }

    private static object InvokeConstructor(IServiceProvider provider, ConstructorInfo constructor)
    {
        var parameters = constructor.GetParameters();
        if (parameters.Length == 0)
        {
            return constructor.Invoke(null);
        }

        var args = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            var keyed = parameter.GetCustomAttribute<FromKeyedServicesAttribute>(inherit: false);
            if (keyed is not null)
            {
                if (provider is not IKeyedServiceProvider keyedProvider)
                {
                    if (parameter.HasDefaultValue)
                    {
                        args[i] = parameter.DefaultValue;
                        continue;
                    }

                    throw new InvalidOperationException(
                        $"Unable to resolve keyed service '{parameter.ParameterType.FullName}' for constructor '{constructor}'. The service provider does not support keyed services.");
                }

                var resolvedKeyed = parameter.HasDefaultValue
                    ? keyedProvider.GetKeyedService(parameter.ParameterType, keyed.Key)
                    : keyedProvider.GetRequiredKeyedService(parameter.ParameterType, keyed.Key);
                args[i] = resolvedKeyed is null && parameter.HasDefaultValue ? parameter.DefaultValue : resolvedKeyed;
            }
            else if (parameter.HasDefaultValue)
            {
                args[i] = provider.GetService(parameter.ParameterType) ?? parameter.DefaultValue;
            }
            else
            {
                args[i] = provider.GetRequiredService(parameter.ParameterType);
            }
        }

        return constructor.Invoke(args);
    }

    private static HashSet<ParameterIdentity> BuildParameterSet(ParameterInfo[] parameters)
    {
        var set = new HashSet<ParameterIdentity>();
        foreach (var parameter in parameters)
        {
            var keyed = parameter.GetCustomAttribute<FromKeyedServicesAttribute>(inherit: false);
            set.Add(new ParameterIdentity(parameter.ParameterType, keyed is not null, keyed?.Key));
        }

        return set;
    }

    private readonly record struct ParameterIdentity(Type Type, bool IsKeyed, object? Key);
}

/// <summary>
/// Per-container dispatch cache owner. Claims the <see cref="MediatorConfiguration"/>'s own caches
/// for the first <see cref="IServiceProvider"/> built from an <see cref="IServiceCollection"/>, and
/// isolates subsequent providers built from the same or cloned descriptor list so probe states from
/// one container never leak into another.
/// </summary>
[SuppressMessage("Performance", "CA1812", Justification = "Activated by Microsoft.Extensions.DependencyInjection.")]
internal sealed class MediatorRuntimeCache
{
    public MediatorRuntimeCache(MediatorConfiguration? configuration = null)
    {
        if (configuration is null)
        {
            RequestHandlerWrappers = new WrapperCache<(Type Request, Type Response)>();
            StreamRequestHandlerWrappers = new WrapperCache<(Type Request, Type Response)>();
            NotificationHandlerWrappers = new WrapperCache<Type>();
            return;
        }

        EffectiveConfiguration = configuration.TryClaimPrimaryContainer(this)
            ? configuration
            : configuration.CreateContainerIsolatedCopy();
        RequestHandlerWrappers = EffectiveConfiguration.RequestHandlerWrappers;
        StreamRequestHandlerWrappers = EffectiveConfiguration.StreamRequestHandlerWrappers;
        NotificationHandlerWrappers = EffectiveConfiguration.NotificationHandlerWrappers;
    }

    public MediatorConfiguration? EffectiveConfiguration { get; }

    public WrapperCache<(Type Request, Type Response)> RequestHandlerWrappers { get; }

    public WrapperCache<(Type Request, Type Response)> StreamRequestHandlerWrappers { get; }

    public WrapperCache<Type> NotificationHandlerWrappers { get; }
}

/// <summary>
/// A custom-mapped open-generic request handler implementation discovered by assembly scanning.
/// </summary>
/// <param name="ImplementationType">The open-generic implementation type.</param>
/// <param name="Lifetime">The configured <see cref="ServiceLifetime"/>.</param>
internal sealed record OpenGenericHandlerRegistration(Type ImplementationType, ServiceLifetime Lifetime);
