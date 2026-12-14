using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Core;
using SimpleMediator.Infrastructure;
using SimpleMediator.Interfaces;
using SimpleMediator;

namespace SimpleMediator.Configuration;

/// <summary>
/// Validates request-handler, open-generic, behavior, and concrete implementation
/// registrations before the service provider is built.
/// </summary>
internal static class MediatorRegistrationValidator
{
    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    internal static void Validate(IServiceCollection services)
    {
        var requestHandlerGroups = services
            // Mediator dispatch uses the ordinary (non-keyed) service lookup. Keyed handlers are
            // separate registrations and cannot make that lookup ambiguous.
            .Where(descriptor => !descriptor.IsKeyedService &&
                                 OpenGenericRegistrationRules.IsClosedRequestHandler(descriptor.ServiceType))
            .GroupBy(descriptor => OpenGenericRegistrationRules.GetRequestHandlerKey(descriptor.ServiceType))
            .ToList();

        foreach (var group in requestHandlerGroups)
        {
            if (group.Count() > 1)
            {
                throw new Core.RequestHandlerResolutionException(
                    $"Multiple request handlers registered for '{group.Key.Request.FullName}' with response " +
                    $"'{group.Key.Response.FullName}'. A request can only have one handler.");
            }
        }

        var streamRequestHandlerGroups = services
            .Where(descriptor => !descriptor.IsKeyedService &&
                                 OpenGenericRegistrationRules.IsClosedStreamRequestHandler(descriptor.ServiceType))
            .GroupBy(descriptor => descriptor.ServiceType)
            .ToList();

        foreach (var group in streamRequestHandlerGroups)
        {
            if (group.Count() > 1)
            {
                throw new Core.RequestHandlerResolutionException(
                    $"Multiple stream request handlers registered for '{group.Key.FullName}'. A stream request can only have one handler.");
            }
        }

        ValidateRegistrationShape(services);
        ValidateScannedOpenGenericHandlerConflicts(services, requestHandlerGroups, streamRequestHandlerGroups);
        ValidateNativeOpenGenericHandlers(services, requestHandlerGroups, streamRequestHandlerGroups);
        ValidateOpenGenericHandlerOverlaps(services);
    }

    /// <summary>
    /// Trim- and AOT-safe subset of <see cref="Validate"/> used by <c>AddSimpleMediatorGenerated</c>
    /// when <c>ValidateOnBuild</c> is enabled: checks duplicate closed handlers, concrete
    /// implementation activation rules, and basic open-generic descriptor shapes without reflection
    /// over unannotated types or runtime <see cref="Type.MakeGenericType"/>.
    /// </summary>
    internal static void ValidateGenerated(IServiceCollection services)
    {
        var requestKeys = new HashSet<(Type Request, Type Response)>();
        var streamKeys = new HashSet<Type>();
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.IsKeyedService)
            {
                continue;
            }

            var serviceType = descriptor.ServiceType;
            if (OpenGenericRegistrationRules.IsClosedRequestHandler(serviceType))
            {
                if (!requestKeys.Add(OpenGenericRegistrationRules.GetRequestHandlerKey(serviceType)))
                {
                    throw new Core.RequestHandlerResolutionException(
                        $"Multiple request handlers registered for '{serviceType.FullName}'. A request can only have one handler.",
                        isResolutionError: true);
                }
            }
            else if (OpenGenericRegistrationRules.IsClosedStreamRequestHandler(serviceType) &&
                     !streamKeys.Add(serviceType))
            {
                throw new Core.RequestHandlerResolutionException(
                    $"Multiple stream request handlers registered for '{serviceType.FullName}'. A stream request can only have one handler.",
                    isResolutionError: true);
            }
        }

        ValidateConcreteImplementations(services);
        ValidateOpenGenericShapesTrimSafe(services);
    }

    private static void ValidateOpenGenericShapesTrimSafe(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.IsKeyedService ||
                descriptor.ImplementationType is not { IsGenericTypeDefinition: true } implementationType ||
                !descriptor.ServiceType.IsGenericType)
            {
                continue;
            }

            var serviceDefinition = descriptor.ServiceType.GetGenericTypeDefinition();
            if (!OpenGenericRegistrationRules.IsSupportedOpenGenericService(serviceDefinition))
            {
                continue;
            }

            if (!descriptor.ServiceType.ContainsGenericParameters)
            {
                throw new InvalidOperationException(
                    $"Open-generic implementation '{implementationType.FullName}' cannot be registered for closed service '{descriptor.ServiceType.FullName}'.");
            }

            if (implementationType.IsAbstract || implementationType.IsInterface)
            {
                throw new InvalidOperationException(
                    $"Open-generic handler or behavior '{implementationType.FullName}' must be concrete.");
            }

            if (!implementationType.IsValueType &&
                implementationType.GetConstructors(BindingFlags.Instance | BindingFlags.Public).Length == 0)
            {
                throw new InvalidOperationException(
                    $"Open-generic handler or behavior '{implementationType.FullName}' must expose a public constructor.");
            }
        }
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    internal static void ValidateRegistrationShape(IServiceCollection services)
    {
        ValidateScannedOpenGenericHandlers(services);
        ValidateOpenGenericRegistrations(services);
        ValidateConcreteImplementations(services);
        // Structural, and cheap enough to always run: a singleton custom-mapped handler holding a
        // scoped dependency is a guaranteed production failure, so it must not wait for opt-in
        // validation the way duplicate-handler conflicts do.
        ValidateSingletonCustomOpenGenericHandlers(services);
    }

    /// <summary>
    /// A custom-mapped open-generic request handler is activated by SimpleMediator rather than by
    /// the container, so a <see cref="ServiceLifetime.Singleton"/> registration cannot be honoured
    /// the way DI honours it for closed handlers: the handler is built once and reused forever, and
    /// any scoped or transient constructor dependency it captures stays alive after the scope that
    /// produced it has been disposed. Reject that combination at startup with an actionable message
    /// instead of shipping a handler that holds a disposed <c>DbContext</c>.
    /// </summary>
    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    private static void ValidateSingletonCustomOpenGenericHandlers(IServiceCollection services)
    {
        var configuration = GetConfiguration(services);
        if (configuration is null)
        {
            return;
        }

        foreach (var registration in DistinctByImplementationType(configuration.CustomOpenGenericRequestHandlers))
        {
            if (registration.Lifetime == ServiceLifetime.Singleton)
            {
                ValidateSingletonConstructorDependencies(
                    services, registration.ImplementationType, registration.ImplementationType, new HashSet<Type>());
            }
        }
    }

    /// <summary>
    /// The constructors Microsoft DI may use to build <paramref name="implementationType"/>: the one
    /// marked with <see cref="ActivatorUtilitiesConstructorAttribute"/> when present, otherwise every
    /// public constructor. Checking all of them is deliberately conservative — a lifetime error in any
    /// constructor the container could pick is still a latent production failure.
    /// </summary>
    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    private static ConstructorInfo[] CandidateConstructors(Type implementationType)
    {
        var constructors = implementationType.GetConstructors(BindingFlags.Instance | BindingFlags.Public);
        var marked = constructors.Where(constructor => constructor.IsDefined(typeof(ActivatorUtilitiesConstructorAttribute), false)).ToArray();
        return marked.Length > 0 ? marked : constructors;
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    private static void ValidateSingletonConstructorDependencies(
        IServiceCollection services, Type handlerType, Type implementationType, HashSet<Type> visited)
    {
        if (!visited.Add(implementationType))
        {
            return;
        }

        foreach (var constructor in CandidateConstructors(implementationType))
        {
            foreach (var parameter in constructor.GetParameters())
            {
                var keyed = parameter.GetCustomAttribute<FromKeyedServicesAttribute>();
                ValidateSingletonDependency(services, handlerType, parameter.ParameterType,
                    keyed is not null, keyed?.Key, visited);
            }
        }
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    private static void ValidateSingletonDependency(
        IServiceCollection services, Type handlerType, Type dependencyType,
        bool isKeyed, object? serviceKey, HashSet<Type> visited)
    {
        // A dependency on IEnumerable<T> receives every registration of T.
        var isEnumerable = dependencyType.IsGenericType &&
                           dependencyType.GetGenericTypeDefinition() == typeof(IEnumerable<>);
        var serviceType = isEnumerable ? dependencyType.GetGenericArguments()[0] : dependencyType;

        if (serviceType.IsGenericParameter)
        {
            throw UnknowableDependency(handlerType, dependencyType);
        }

        var descriptors = FindDescriptors(services, serviceType, isKeyed, serviceKey, isEnumerable);
        if (descriptors.Count == 0)
        {
            if (serviceType.ContainsGenericParameters)
            {
                throw UnknowableDependency(handlerType, dependencyType);
            }

            return;
        }

        // Microsoft DI resolves a single service from the LAST registration; an enumerable receives all.
        IEnumerable<ServiceDescriptor> relevant = isEnumerable ? descriptors : [descriptors[descriptors.Count - 1]];
        if (serviceType.ContainsGenericParameters && serviceType.IsGenericType)
        {
            var closedOverrides = FindClosedGenericOverrides(services, serviceType, isKeyed, serviceKey);
            if (closedOverrides.Count > 0)
            {
                relevant = relevant.Concat(closedOverrides);
            }
        }

        foreach (var descriptor in relevant)
        {
            if (descriptor.Lifetime is ServiceLifetime.Scoped or ServiceLifetime.Transient)
            {
                throw new InvalidOperationException(
                    $"Open-generic request handler '{handlerType.FullName}' is registered as a Singleton, but its " +
                    $"dependency graph includes '{dependencyType.FullName ?? dependencyType.Name}', which is registered as " +
                    $"{descriptor.Lifetime}. SimpleMediator builds this handler once and reuses it for the whole " +
                    "application, so it would capture — and outlive — that dependency. Use ServiceLifetime.Scoped " +
                    "(or Transient) for this handler, or register a closed handler instead.");
            }

            var implementation = descriptor.IsKeyedService ? descriptor.KeyedImplementationType : descriptor.ImplementationType;
            if (implementation is not null)
            {
                ValidateSingletonConstructorDependencies(services, handlerType, implementation, visited);
            }
        }
    }

    // Enumerable.DistinctBy is not available on netstandard2.0.
    private static IEnumerable<OpenGenericHandlerRegistration> DistinctByImplementationType(IReadOnlyList<OpenGenericHandlerRegistration> registrations)
    {
        var seen = new HashSet<Type>();
        foreach (var registration in registrations)
        {
            if (seen.Add(registration.ImplementationType))
            {
                yield return registration;
            }
        }
    }

    /// <summary>
    /// Registrations that can satisfy <paramref name="serviceType"/>: exact matches, or — for a
    /// constructed generic such as <c>ILogger&lt;Handler&lt;T&gt;&gt;</c> — registrations of its
    /// open-generic definition (<c>ILogger&lt;&gt;</c>). Returned in registration order.
    ///
    /// For keyed services, also includes AnyKey registrations as a fallback, matching Microsoft DI's
    /// resolution semantics.
    /// </summary>
    private static List<ServiceDescriptor> FindDescriptors(
        IServiceCollection services, Type serviceType, bool isKeyed, object? serviceKey, bool isEnumerable)
    {
        var definition = serviceType.IsGenericType ? serviceType.GetGenericTypeDefinition() : null;
        var hasAnyKeyFallback = isKeyed && serviceKey is not null && !Equals(serviceKey, KeyedService.AnyKey);

        if (isEnumerable)
        {
            return services.Where(descriptor =>
                descriptor.IsKeyedService == isKeyed &&
                (!isKeyed ||
                 Equals(descriptor.ServiceKey, serviceKey) ||
                 (hasAnyKeyFallback && Equals(descriptor.ServiceKey, KeyedService.AnyKey))) &&
                (descriptor.ServiceType == serviceType || (definition is not null && descriptor.ServiceType == definition))).ToList();
        }

        // Match Microsoft DI's single-service resolution precedence:
        // 1. Exact serviceType with exact key
        // 2. Exact serviceType with AnyKey fallback (when keyed)
        // 3. Open-generic definition with exact key
        // 4. Open-generic definition with AnyKey fallback (when keyed)
        var exact = services.Where(descriptor =>
            descriptor.IsKeyedService == isKeyed &&
            (!isKeyed || Equals(descriptor.ServiceKey, serviceKey)) &&
            descriptor.ServiceType == serviceType).ToList();
        if (exact.Count > 0)
        {
            return exact;
        }

        if (hasAnyKeyFallback)
        {
            var anyKeyExact = services.Where(descriptor =>
                descriptor.IsKeyedService &&
                Equals(descriptor.ServiceKey, KeyedService.AnyKey) &&
                descriptor.ServiceType == serviceType).ToList();
            if (anyKeyExact.Count > 0)
            {
                return anyKeyExact;
            }
        }

        if (definition is null)
        {
            return exact;
        }

        var open = services.Where(descriptor =>
            descriptor.IsKeyedService == isKeyed &&
            (!isKeyed || Equals(descriptor.ServiceKey, serviceKey)) &&
            descriptor.ServiceType == definition).ToList();
        if (open.Count > 0)
        {
            return open;
        }

        if (hasAnyKeyFallback)
        {
            return services.Where(descriptor =>
                descriptor.IsKeyedService &&
                Equals(descriptor.ServiceKey, KeyedService.AnyKey) &&
                descriptor.ServiceType == definition).ToList();
        }

        return open;
    }

    private static List<ServiceDescriptor> FindClosedGenericOverrides(
        IServiceCollection services, Type openServicePattern, bool isKeyed, object? serviceKey)
    {
        var openGenericDefinition = openServicePattern.GetGenericTypeDefinition();

        // Exact match for the given key
        var exact = services.Where(descriptor => descriptor.IsKeyedService == isKeyed &&
            (!isKeyed || Equals(descriptor.ServiceKey, serviceKey)) &&
            descriptor.ServiceType.IsGenericType &&
            !descriptor.ServiceType.IsGenericTypeDefinition &&
            descriptor.ServiceType.GetGenericTypeDefinition() == openGenericDefinition &&
            OpenGenericMatcher.CanUnify(openServicePattern, descriptor.ServiceType)).ToList();

        // If not found and we have an explicit key, also check AnyKey fallback (Microsoft DI semantics)
        if (isKeyed && serviceKey is not null && !Equals(serviceKey, KeyedService.AnyKey))
        {
            var anyKeyMatches = services.Where(descriptor =>
                descriptor.IsKeyedService &&
                Equals(descriptor.ServiceKey, KeyedService.AnyKey) &&
                descriptor.ServiceType.IsGenericType &&
                !descriptor.ServiceType.IsGenericTypeDefinition &&
                descriptor.ServiceType.GetGenericTypeDefinition() == openGenericDefinition &&
                OpenGenericMatcher.CanUnify(openServicePattern, descriptor.ServiceType)).ToList();
            exact.AddRange(anyKeyMatches);
        }

        return exact;
    }

    private static InvalidOperationException UnknowableDependency(Type handlerType, Type dependencyType)
        => new(
            $"Open-generic request handler '{handlerType.FullName}' is registered as a Singleton, but its " +
            $"constructor depends on the open generic type '{dependencyType.Name}', and no open-generic " +
            "registration exists to read its lifetime from. A singleton custom-mapped open-generic handler " +
            "cannot have a dependency whose lifetime is only known once the type is closed. Register the " +
            "dependency as an open generic, use ServiceLifetime.Scoped (or Transient) for this handler, or " +
            "register it as a closed type.");

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    private static void ValidateScannedOpenGenericHandlers(IServiceCollection services)
    {
        var configuration = GetConfiguration(services);
        if (configuration is null)
        {
            return;
        }

        foreach (var registration in DistinctByImplementationType(configuration.CustomOpenGenericRequestHandlers))
        {
            var openHandler = registration.ImplementationType;
            ValidateOpenGenericImplementation(openHandler);

            if (!OpenGenericMatcher.CanInferOpenGenericRequestHandler(openHandler))
            {
                throw new InvalidOperationException(
                    $"Open-generic request handler '{openHandler.FullName}' has a request/response mapping that cannot be inferred. " +
                    "Every implementation type parameter must appear in the request or response pattern, or the handler must be registered as a closed type.");
            }
        }
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    private static void ValidateScannedOpenGenericHandlerConflicts(
        IServiceCollection services,
        IEnumerable<IGrouping<(Type Request, Type Response), ServiceDescriptor>> requestHandlerGroups,
        IEnumerable<IGrouping<Type, ServiceDescriptor>> streamRequestHandlerGroups)
    {
        var configuration = GetConfiguration(services);
        if (configuration is null)
        {
            return;
        }

        foreach (var group in requestHandlerGroups)
        {
            var typeArguments = new[] { group.Key.Request, group.Key.Response };
            foreach (var registration in configuration.CustomOpenGenericRequestHandlers)
            {
                var openHandler = registration.ImplementationType;
                if (OpenGenericMatcher.TryClose(openHandler, typeof(IRequestHandler<,>), typeArguments[0], typeArguments[1], out _) ||
                    OpenGenericMatcher.TryClose(openHandler, typeof(IValueTaskRequestHandler<,>), typeArguments[0], typeArguments[1], out _))
                {
                    throw new Core.RequestHandlerResolutionException(
                        $"Request '{typeArguments[0].FullName}' is matched by both a closed handler and the open-generic handler " +
                        $"'{openHandler.FullName}'. A request can only have one handler.");
                }
            }
        }

        foreach (var group in streamRequestHandlerGroups)
        {
            var typeArguments = group.Key.GetGenericArguments();
            foreach (var registration in configuration.CustomOpenGenericRequestHandlers)
            {
                var openHandler = registration.ImplementationType;
                if (OpenGenericMatcher.TryClose(openHandler, typeof(IStreamRequestHandler<,>), typeArguments[0], typeArguments[1], out _))
                {
                    throw new Core.RequestHandlerResolutionException(
                        $"Stream request '{typeArguments[0].FullName}' is matched by both a closed handler and the open-generic handler " +
                        $"'{openHandler.FullName}'. A stream request can only have one handler.");
                }
            }
        }
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    private static void ValidateNativeOpenGenericHandlers(
        IServiceCollection services,
        IEnumerable<IGrouping<(Type Request, Type Response), ServiceDescriptor>> requestHandlerGroups,
        IEnumerable<IGrouping<Type, ServiceDescriptor>> streamRequestHandlerGroups)
    {
        var nativeOpenGenericHandlers = services
            .Where(descriptor => !descriptor.IsKeyedService &&
                                 (descriptor.ServiceType == typeof(IRequestHandler<,>) ||
                                  descriptor.ServiceType == typeof(IValueTaskRequestHandler<,>))
                                 && descriptor.ImplementationType is { IsGenericTypeDefinition: true })
            .ToArray();

        foreach (var group in requestHandlerGroups)
        {
            var requestType = group.Key.Request;
            var responseType = group.Key.Response;
            var matchingOpenHandler = nativeOpenGenericHandlers.FirstOrDefault(descriptor =>
                CanCloseNativeOpenGenericHandler(descriptor.ImplementationType!, descriptor.ServiceType, requestType, responseType));

            if (matchingOpenHandler is not null)
            {
                throw new Core.RequestHandlerResolutionException(
                    $"Request '{requestType.FullName}' is matched by both a closed handler and the native open-generic DI handler " +
                    $"'{matchingOpenHandler.ImplementationType!.FullName}'. A request can only have one handler.");
            }
        }

        var nativeOpenGenericStreamHandlers = services
            .Where(descriptor => !descriptor.IsKeyedService &&
                                 descriptor.ServiceType == typeof(IStreamRequestHandler<,>) &&
                                 descriptor.ImplementationType is { IsGenericTypeDefinition: true })
            .ToArray();

        foreach (var group in streamRequestHandlerGroups)
        {
            var typeArguments = group.Key.GetGenericArguments();
            var requestType = typeArguments[0];
            var responseType = typeArguments[1];
            var matchingOpenHandler = nativeOpenGenericStreamHandlers.FirstOrDefault(descriptor =>
                CanCloseNativeOpenGenericHandler(descriptor.ImplementationType!, descriptor.ServiceType, requestType, responseType));

            if (matchingOpenHandler is not null)
            {
                throw new Core.RequestHandlerResolutionException(
                    $"Stream request '{requestType.FullName}' is matched by both a closed handler and the native open-generic DI handler " +
                    $"'{matchingOpenHandler.ImplementationType!.FullName}'. A stream request can only have one handler.");
            }
        }
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    private static void ValidateOpenGenericHandlerOverlaps(IServiceCollection services)
    {
        var nativeRequestHandlers = services
            .Where(descriptor => !descriptor.IsKeyedService &&
                                 (descriptor.ServiceType == typeof(IRequestHandler<,>) ||
                                  descriptor.ServiceType == typeof(IValueTaskRequestHandler<,>)) &&
                                 descriptor.ImplementationType is { IsGenericTypeDefinition: true })
            .Select(descriptor => descriptor.ImplementationType!)
            .ToList();

        var nativeStreamHandlers = services
            .Where(descriptor => !descriptor.IsKeyedService &&
                                 descriptor.ServiceType == typeof(IStreamRequestHandler<,>) &&
                                 descriptor.ImplementationType is { IsGenericTypeDefinition: true })
            .Select(descriptor => descriptor.ImplementationType!)
            .ToList();

        var customHandlers = GetConfiguration(services)?.CustomOpenGenericRequestHandlers ?? Array.Empty<OpenGenericHandlerRegistration>();
        var customRequestHandlers = new List<(Type Handler, string CanonicalPattern, bool HasConstraints)>();
        var customStreamHandlers = new List<(Type Handler, string CanonicalPattern, bool HasConstraints)>();

        foreach (var registration in DistinctByImplementationType(customHandlers))
        {
            var openHandler = registration.ImplementationType;
            var hasConstraints = HasNonTrivialTypeParameterConstraints(openHandler);
            var perHandlerRequestPatterns = new HashSet<string>(StringComparer.Ordinal);

            foreach (var iface in openHandler.GetInterfaces())
            {
                if (!iface.IsGenericType)
                {
                    continue;
                }

                var def = iface.GetGenericTypeDefinition();
                if (def == typeof(IRequestHandler<,>) || def == typeof(IValueTaskRequestHandler<,>))
                {
                    var canonical = CanonicalizeInterfacePattern(openHandler, iface);
                    if (!perHandlerRequestPatterns.Add(canonical))
                    {
                        throw new Core.RequestHandlerResolutionException(
                            $"Open-generic request handler '{openHandler.FullName}' implements multiple request-handler interfaces for the same request pattern. A request can only have one handler.");
                    }

                    customRequestHandlers.Add((openHandler, canonical, hasConstraints));
                }
                else if (def == typeof(IStreamRequestHandler<,>))
                {
                    customStreamHandlers.Add((openHandler, CanonicalizeInterfacePattern(openHandler, iface), hasConstraints));
                }
            }
        }

        ValidateNativeAndCustomGroupOverlaps(nativeRequestHandlers, customRequestHandlers, typeof(IRequest<>), isStream: false);
        ValidateNativeAndCustomGroupOverlaps(nativeStreamHandlers, customStreamHandlers, typeof(IStreamRequest<>), isStream: true);
    }

    private static void ValidateNativeAndCustomGroupOverlaps(
        List<Type> nativeHandlers,
        List<(Type Handler, string CanonicalPattern, bool HasConstraints)> customHandlers,
        Type baseRequestInterfaceDefinition,
        bool isStream)
    {
        var kindLabel = isStream ? "stream request" : "request";

        // Duplicate registration of the same native open-generic handler implementation (for example
        // registered twice or registered for both IRequestHandler<,> and IValueTaskRequestHandler<,>).
        var seenNative = new HashSet<Type>();
        foreach (var nativeHandler in nativeHandlers)
        {
            if (!seenNative.Add(nativeHandler))
            {
                throw new Core.RequestHandlerResolutionException(
                    $"Open-generic {kindLabel} handler '{nativeHandler.FullName}' is registered more than once. A {kindLabel} can only have one handler.");
            }
        }

        var unconstrainedNative = nativeHandlers.FirstOrDefault(handler =>
            IsUnconstrainedNativeOpenGenericHandler(handler, baseRequestInterfaceDefinition));
        if (unconstrainedNative is not null && (nativeHandlers.Count > 1 || customHandlers.Count > 0))
        {
            var conflicting = nativeHandlers.FirstOrDefault(h => h != unconstrainedNative)
                              ?? customHandlers[0].Handler;
            throw new Core.RequestHandlerResolutionException(
                $"Unconstrained open-generic {kindLabel} handler '{unconstrainedNative.FullName}' conflicts with open-generic handler '{conflicting.FullName}'. A {kindLabel} can only have one handler.");
        }

        for (var i = 0; i < customHandlers.Count; i++)
        {
            for (var j = i + 1; j < customHandlers.Count; j++)
            {
                if (string.Equals(customHandlers[i].CanonicalPattern, customHandlers[j].CanonicalPattern, StringComparison.Ordinal) &&
                    (!customHandlers[i].HasConstraints || !customHandlers[j].HasConstraints))
                {
                    throw new Core.RequestHandlerResolutionException(
                        $"Open-generic {kindLabel} handlers '{customHandlers[i].Handler.FullName}' and '{customHandlers[j].Handler.FullName}' match the same {kindLabel} pattern. A {kindLabel} can only have one handler.");
                }
            }
        }
    }

    private static bool IsUnconstrainedNativeOpenGenericHandler(Type openHandler, Type baseRequestInterfaceDefinition)
    {
        var typeParams = openHandler.GetGenericArguments();
        if (typeParams.Length != 2)
        {
            return false;
        }

        var tRequest = typeParams[0];
        var tResponse = typeParams[1];
        const GenericParameterAttributes SpecialMask = GenericParameterAttributes.SpecialConstraintMask;
        if ((tRequest.GenericParameterAttributes & SpecialMask) != GenericParameterAttributes.None ||
            (tResponse.GenericParameterAttributes & SpecialMask) != GenericParameterAttributes.None ||
            tResponse.GetGenericParameterConstraints().Length != 0)
        {
            return false;
        }

        foreach (var constraint in tRequest.GetGenericParameterConstraints())
        {
            if (constraint == typeof(object))
            {
                continue;
            }

            if (constraint.IsGenericType &&
                constraint.GetGenericTypeDefinition() == baseRequestInterfaceDefinition &&
                constraint.GetGenericArguments()[0] == tResponse)
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool HasNonTrivialTypeParameterConstraints(Type openHandler)
    {
        foreach (var param in openHandler.GetGenericArguments())
        {
            if ((param.GenericParameterAttributes & GenericParameterAttributes.SpecialConstraintMask) != GenericParameterAttributes.None)
            {
                return true;
            }

            if (param.GetGenericParameterConstraints().Any(static c => c != typeof(object)))
            {
                return true;
            }
        }

        return false;
    }

    private static string CanonicalizeInterfacePattern(Type openHandler, Type implementedInterface)
    {
        var args = implementedInterface.GetGenericArguments();

        // Normalize type parameters by their first occurrence in the implemented interface pattern
        // (request first, then response), not by the handler's declaration order. This makes
        // Request<T, U>|T and Request<U, T>|U alpha-equivalent even when the handler declares its
        // generic parameters as <T, U> in both cases.
        var paramMapping = new Dictionary<Type, string>(openHandler.GetGenericArguments().Length);

        return CanonicalizePatternType(args[0], paramMapping) + "|" + CanonicalizePatternType(args[1], paramMapping);
    }

    private static string CanonicalizePatternType(Type pattern, Dictionary<Type, string> paramMapping)
    {
        if (pattern.IsGenericParameter)
        {
            if (!paramMapping.TryGetValue(pattern, out var canonical))
            {
                canonical = "$" + paramMapping.Count;
                paramMapping.Add(pattern, canonical);
            }

            return canonical;
        }

        if (pattern.IsArray)
        {
            return CanonicalizePatternType(pattern.GetElementType()!, paramMapping) + "[" + pattern.GetArrayRank() + "]";
        }

        if (pattern.IsGenericType)
        {
            var def = pattern.GetGenericTypeDefinition();
            var renderedArgs = string.Join(",", pattern.GetGenericArguments().Select(arg => CanonicalizePatternType(arg, paramMapping)));
            return (def.FullName ?? def.Name) + "<" + renderedArgs + ">";
        }

        return pattern.FullName ?? pattern.Name;
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    private static void ValidateOpenGenericRegistrations(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.IsKeyedService ||
                descriptor.ImplementationType is not { IsGenericTypeDefinition: true } implementationType ||
                !descriptor.ServiceType.IsGenericType)
            {
                continue;
            }

            var serviceDefinition = descriptor.ServiceType.GetGenericTypeDefinition();
            if (!OpenGenericRegistrationRules.IsSupportedOpenGenericService(serviceDefinition))
            {
                continue;
            }

            if (!descriptor.ServiceType.ContainsGenericParameters)
            {
                throw new InvalidOperationException(
                    $"Open-generic implementation '{implementationType.FullName}' cannot be registered for closed service '{descriptor.ServiceType.FullName}'.");
            }

            if (OpenGenericRegistrationRules.FindImplementedInterface(implementationType, serviceDefinition) is null)
            {
                throw new InvalidOperationException(
                    $"Open-generic implementation '{implementationType.FullName}' does not implement '{serviceDefinition.FullName}'.");
            }

            if (!OpenGenericRegistrationRules.CanRegisterAnyWithNativeResolution(
                    implementationType,
                    serviceDefinition))
            {
                throw new InvalidOperationException(
                    $"Open-generic handler or behavior '{implementationType.FullName}' cannot be closed by Microsoft DI: " +
                    "its type parameters must line up 1:1 with the service interface, or it must be registered as a closed type.");
            }

            ValidateOpenGenericImplementation(implementationType);
        }
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    private static void ValidateOpenGenericImplementation(Type implementationType)
    {
        if (implementationType.IsAbstract || implementationType.IsInterface)
        {
            throw new InvalidOperationException(
                $"Open-generic handler or behavior '{implementationType.FullName}' must be concrete.");
        }

        if (!implementationType.IsValueType &&
            implementationType.GetConstructors(BindingFlags.Instance | BindingFlags.Public).Length == 0)
        {
            throw new InvalidOperationException(
                $"Open-generic handler or behavior '{implementationType.FullName}' must expose a public constructor.");
        }
    }

    private static void ValidateConcreteImplementations(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.IsKeyedService ||
                descriptor.ImplementationType is not { } implementationType ||
                implementationType.ContainsGenericParameters ||
                !descriptor.ServiceType.IsGenericType ||
                !OpenGenericRegistrationRules.IsSupportedOpenGenericService(descriptor.ServiceType.GetGenericTypeDefinition()))
            {
                continue;
            }

            if (implementationType.IsAbstract || implementationType.IsInterface)
            {
                throw new InvalidOperationException(
                    $"Handler or behavior implementation '{implementationType.FullName}' must be concrete.");
            }

            if (!descriptor.ServiceType.IsAssignableFrom(implementationType))
            {
                throw new InvalidOperationException(
                    $"Implementation '{implementationType.FullName}' does not implement service '{descriptor.ServiceType.FullName}'.");
            }

            var publicCtors = implementationType.GetConstructors(BindingFlags.Instance | BindingFlags.Public);
            if (publicCtors.Length == 0)
            {
                throw new InvalidOperationException(
                    $"Handler or behavior implementation '{implementationType.FullName}' must expose a public constructor.");
            }

            // Validate activation shape directly via reflection instead of calling
            // ActivatorUtilities.CreateFactory, which compiles and discards an Expression Tree
            // for every closed handler on every AddSimpleMediator call.
            ConstructorInfo? markedCtor = null;
            var markedCtorCount = 0;
            for (var i = 0; i < publicCtors.Length; i++)
            {
                if (publicCtors[i].IsDefined(typeof(ActivatorUtilitiesConstructorAttribute), inherit: false))
                {
                    markedCtor = publicCtors[i];
                    markedCtorCount++;
                }
            }

            if (markedCtorCount > 1)
            {
                throw new InvalidOperationException(
                    $"Handler or behavior implementation '{implementationType.FullName}' cannot be activated by Microsoft DI: " +
                    "multiple constructors are marked with '[ActivatorUtilitiesConstructor]'.");
            }

            if (!implementationType.IsValueType && (publicCtors.Length == 1 || markedCtorCount == 1))
            {
                var targetCtor = markedCtor ?? publicCtors[0];
                foreach (var parameter in targetCtor.GetParameters())
                {
                    var parameterType = parameter.ParameterType;
                    if (parameterType.IsByRef || parameterType.IsPointer
#if !NETSTANDARD2_0
                        || parameterType.IsByRefLike
#endif
                        )
                    {
                        throw new InvalidOperationException(
                            $"Handler or behavior implementation '{implementationType.FullName}' cannot be activated by Microsoft DI: " +
                            $"constructor parameter '{parameter.Name}' has unsupported type '{parameterType.FullName}'.");
                    }
                }
            }
        }
    }

    [RequiresUnreferencedCode(ServiceCollectionExtensions.ReflectionMessage)]
    [RequiresDynamicCode(ServiceCollectionExtensions.DynamicCodeMessage)]
    private static bool CanCloseNativeOpenGenericHandler(Type implementationType, Type serviceDefinition, Type requestType, Type responseType)
    {
        if (implementationType.GetGenericArguments().Length != 2)
        {
            return false;
        }

        Type closedImplementation;
        try
        {
            closedImplementation = implementationType.MakeGenericType(requestType, responseType);
        }
        catch (ArgumentException)
        {
            return false;
        }

        var closedService = serviceDefinition.MakeGenericType(requestType, responseType);
        return closedService.IsAssignableFrom(closedImplementation);
    }

    private static MediatorConfiguration? GetConfiguration(IServiceCollection services)
        => services
            .LastOrDefault(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(MediatorConfiguration))?
            .ImplementationInstance as MediatorConfiguration;
}
