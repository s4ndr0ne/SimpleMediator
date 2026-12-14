using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SimpleMediator.Configuration;
using SimpleMediator.Infrastructure;
using SimpleMediator.Interfaces;
using SimpleMediator.Core;
using SimpleMediator.Generated;

namespace SimpleMediator;

/// <summary>
/// Extension methods for configuring SimpleMediator in an <see cref="IServiceCollection"/>.
/// </summary>
public static class ServiceCollectionExtensions
{
    internal const string ReflectionMessage =
        "SimpleMediator scans assemblies and resolves handlers via reflection; the referenced handler types may be removed by trimming.";
    internal const string DynamicCodeMessage =
        "SimpleMediator constructs generic wrapper and handler types at runtime (MakeGenericType), which is not supported by Native AOT.";

    /// <summary>
    /// Registers SimpleMediator services and handlers in the specified <see cref="IServiceCollection"/>.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">An action to configure <see cref="SimpleMediatorOptions"/>.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// Registers <see cref="IMediator"/>, <see cref="ISender"/> and <see cref="IPublisher"/>.
    /// Only Microsoft.Extensions.DependencyInjection is a supported container: scope detection,
    /// open-generic resolution, enumeration order and disposal are implemented and tested against it,
    /// and may behave differently when the collection is built by a third-party container.
    /// </remarks>
    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(DynamicCodeMessage)]
    public static IServiceCollection AddSimpleMediator(this IServiceCollection services, Action<SimpleMediatorOptions> configure)
    {
        ThrowHelper.ThrowIfNull(services);
        ThrowHelper.ThrowIfNull(configure);

        var options = new SimpleMediatorOptions();
        configure(options);
        ValidateOptions(options);
        return AddSimpleMediatorCore(services, options);
    }

    /// <summary>
    /// Convenience overload: registers SimpleMediator with default options (no extra
    /// assemblies, no behaviors). Equivalent to <c>AddSimpleMediator(_ => {})</c>. Pair
    /// it with explicit handler registrations, or follow it with another
    /// <c>AddSimpleMediator</c> call that calls <c>RegisterAssembly</c>.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(DynamicCodeMessage)]
    public static IServiceCollection AddSimpleMediator(this IServiceCollection services)
    {
        ThrowHelper.ThrowIfNull(services);
        return AddSimpleMediatorCore(services, new SimpleMediatorOptions());
    }

    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(DynamicCodeMessage)]
    private static IServiceCollection AddSimpleMediatorCore(IServiceCollection services, SimpleMediatorOptions options)
    {
        AddMediatorServices(services);

        var registrationIndex = new ServiceRegistrationIndex(services);
        var customOpenGenericRequestHandlers = MediatorAssemblyScanner.ScanAndRegister(services, options, registrationIndex);
        RegisterBehaviors(options, registrationIndex);
        var configuration = MergeConfiguration(services, options, customOpenGenericRequestHandlers, generated: null);

        if (configuration.ValidationRequested)
        {
            services.ValidateSimpleMediator();
        }
        else
        {
            MediatorRegistrationValidator.ValidateRegistrationShape(services);
        }

        return services;
    }

    internal static void AddMediatorServices(IServiceCollection services)
    {
        // The mediator itself is stateless and forwards the ambient provider to its wrappers.
        // Transient registration ensures a mediator resolved inside a scope uses that scope's
        // provider, even when handler lifetimes are configured as singleton.
        services.TryAdd(new ServiceDescriptor(typeof(IMediator), typeof(Mediator), ServiceLifetime.Transient));
        // ISender and IPublisher forward to IMediator, so a replaced IMediator registration is
        // honored by all three and each resolution still uses the provider it was resolved from.
        services.TryAdd(new ServiceDescriptor(typeof(ISender), static provider => provider.GetRequiredService<IMediator>(), ServiceLifetime.Transient));
        services.TryAdd(new ServiceDescriptor(typeof(IPublisher), static provider => provider.GetRequiredService<IMediator>(), ServiceLifetime.Transient));
        services.TryAddScoped<OpenGenericScopedLifetimeStore>();
        services.TryAddSingleton<OpenGenericSingletonLifetimeStore>();
        // Transient disposers: each handler activation captures a fresh instance *after* its
        // constructor dependencies, so reverse-order disposal tears the handler down before the
        // services it depends on (see OpenGenericHandlerDisposer).
        services.TryAddTransient<ScopedOpenGenericHandlerDisposer>();
        services.TryAddTransient<SingletonOpenGenericHandlerDisposer>();
        services.TryAddSingleton<MediatorRuntimeCache>();
    }

    /// <summary>
    /// Validates structural open-generic/concrete registrations and configuration conflicts
    /// for closed request-handler registrations present in the service collection. It cannot
    /// validate request types without a closed handler registration. Returns the same
    /// collection for chaining.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(DynamicCodeMessage)]
    public static IServiceCollection ValidateSimpleMediator(this IServiceCollection services)
    {
        ThrowHelper.ThrowIfNull(services);
        MediatorRegistrationValidator.Validate(services);

        var configuration = services
            .LastOrDefault(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(MediatorConfiguration))?
            .ImplementationInstance as MediatorConfiguration;

        if (configuration is not null)
        {
            configuration.RequestValidation();
        }
        else
        {
            // No MediatorConfiguration exists yet; register a marker service that will be
            // consumed when AddSimpleMediator creates the configuration.
            services.TryAddSingleton(ValidationRequestedMarker.Instance);
        }

        return services;
    }

    /// <summary>
    /// Marker service to persist validation intent across modular AddSimpleMediator calls.
    /// </summary>
    private sealed class ValidationRequestedMarker
    {
        public static readonly ValidationRequestedMarker Instance = new();
        private ValidationRequestedMarker() { }
    }

    [RequiresUnreferencedCode(ReflectionMessage)]
    private static void RegisterBehaviors(SimpleMediatorOptions options, ServiceRegistrationIndex registrationIndex)
    {
        // Order determines the primary execution sequence. Behaviors with equal Order run
        // in registration order (FIFO): the first registered behavior is outermost;
        // values are evaluated by the wrapper for each request.
        RegisterBehaviorGroup(registrationIndex, options.Behaviors, typeof(IPipelineBehavior<,>), options.DefaultLifetime);
        RegisterBehaviorGroup(registrationIndex, options.StreamBehaviors, typeof(IStreamPipelineBehavior<,>), options.DefaultLifetime);
        RegisterBehaviorGroup(registrationIndex, options.NotificationBehaviors, typeof(INotificationBehavior<>), options.DefaultLifetime);
    }

    [RequiresUnreferencedCode(ReflectionMessage)]
    private static void RegisterBehaviorGroup(
        ServiceRegistrationIndex registrationIndex,
        List<Type> behaviorTypes,
        Type serviceDefinition,
        ServiceLifetime lifetime)
    {
        foreach (var behaviorType in behaviorTypes)
        {
            if (behaviorType.IsGenericTypeDefinition)
            {
                AddBehavior(registrationIndex, serviceDefinition, behaviorType, lifetime);
                continue;
            }

            foreach (var implementedInterface in behaviorType.GetInterfaces())
            {
                if (implementedInterface.IsGenericType &&
                    implementedInterface.GetGenericTypeDefinition() == serviceDefinition)
                {
                    AddBehavior(registrationIndex, implementedInterface, behaviorType, lifetime);
                }
            }
        }
    }

    [RequiresUnreferencedCode(ReflectionMessage)]
    private static void AddBehavior(ServiceRegistrationIndex registrationIndex, Type serviceType, Type behaviorType, ServiceLifetime lifetime)
        => registrationIndex.AddBehaviorDescriptor(new ServiceDescriptor(serviceType, behaviorType, lifetime));

    internal static Type? GetDescriptorImplementationType(ServiceDescriptor descriptor)
    {
        if (descriptor.IsKeyedService)
        {
            return null;
        }

        if (descriptor.ImplementationType is not null)
        {
            return descriptor.ImplementationType;
        }

        if (descriptor.ImplementationInstance is not null)
        {
            return descriptor.ImplementationInstance.GetType();
        }

        if (descriptor.ImplementationFactory is not null)
        {
            var typeArguments = descriptor.ImplementationFactory.GetType().GenericTypeArguments;
            if (typeArguments.Length == 2)
            {
                return typeArguments[1];
            }
        }

        return null;
    }

    internal static void AddBehaviorDescriptor(IServiceCollection services, ServiceDescriptor behavior)
    {
        // TryAddEnumerable keeps the FIRST registration for a (service type, implementation type)
        // pair and silently discards later ones, so the effective lifetime would otherwise depend on
        // module ordering. Detect the conflict before the descriptor is dropped.
        var behaviorImplementationType = GetDescriptorImplementationType(behavior);
        ServiceDescriptor? existing = null;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var descriptor = services[i];
            if (!descriptor.IsKeyedService &&
                descriptor.ServiceType == behavior.ServiceType &&
                GetDescriptorImplementationType(descriptor) == behaviorImplementationType)
            {
                existing = descriptor;
                break;
            }
        }

        if (existing is not null && existing.Lifetime != behavior.Lifetime)
        {
            ThrowConflictingBehaviorLifetime(behavior, existing.Lifetime);
        }

        services.TryAddEnumerable(behavior);
    }

    internal static void ThrowConflictingBehaviorLifetime(ServiceDescriptor behavior, ServiceLifetime existingLifetime)
        => throw new InvalidOperationException(
            $"Pipeline behavior '{behavior.ImplementationType?.FullName}' is registered for '{behavior.ServiceType.FullName}' with conflicting " +
            $"lifetimes ({existingLifetime} and {behavior.Lifetime}). A behavior can only be registered once per " +
            "request/response pair. Align the lifetime across modules, or register a distinct behavior type per " +
            "configuration.");

    internal static void ThrowConflictingRegistrationLifetime(
        ServiceDescriptor descriptor,
        Type implementationType,
        ServiceLifetime existingLifetime)
        => throw new InvalidOperationException(
            $"Service '{descriptor.ServiceType.FullName}' is registered with implementation '{implementationType.FullName}' " +
            $"and conflicting lifetimes ({existingLifetime} and {descriptor.Lifetime}) across AddSimpleMediator calls. " +
            "Align DefaultLifetime across modules, or register a distinct implementation type per configuration.");

    internal sealed class ServiceRegistrationIndex
    {
        private readonly IServiceCollection _services;
        private readonly Dictionary<(Type ServiceType, Type ImplementationType), ServiceLifetime> _typedDescriptors;
        private HashSet<Type>? _nonTypedServiceTypes;

        public ServiceRegistrationIndex(IServiceCollection services)
        {
            _services = services;
            _typedDescriptors = new Dictionary<(Type ServiceType, Type ImplementationType), ServiceLifetime>(services.Count);
            _nonTypedServiceTypes = null;

            for (var i = 0; i < services.Count; i++)
            {
                var descriptor = services[i];
                if (descriptor.IsKeyedService)
                {
                    continue;
                }

                var implementationType = descriptor.ImplementationType;
                if (implementationType is not null &&
                    implementationType != typeof(object) &&
                    implementationType != descriptor.ServiceType)
                {
                    _typedDescriptors[(descriptor.ServiceType, implementationType)] = descriptor.Lifetime;
                }
                else
                {
                    (_nonTypedServiceTypes ??= []).Add(descriptor.ServiceType);
                }
            }
        }

        public void TryAddEnumerable(ServiceDescriptor descriptor)
        {
            var implementationType = descriptor.ImplementationType;
            if (implementationType is null ||
                descriptor.IsKeyedService ||
                implementationType == typeof(object) ||
                implementationType == descriptor.ServiceType ||
                (_nonTypedServiceTypes is not null && _nonTypedServiceTypes.Contains(descriptor.ServiceType)))
            {
                if (implementationType is null && !descriptor.IsKeyedService)
                {
                    (_nonTypedServiceTypes ??= []).Add(descriptor.ServiceType);
                }

                // Best effort for descriptors that cannot be indexed by implementation type (for
                // example factory or instance registrations): still surface a lifetime conflict
                // instead of silently keeping the first registration.
                ThrowIfLifetimeConflict(descriptor);
                _services.TryAddEnumerable(descriptor);
                return;
            }

            var key = (descriptor.ServiceType, implementationType);
            if (_typedDescriptors.TryGetValue(key, out var existingLifetime))
            {
                if (existingLifetime != descriptor.Lifetime)
                {
                    ThrowConflictingRegistrationLifetime(descriptor, implementationType, existingLifetime);
                }

                return;
            }

            _typedDescriptors.Add(key, descriptor.Lifetime);
            _services.Add(descriptor);
        }

        private void ThrowIfLifetimeConflict(ServiceDescriptor descriptor)
        {
            if (descriptor.IsKeyedService)
            {
                return;
            }

            var implementationType = GetDescriptorImplementationType(descriptor);
            if (implementationType is null ||
                implementationType == typeof(object) ||
                implementationType == descriptor.ServiceType)
            {
                return;
            }

            for (var i = _services.Count - 1; i >= 0; i--)
            {
                var existing = _services[i];
                if (!existing.IsKeyedService &&
                    existing.ServiceType == descriptor.ServiceType &&
                    GetDescriptorImplementationType(existing) == implementationType)
                {
                    if (existing.Lifetime != descriptor.Lifetime)
                    {
                        ThrowConflictingRegistrationLifetime(descriptor, implementationType, existing.Lifetime);
                    }

                    return;
                }
            }
        }

        public void AddBehaviorDescriptor(ServiceDescriptor behavior)
        {
            var implementationType = behavior.ImplementationType;
            if (implementationType is not null &&
                !behavior.IsKeyedService &&
                implementationType != typeof(object) &&
                implementationType != behavior.ServiceType &&
                (_nonTypedServiceTypes is null || !_nonTypedServiceTypes.Contains(behavior.ServiceType)))
            {
                var key = (behavior.ServiceType, implementationType);
                if (_typedDescriptors.TryGetValue(key, out var existingLifetime))
                {
                    if (existingLifetime != behavior.Lifetime)
                    {
                        ThrowConflictingBehaviorLifetime(behavior, existingLifetime);
                    }

                    return;
                }

                _typedDescriptors.Add(key, behavior.Lifetime);
                _services.Add(behavior);
                return;
            }

            if (implementationType is null && !behavior.IsKeyedService)
            {
                (_nonTypedServiceTypes ??= []).Add(behavior.ServiceType);
            }

            ServiceCollectionExtensions.AddBehaviorDescriptor(_services, behavior);
        }
    }

    internal static void ValidateOptions(SimpleMediatorOptions options)
    {
#if NETSTANDARD2_0
        // The generic Enum.IsDefined overload is not available on netstandard2.0.
        if (!Enum.IsDefined(typeof(ServiceLifetime), options.DefaultLifetime))
        {
            throw new ArgumentException("DefaultLifetime must be a defined ServiceLifetime value.");
        }

        if (!Enum.IsDefined(typeof(NotificationPublishStrategy), options.NotificationPublishStrategy))
        {
            throw new ArgumentException("NotificationPublishStrategy must be a defined NotificationPublishStrategy value.");
        }
#else
        if (!Enum.IsDefined(options.DefaultLifetime))
        {
            throw new ArgumentException("DefaultLifetime must be a defined ServiceLifetime value.");
        }

        if (!Enum.IsDefined(options.NotificationPublishStrategy))
        {
            throw new ArgumentException("NotificationPublishStrategy must be a defined NotificationPublishStrategy value.");
        }
#endif

        ThrowHelper.ThrowIfNegativeOrZero(options.OpenGenericResolutionCacheCapacity);
    }

    /// <summary>
    /// Creates or merges the configuration singleton. <paramref name="generated"/> is the
    /// source-generated dispatch table for <c>AddSimpleMediatorGenerated</c>, or <c>null</c> for the
    /// reflection-based <c>AddSimpleMediator</c>, which also enables reflection dispatch.
    /// </summary>
    internal static MediatorConfiguration MergeConfiguration(
        IServiceCollection services,
        SimpleMediatorOptions options,
        List<OpenGenericHandlerRegistration> customOpenGenericRequestHandlers,
        GeneratedMediatorRegistry? generated)
    {
        var reflectionDispatch = generated is null;

        var existingDescriptor = services.FirstOrDefault(descriptor =>
            !descriptor.IsKeyedService && descriptor.ServiceType == typeof(MediatorConfiguration));

        if (existingDescriptor?.ImplementationInstance is MediatorConfiguration existing)
        {
            var strategy = options.HasCustomPublishStrategy
                ? options.NotificationPublishStrategy
                : existing.NotificationPublishStrategy;

            var capacity = options.HasCustomCacheCapacity
                ? options.OpenGenericResolutionCacheCapacity
                : existing.ResolutionCacheCapacity;

            var enableTelemetry = options.HasCustomEnableTelemetry
                ? options.EnableTelemetry
                : existing.EnableTelemetry;

            var mergedHandlers = new List<OpenGenericHandlerRegistration>(
                existing.CustomOpenGenericRequestHandlers.Count + customOpenGenericRequestHandlers.Count);
            var handlerLifetimes = new Dictionary<Type, ServiceLifetime>(
                existing.CustomOpenGenericRequestHandlers.Count + customOpenGenericRequestHandlers.Count);

            foreach (var registration in existing.CustomOpenGenericRequestHandlers)
            {
                if (!handlerLifetimes.ContainsKey(registration.ImplementationType))
                {
                    handlerLifetimes.Add(registration.ImplementationType, registration.Lifetime);
                    mergedHandlers.Add(registration);
                }
            }

            foreach (var registration in customOpenGenericRequestHandlers)
            {
                if (handlerLifetimes.TryGetValue(registration.ImplementationType, out var existingLifetime))
                {
                    if (existingLifetime != registration.Lifetime)
                    {
                        throw new InvalidOperationException(
                            $"Open-generic request handler '{registration.ImplementationType.FullName}' is registered with conflicting " +
                            $"lifetimes ({existingLifetime} and {registration.Lifetime}) across AddSimpleMediator calls. " +
                            "Align DefaultLifetime across modules, or exclude the handler from one of the registrations.");
                    }

                    continue;
                }

                handlerLifetimes.Add(registration.ImplementationType, registration.Lifetime);
                mergedHandlers.Add(registration);
            }

            if (options.HasCustomRequireScopedMediator &&
                existing.RequireScopedMediatorIsExplicit &&
                existing.RequireScopedMediator != options.RequireScopedMediator)
            {
                throw new InvalidOperationException(
                    "SimpleMediatorOptions.RequireScopedMediator is set to conflicting values by different " +
                    "AddSimpleMediator calls. The root-mediator guard applies to the whole application, so one " +
                    "module cannot disable it for the others: set it in a single place, or to the same value everywhere.");
            }

            var requireScopedMediator = options.HasCustomRequireScopedMediator
                ? options.RequireScopedMediator
                : existing.RequireScopedMediator;

            var validationRequested = existing.ValidationRequested || options.ValidateOnBuild || services.Any(d => !d.IsKeyedService && d.ServiceType == typeof(ValidationRequestedMarker));
            var configuration = new MediatorConfiguration(
                strategy,
                mergedHandlers,
                capacity,
                validationRequested,
                requireScopedMediator,
                existing.RequireScopedMediatorIsExplicit || options.HasCustomRequireScopedMediator,
                Merge(existing.GeneratedRequestWrappers, generated?.RequestWrappers),
                Merge(existing.GeneratedStreamRequestWrappers, generated?.StreamRequestWrappers),
                Merge(existing.GeneratedNotificationWrappers, generated?.NotificationWrappers),
                existing.AllowsReflectionDispatch || reflectionDispatch,
                enableTelemetry);

            services.Remove(existingDescriptor);
            services.AddSingleton(configuration);
            return configuration;
        }

        var initialConfiguration = new MediatorConfiguration(
            options.NotificationPublishStrategy,
            customOpenGenericRequestHandlers,
            options.OpenGenericResolutionCacheCapacity,
            options.ValidateOnBuild || services.Any(d => !d.IsKeyedService && d.ServiceType == typeof(ValidationRequestedMarker)),
            options.RequireScopedMediator,
            options.HasCustomRequireScopedMediator,
            generated?.RequestWrappers,
            generated?.StreamRequestWrappers,
            generated?.NotificationWrappers,
            reflectionDispatch,
            options.EnableTelemetry);
        services.AddSingleton(initialConfiguration);
        return initialConfiguration;
    }

    private static IReadOnlyDictionary<TKey, TValue>? Merge<TKey, TValue>(
        IReadOnlyDictionary<TKey, TValue>? existing,
        IReadOnlyDictionary<TKey, TValue>? added)
        where TKey : notnull
    {
        if (existing is null || existing.Count == 0)
        {
            return added;
        }

        if (added is null || added.Count == 0)
        {
            return existing;
        }

        var merged = new Dictionary<TKey, TValue>();
        foreach (var entry in existing)
        {
            merged[entry.Key] = entry.Value;
        }

        foreach (var entry in added)
        {
            merged[entry.Key] = entry.Value;
        }

        return merged;
    }
}
