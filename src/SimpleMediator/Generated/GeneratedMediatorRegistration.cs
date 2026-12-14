using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SimpleMediator.Configuration;
using SimpleMediator.Core;
using SimpleMediator.Infrastructure;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Generated;

/// <summary>
/// Registration entry point called by the <c>AddSimpleMediatorGenerated</c> extension method that the
/// SimpleMediator source generator emits into the consuming project.
/// </summary>
/// <remarks>
/// Infrastructure for generated code; not intended to be called directly. Unlike the reflection-based
/// <see cref="ServiceCollectionExtensions.AddSimpleMediator(IServiceCollection, Action{SimpleMediatorOptions})"/>,
/// this path performs no assembly scanning and closes no generic type at runtime, so it is safe for
/// trimming and Native AOT.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedMediatorRegistration
{
    /// <summary>
    /// Registers SimpleMediator from a compile-time generated registration table.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Optional options callback. Only assemblies scanned by the generator may be passed to <see cref="SimpleMediatorOptions.RegisterAssembly(System.Reflection.Assembly)"/>.</param>
    /// <param name="populate">Generated callback that fills the registration table.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection Register(
        IServiceCollection services,
        Action<SimpleMediatorOptions>? configure,
        Action<GeneratedMediatorRegistry> populate)
    {
        ThrowHelper.ThrowIfNull(services);
        ThrowHelper.ThrowIfNull(populate);

        var options = new SimpleMediatorOptions();
        configure?.Invoke(options);
        ServiceCollectionExtensions.ValidateOptions(options);

        var registry = new GeneratedMediatorRegistry();
        populate(registry);

        foreach (var assembly in options.Assemblies)
        {
            if (!registry.ScannedAssemblies.Contains(assembly))
            {
                throw new InvalidOperationException(
                    $"Assembly '{assembly.FullName}' was passed to RegisterAssembly but was not scanned by the SimpleMediator " +
                    "source generator. The generator scans the current project and every assembly passed to RegisterAssembly " +
                    "as 'typeof(SomeType).Assembly' (or Assembly.GetExecutingAssembly()); an assembly computed at runtime " +
                    "cannot be scanned at compile time. Use the reflection-based AddSimpleMediator for runtime-selected assemblies.");
            }
        }

        ServiceCollectionExtensions.AddMediatorServices(services);
        var registrationIndex = new ServiceCollectionExtensions.ServiceRegistrationIndex(services);

        // Same selection and order as assembly scanning: assemblies in RegisterAssembly order, types in
        // ordinal full-name order within an assembly (the generator emits them sorted), filtered by the
        // assembly's predicate, registered with the default lifetime.
        foreach (var assembly in options.Assemblies)
        {
            if (!registry.HandlersByAssembly.TryGetValue(assembly, out var assemblyHandlers))
            {
                continue;
            }

            options.AssemblyFilters.TryGetValue(assembly, out var filter);
            foreach (var (declaredType, descriptor) in assemblyHandlers)
            {
                if (filter is null || filter(declaredType))
                {
                    registrationIndex.TryAddEnumerable(descriptor(options.DefaultLifetime));
                }
            }
        }

        // Behaviors stay opt-in and ordered exactly as with the reflection-based registration: the
        // generator pre-closes every behavior it can see, and only the ones passed to AddBehavior,
        // AddStreamBehavior, or AddNotificationBehavior are registered, in registration order.
        RegisterGeneratedBehaviors(registrationIndex, registry, options.Behaviors, options.DefaultLifetime, typeof(IPipelineBehavior<,>), "AddBehavior");
        RegisterGeneratedBehaviors(registrationIndex, registry, options.StreamBehaviors, options.DefaultLifetime, typeof(IStreamPipelineBehavior<,>), "AddStreamBehavior");
        RegisterGeneratedBehaviors(registrationIndex, registry, options.NotificationBehaviors, options.DefaultLifetime, typeof(INotificationBehavior<>), "AddNotificationBehavior");

        var configuration = ServiceCollectionExtensions.MergeConfiguration(
            services,
            options,
            new List<OpenGenericHandlerRegistration>(),
            registry);

        if (configuration.ValidationRequested)
        {
            ValidateSingleRequestHandler(services);
        }

        return services;
    }

    private static void RegisterGeneratedBehaviors(
        ServiceCollectionExtensions.ServiceRegistrationIndex registrationIndex,
        GeneratedMediatorRegistry registry,
        List<Type> behaviorTypes,
        ServiceLifetime lifetime,
        Type expectedBehaviorInterface,
        string methodName)
    {
        foreach (var behaviorType in behaviorTypes)
        {
            if (!registry.Behaviors.TryGetValue(behaviorType, out var behaviors))
            {
                // A known behavior whose constraints matched no message at compile time has no closed
                // descriptor to add; it is not a wiring error.
                if (registry.KnownBehaviors.Contains(behaviorType))
                {
                    continue;
                }

                throw new InvalidOperationException(
                    $"Pipeline behavior '{behaviorType.FullName}' is not known to the SimpleMediator source generator. " +
                    $"Declare it in the project that calls AddSimpleMediatorGenerated, or pass it to {methodName} as a " +
                    "typeof(...) literal so the generator can close it at compile time.");
            }

            foreach (var behavior in behaviors)
            {
                var descriptor = behavior(lifetime);
                if (descriptor.ServiceType.IsGenericType &&
                    descriptor.ServiceType.GetGenericTypeDefinition() == expectedBehaviorInterface)
                {
                    registrationIndex.AddBehaviorDescriptor(descriptor);
                }
            }
        }
    }

    // The trim-safe subset of ValidateSimpleMediator: the generator already rejects duplicate handlers
    // it can see, this also covers handlers registered by hand next to the generated ones.
    private static void ValidateSingleRequestHandler(IServiceCollection services)
    {
        var requestKeys = new HashSet<(Type Request, Type Response)>();
        var streamKeys = new HashSet<Type>();
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            // Generated dispatch uses the ordinary (non-keyed) service lookup, so keyed
            // handlers do not participate in duplicate detection.
            if (descriptor.IsKeyedService)
            {
                continue;
            }

            var serviceType = descriptor.ServiceType;
            if (OpenGenericRegistrationRules.IsClosedRequestHandler(serviceType))
            {
                // A request served by a Task handler and a ValueTask handler is still one logical
                // handler slot, so both interface shapes must normalize to the same key.
                if (!requestKeys.Add(OpenGenericRegistrationRules.GetRequestHandlerKey(serviceType)))
                {
                    throw new RequestHandlerResolutionException(
                        $"Multiple request handlers registered for '{serviceType.FullName}'. A request can only have one handler.");
                }
            }
            else if (OpenGenericRegistrationRules.IsClosedStreamRequestHandler(serviceType) &&
                     !streamKeys.Add(serviceType))
            {
                throw new RequestHandlerResolutionException(
                    $"Multiple request handlers registered for '{serviceType.FullName}'. A request can only have one handler.");
            }
        }
    }
}
