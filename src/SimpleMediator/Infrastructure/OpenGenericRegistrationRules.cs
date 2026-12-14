using System.Diagnostics.CodeAnalysis;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Infrastructure;

/// <summary>
/// Checks whether an open-generic implementation follows the type-parameter mapping
/// required by Microsoft's native open-generic service registration.
/// </summary>
internal static class OpenGenericRegistrationRules
{
    private static readonly Type[] SupportedHandlerInterfaces =
    [
        typeof(IRequestHandler<,>),
        typeof(IValueTaskRequestHandler<,>),
        typeof(IStreamRequestHandler<,>),
        typeof(INotificationHandler<>),
        typeof(IPreRequestHandler<,>),
        typeof(IPostRequestHandler<,>),
        typeof(IRequestExceptionHandler<,>)
    ];

    internal static bool IsSupportedOpenGenericService(Type serviceTypeDefinition)
        => serviceTypeDefinition == typeof(IRequestHandler<,>)
           || serviceTypeDefinition == typeof(IValueTaskRequestHandler<,>)
           || serviceTypeDefinition == typeof(IStreamRequestHandler<,>)
           || serviceTypeDefinition == typeof(INotificationHandler<>)
           || serviceTypeDefinition == typeof(IPreRequestHandler<,>)
           || serviceTypeDefinition == typeof(IPostRequestHandler<,>)
           || serviceTypeDefinition == typeof(IRequestExceptionHandler<,>)
           || serviceTypeDefinition == typeof(IPipelineBehavior<,>)
           || serviceTypeDefinition == typeof(IStreamPipelineBehavior<,>)
           || serviceTypeDefinition == typeof(INotificationBehavior<>);

    internal static Type? FindImplementedInterface(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type implementationType,
        Type serviceTypeDefinition)
        => implementationType
            .GetInterfaces()
            .FirstOrDefault(implementedInterface =>
                implementedInterface.IsGenericType &&
                implementedInterface.GetGenericTypeDefinition() == serviceTypeDefinition);

    internal static bool CanRegisterAnyWithNativeResolution(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type implementationType,
        Type serviceTypeDefinition)
    {
        foreach (var implementedInterface in implementationType.GetInterfaces())
        {
            if (CanRegisterWithNativeResolution(implementationType, implementedInterface, serviceTypeDefinition))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool CanRegisterWithNativeResolution(
        Type implementationType,
        Type implementedInterface,
        Type serviceTypeDefinition)
    {
        if (!implementedInterface.IsGenericType ||
            implementedInterface.GetGenericTypeDefinition() != serviceTypeDefinition)
        {
            return false;
        }

        var implementationArguments = implementationType.GetGenericArguments();
        var serviceArguments = implementedInterface.GetGenericArguments();

        return serviceArguments.Length == implementationArguments.Length
               && serviceArguments.SequenceEqual(implementationArguments);
    }

    internal static bool IsClosedRequestHandler(Type serviceType)
        => serviceType.IsGenericType
           && !serviceType.ContainsGenericParameters
           && (serviceType.GetGenericTypeDefinition() == typeof(IRequestHandler<,>) ||
               serviceType.GetGenericTypeDefinition() == typeof(IValueTaskRequestHandler<,>));

    /// <summary>
    /// Normalizes a closed <see cref="IRequestHandler{TRequest, TResponse}"/> or
    /// <see cref="IValueTaskRequestHandler{TRequest, TResponse}"/> service type to the same
    /// (request, response) key, so a request served by both handler kinds is still a single,
    /// detectable registration slot.
    /// </summary>
    internal static (Type Request, Type Response) GetRequestHandlerKey(Type closedRequestHandlerService)
    {
        var typeArguments = closedRequestHandlerService.GetGenericArguments();
        return (typeArguments[0], typeArguments[1]);
    }

    internal static bool IsClosedStreamRequestHandler(Type serviceType)
        => serviceType.IsGenericType
           && !serviceType.ContainsGenericParameters
           && serviceType.GetGenericTypeDefinition() == typeof(IStreamRequestHandler<,>);

    internal static bool IsPipelineBehaviorDefinition(Type serviceTypeDefinition)
        => serviceTypeDefinition == typeof(IPipelineBehavior<,>);

    internal static bool IsStreamPipelineBehaviorDefinition(Type serviceTypeDefinition)
        => serviceTypeDefinition == typeof(IStreamPipelineBehavior<,>);

    internal static bool IsNotificationBehaviorDefinition(Type serviceTypeDefinition)
        => serviceTypeDefinition == typeof(INotificationBehavior<>);

    internal static bool MatchesSupportedHandlerInterface(Type genericTypeDefinition)
        => SupportedHandlerInterfaces.Contains(genericTypeDefinition);

    internal static bool ImplementsPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type implementationType)
        => implementationType.GetInterfaces()
            .Any(implementedInterface =>
                implementedInterface.IsGenericType &&
                IsPipelineBehaviorDefinition(implementedInterface.GetGenericTypeDefinition()));

    internal static bool ImplementsStreamPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type implementationType)
        => implementationType.GetInterfaces()
            .Any(implementedInterface =>
                implementedInterface.IsGenericType &&
                IsStreamPipelineBehaviorDefinition(implementedInterface.GetGenericTypeDefinition()));

    internal static bool ImplementsNotificationBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type implementationType)
        => implementationType.GetInterfaces()
            .Any(implementedInterface =>
                implementedInterface.IsGenericType &&
                IsNotificationBehaviorDefinition(implementedInterface.GetGenericTypeDefinition()));
}
