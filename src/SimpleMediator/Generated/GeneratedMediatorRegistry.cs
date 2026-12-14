using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Configuration;
using SimpleMediator.Core;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Generated;

/// <summary>
/// Compile-time registration table populated by code emitted by the SimpleMediator source generator.
/// </summary>
/// <remarks>
/// Infrastructure for generated code; not intended to be called directly. Every member receives its
/// types as generic arguments, so the whole table is statically visible to the trimmer and to the
/// Native AOT compiler: no handler is discovered and no generic type is closed at runtime.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class GeneratedMediatorRegistry
{
    internal GeneratedMediatorRegistry()
    {
    }

    internal Dictionary<(Type Request, Type Response), Func<MediatorConfiguration?, object>> RequestWrappers { get; } = new();

    internal Dictionary<(Type Request, Type Response), Func<MediatorConfiguration?, object>> StreamRequestWrappers { get; } = new();

    internal Dictionary<Type, Func<MediatorConfiguration?, object>> NotificationWrappers { get; } = new();

    internal HashSet<Assembly> ScannedAssemblies { get; } = new();

    internal Dictionary<Assembly, List<(Type DeclaredType, Func<ServiceLifetime, ServiceDescriptor> Descriptor)>> HandlersByAssembly { get; } = new();

    private readonly HashSet<(Type DeclaredType, Func<ServiceLifetime, ServiceDescriptor> Descriptor)> _handlerSet = new();

    internal Dictionary<Type, List<Func<ServiceLifetime, ServiceDescriptor>>> Behaviors { get; } = new();

    private readonly Dictionary<Type, HashSet<Func<ServiceLifetime, ServiceDescriptor>>> _behaviorSets = new();

    /// <summary>
    /// Every behavior type the generator discovered, even one that closed over no message at
    /// compile time. Separates "unknown to the generator" (a startup error) from "known but
    /// matched nothing" (a valid behavior that simply has nothing to wrap yet).
    /// </summary>
    internal HashSet<Type> KnownBehaviors { get; } = new();

    /// <summary>
    /// Records that the generator scanned <paramref name="assembly"/> at compile time, so it may be
    /// passed to <see cref="SimpleMediatorOptions.RegisterAssembly(Assembly)"/>.
    /// </summary>
    /// <param name="assembly">The scanned assembly.</param>
    public void AddAssembly(Assembly assembly)
    {
        Infrastructure.ThrowHelper.ThrowIfNull(assembly);
        ScannedAssemblies.Add(assembly);
    }

    /// <summary>
    /// Registers the dispatch wrapper for a request type and one of its response types.
    /// </summary>
    /// <typeparam name="TRequest">The concrete request type.</typeparam>
    /// <typeparam name="TResponse">The response type declared by <see cref="IRequest{TResponse}"/>.</typeparam>
    public void AddRequest<TRequest, TResponse>()
        where TRequest : IRequest<TResponse>
        => RequestWrappers[(typeof(TRequest), typeof(TResponse))] = static config => new RequestHandlerWrapperImpl<TRequest, TResponse>(config);

    /// <summary>
    /// Registers the dispatch wrapper for a streaming request type and its response item type.
    /// </summary>
    /// <typeparam name="TRequest">The concrete streaming request type.</typeparam>
    /// <typeparam name="TResponse">The response item type declared by <see cref="IStreamRequest{TResponse}"/>.</typeparam>
    public void AddStreamRequest<TRequest, TResponse>()
        where TRequest : IStreamRequest<TResponse>
        => StreamRequestWrappers[(typeof(TRequest), typeof(TResponse))] = static config => new StreamRequestHandlerWrapperImpl<TRequest, TResponse>(config);

    /// <summary>
    /// Registers the dispatch wrapper for a concrete notification type.
    /// </summary>
    /// <typeparam name="TNotification">The concrete notification type.</typeparam>
    public void AddNotification<TNotification>()
        where TNotification : INotification
        => NotificationWrappers[typeof(TNotification)] = static config => new NotificationHandlerWrapperImpl<TNotification>(config);

    /// <summary>
    /// Registers a closed handler (request, stream request, notification, pre/post-processor or exception handler)
    /// discovered in a scanned assembly. It is added only when its assembly is passed to
    /// <see cref="SimpleMediatorOptions.RegisterAssembly(Assembly, Func{Type, bool})"/> and the
    /// assembly filter accepts <paramref name="declaredType"/>, with
    /// <see cref="SimpleMediatorOptions.DefaultLifetime"/> as lifetime.
    /// </summary>
    /// <typeparam name="TService">The closed SimpleMediator handler interface.</typeparam>
    /// <typeparam name="TImplementation">The concrete, closed implementation type.</typeparam>
    /// <param name="declaredType">The type as declared in its assembly (the generic definition for a handler closed at compile time), which is what assembly filters observe.</param>
    public void AddHandler<TService, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(Type declaredType)
        where TService : class
        where TImplementation : TService
    {
        Infrastructure.ThrowHelper.ThrowIfNull(declaredType);
        var entry = (declaredType, DescriptorFactory<TService, TImplementation>.Create);
        if (_handlerSet.Add(entry))
        {
            var assembly = declaredType.Assembly;
            if (!HandlersByAssembly.TryGetValue(assembly, out var assemblyHandlers))
            {
                assemblyHandlers = new List<(Type DeclaredType, Func<ServiceLifetime, ServiceDescriptor> Descriptor)>();
                HandlersByAssembly.Add(assembly, assemblyHandlers);
            }

            assemblyHandlers.Add(entry);
        }
    }

    /// <summary>
    /// Registers the closed form of a pipeline behavior for one request/response or notification. The closed
    /// descriptor is only added when <paramref name="behaviorType"/> is passed to
    /// <see cref="SimpleMediatorOptions.AddBehavior(Type)"/>, preserving the opt-in, ordered behavior model.
    /// </summary>
    /// <typeparam name="TService">The closed behavior interface.</typeparam>
    /// <typeparam name="TImplementation">The closed behavior implementation type.</typeparam>
    /// <param name="behaviorType">The behavior type as passed to <c>AddBehavior</c> (open generic definition or closed type).</param>
    public void AddBehavior<TService, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>(Type behaviorType)
        where TService : class
        where TImplementation : TService
    {
        Infrastructure.ThrowHelper.ThrowIfNull(behaviorType);

        if (!Behaviors.TryGetValue(behaviorType, out var descriptors))
        {
            descriptors = new List<Func<ServiceLifetime, ServiceDescriptor>>();
            Behaviors.Add(behaviorType, descriptors);
        }

        if (!_behaviorSets.TryGetValue(behaviorType, out var descriptorSet))
        {
            descriptorSet = new HashSet<Func<ServiceLifetime, ServiceDescriptor>>();
            _behaviorSets.Add(behaviorType, descriptorSet);
        }

        var factory = DescriptorFactory<TService, TImplementation>.Create;
        if (descriptorSet.Add(factory))
        {
            descriptors.Add(factory);
        }
    }

    /// <summary>
    /// Records a behavior the source generator analyzed but for which no request, stream request or
    /// notification satisfied its constraints. The generator emits this so the runtime distinguishes a
    /// behavior type unknown to the generator from one it knows but has no closed registration for; only
    /// the former is an error.
    /// </summary>
    /// <param name="behaviorType">The behavior type as passed to <c>AddBehavior</c>.</param>
    public void KnowBehavior(Type behaviorType)
    {
        Infrastructure.ThrowHelper.ThrowIfNull(behaviorType);
        KnownBehaviors.Add(behaviorType);
    }

    private static class DescriptorFactory<TService, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TImplementation>
        where TImplementation : TService
    {
        internal static readonly Func<ServiceLifetime, ServiceDescriptor> Create =
            static lifetime => new ServiceDescriptor(typeof(TService), typeof(TImplementation), lifetime);
    }
}
