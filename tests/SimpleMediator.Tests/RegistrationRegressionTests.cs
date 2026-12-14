using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Tests;

public sealed class RegistrationRegressionTests
{
    public sealed record SampleRequest(string Value) : IRequest<string>;
    public sealed record VtSampleRequest(string Value) : IRequest<string>;
    public sealed record CustomOpenRequest<T>(T Value) : IRequest<T>;
    public sealed record EmptyNotification(string Message) : INotification;
    public sealed record SingleNotification(string Message) : INotification;

    public sealed class SampleHandler : IRequestHandler<SampleRequest, string>
    {
        public Task<string> Handle(SampleRequest request, CancellationToken cancellationToken)
            => Task.FromResult(request.Value);
    }

    public sealed class VtSampleHandler : IValueTaskRequestHandler<VtSampleRequest, string>
    {
        public ValueTask<string> Handle(VtSampleRequest request, CancellationToken cancellationToken)
            => new(request.Value + ":vt");
    }

    public sealed class CustomOpenHandler<T> : IRequestHandler<CustomOpenRequest<T>, T>
    {
        public Task<T> Handle(CustomOpenRequest<T> request, CancellationToken cancellationToken)
            => Task.FromResult(request.Value);
    }

    public sealed class SampleBehavior : IPipelineBehavior<SampleRequest, string>
    {
        public Task<string> Handle(SampleRequest request, RequestHandlerDelegate<string> next, CancellationToken cancellationToken)
            => next(cancellationToken);
    }

    public sealed class MultipleMarkedCtorsBehavior : IPipelineBehavior<SampleRequest, string>
    {
        [ActivatorUtilitiesConstructor]
        public MultipleMarkedCtorsBehavior()
        {
        }

        [ActivatorUtilitiesConstructor]
        public MultipleMarkedCtorsBehavior(IServiceProvider _)
        {
        }

        public Task<string> Handle(SampleRequest request, RequestHandlerDelegate<string> next, CancellationToken cancellationToken)
            => next(cancellationToken);
    }

    public sealed class SingleNotificationHandler(List<string> log) : INotificationHandler<SingleNotification>
    {
        public Task Handle(SingleNotification notification, CancellationToken cancellationToken)
        {
            log.Add("handler:" + notification.Message);
            return Task.CompletedTask;
        }
    }

    public sealed class SingleNotificationBehavior(List<string> log) : INotificationBehavior<SingleNotification>
    {
        public async Task Handle(SingleNotification notification, NotificationHandlerDelegate next, CancellationToken cancellationToken)
        {
            log.Add("behavior:before");
            await next(cancellationToken);
            log.Add("behavior:after");
        }
    }

    [Fact]
    public void AddBehavior_DoesNotThrow_WhenKeyedBehaviorExistsForSameServiceType()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IPipelineBehavior<SampleRequest, string>, SampleBehavior>("k1");
        // Also add an instance registration so ServiceRegistrationIndex routes to the fallback path.
        services.AddSingleton<IPipelineBehavior<SampleRequest, string>>(new AnotherSampleBehavior());

        services.AddSimpleMediator(o =>
        {
            o.DefaultLifetime = ServiceLifetime.Scoped;
            o.AddBehavior(typeof(SampleBehavior));
        });

        Assert.Contains(services, d =>
            !d.IsKeyedService &&
            d.ServiceType == typeof(IPipelineBehavior<SampleRequest, string>) &&
            d.ImplementationType == typeof(SampleBehavior) &&
            d.Lifetime == ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddBehavior_ThrowsOnConflictingLifetime_WhenExistingBehaviorWasRegisteredAsInstance()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IPipelineBehavior<SampleRequest, string>>(new SampleBehavior());

        var ex = Assert.Throws<InvalidOperationException>(() =>
            services.AddSimpleMediator(o =>
            {
                o.DefaultLifetime = ServiceLifetime.Scoped;
                o.AddBehavior(typeof(SampleBehavior));
            }));

        Assert.Contains("conflicting lifetimes", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ModularAddSimpleMediator_ThrowsOnConflictingClosedHandlerLifetime()
    {
        var services = new ServiceCollection();
        services.AddSimpleMediator(o =>
        {
            o.DefaultLifetime = ServiceLifetime.Singleton;
            o.RegisterAssembly(typeof(SampleHandler).Assembly, type => type == typeof(SampleHandler));
        });

        var ex = Assert.Throws<InvalidOperationException>(() =>
            services.AddSimpleMediator(o =>
            {
                o.DefaultLifetime = ServiceLifetime.Scoped;
                o.RegisterAssembly(typeof(SampleHandler).Assembly, type => type == typeof(SampleHandler));
            }));

        Assert.Contains("conflicting lifetimes", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ModularAddSimpleMediator_ThrowsOnConflictingCustomOpenGenericHandlerLifetime()
    {
        var services = new ServiceCollection();
        services.AddSimpleMediator(o =>
        {
            o.DefaultLifetime = ServiceLifetime.Singleton;
            o.RegisterAssembly(typeof(RegistrationRegressionTests).Assembly, t => t == typeof(CustomOpenHandler<>));
        });

        var ex = Assert.Throws<InvalidOperationException>(() =>
            services.AddSimpleMediator(o =>
            {
                o.DefaultLifetime = ServiceLifetime.Scoped;
                o.RegisterAssembly(typeof(RegistrationRegressionTests).Assembly, t => t == typeof(CustomOpenHandler<>));
            }));

        Assert.Contains("conflicting lifetimes", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateRegistrationShape_RejectsBehaviorWithMultipleActivatorUtilitiesConstructors()
    {
        var services = new ServiceCollection();
        services.AddScoped<IPipelineBehavior<SampleRequest, string>, MultipleMarkedCtorsBehavior>();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddSimpleMediator());
        Assert.Contains("ActivatorUtilitiesConstructor", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_WithSingleValueTaskHandler_FastPathWorksRepeatedly()
    {
        var services = new ServiceCollection();
        services.AddSimpleMediator();
        services.AddScoped<IValueTaskRequestHandler<VtSampleRequest, string>, VtSampleHandler>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        var first = await mediator.Send(new VtSampleRequest("a"));
        var second = await mediator.Send(new VtSampleRequest("b"));

        Assert.Equal("a:vt", first);
        Assert.Equal("b:vt", second);
    }

    [Fact]
    public async Task Publish_FastPaths_ZeroOneHandlerAndSingleBehavior_WorkCorrectly()
    {
        var log = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddSimpleMediator(o => o.AddNotificationBehavior(typeof(SingleNotificationBehavior)));
        services.AddScoped<INotificationHandler<SingleNotification>, SingleNotificationHandler>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        // 0 handlers fast path
        await mediator.Publish(new EmptyNotification("ignored"));
        await mediator.Publish(new EmptyNotification("ignored-2"));
        Assert.Empty(log);

        // 1 handler + 1 behavior fast path (probe on first call, fast path on second)
        await mediator.Publish(new SingleNotification("one"));
        await mediator.Publish(new SingleNotification("two"));

        Assert.Equal(
            ["behavior:before", "handler:one", "behavior:after", "behavior:before", "handler:two", "behavior:after"],
            log);
    }

    private sealed class AnotherSampleBehavior : IPipelineBehavior<SampleRequest, string>
    {
        public Task<string> Handle(SampleRequest request, RequestHandlerDelegate<string> next, CancellationToken cancellationToken)
            => next(cancellationToken);
    }
}
