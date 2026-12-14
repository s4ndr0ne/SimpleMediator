using Microsoft.Extensions.DependencyInjection;
using SimpleMediator;
using SimpleMediator.Core;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Tests;

/// <summary>
/// Regression cover for the disposal-ordering and exception-handler fixes identified by the audit.
/// </summary>
public sealed class AuditFixRegressionTests
{
    public sealed class OrderProbe
    {
        public List<string> Events { get; } = [];
    }

    public sealed class OrderDep : IDisposable
    {
        private readonly OrderProbe _probe;
        public OrderDep(OrderProbe probe) => _probe = probe;
        public bool Disposed { get; private set; }
        public void Dispose()
        {
            Disposed = true;
            _probe.Events.Add("dep-disposed");
        }
    }

    public sealed record OrderRequest<T>() : IRequest<Guid>;

    public sealed class OrderHandler<T> : IRequestHandler<OrderRequest<T>, Guid>, IDisposable
    {
        private readonly OrderDep _dep;
        private readonly OrderProbe _probe;

        public OrderHandler(OrderDep dep, OrderProbe probe)
        {
            _dep = dep;
            _probe = probe;
        }

        public Task<Guid> Handle(OrderRequest<T> request, CancellationToken cancellationToken)
            => Task.FromResult(Guid.NewGuid());

        public void Dispose()
        {
            _probe.Events.Add(_dep.Disposed ? "handler-disposed-after-dep" : "handler-disposed-first");
        }
    }

    [Fact]
    public async Task ScopedCustomHandler_is_disposed_before_its_dependency()
    {
        var probe = new OrderProbe();
        var services = new ServiceCollection();
        services.AddSingleton(probe);
        services.AddScoped<OrderDep>();
        services.AddSimpleMediator(options =>
        {
            options.DefaultLifetime = ServiceLifetime.Scoped;
            options.RegisterAssembly(typeof(AuditFixRegressionTests).Assembly, t => t == typeof(OrderHandler<>));
        });

        using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            await mediator.Send(new OrderRequest<int>());
        }

        Assert.Equal(["handler-disposed-first", "dep-disposed"], probe.Events);
    }

    public sealed record UserResolutionRequest() : IRequest<int>;

    public sealed class UserResolutionHandler : IRequestHandler<UserResolutionRequest, int>
    {
        public Task<int> Handle(UserResolutionRequest request, CancellationToken cancellationToken)
            => throw new RequestHandlerResolutionException("user code threw this");
    }

    public sealed class UserResolutionExceptionHandler
        : IRequestExceptionHandler<UserResolutionRequest, int>
    {
        public Task Handle(
            UserResolutionRequest request,
            Exception exception,
            RequestExceptionHandlerState<int> state,
            CancellationToken cancellationToken)
        {
            state.SetHandled(42);
            return Task.CompletedTask;
        }
    }

    public sealed class SwapRequest<TFirst, TSecond> : IRequest<TSecond>;

    public sealed class AlphaSwapHandler<TFirst, TSecond> : IRequestHandler<SwapRequest<TSecond, TFirst>, TFirst>
    {
        public Task<TFirst> Handle(SwapRequest<TSecond, TFirst> request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    public sealed class BetaSwapHandler<TFirst, TSecond> : IRequestHandler<SwapRequest<TFirst, TSecond>, TSecond>
    {
        public Task<TSecond> Handle(SwapRequest<TFirst, TSecond> request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [Fact]
    public void Open_generic_overlap_is_detected_using_pattern_alpha_equivalence()
    {
        var services = new ServiceCollection();
        services.AddSimpleMediator(options =>
        {
            options.RegisterAssembly(
                typeof(AlphaSwapHandler<,>).Assembly,
                type => type == typeof(AlphaSwapHandler<,>) || type == typeof(BetaSwapHandler<,>));
        });

        var exception = Assert.Throws<RequestHandlerResolutionException>(() => services.ValidateSimpleMediator());
        Assert.Contains("match the same", exception.Message, StringComparison.Ordinal);
    }

    private sealed class DualDisposableProbe : IDisposable, IAsyncDisposable
    {
        public int DisposeCount;
        public int DisposeAsyncCount;

        public void Dispose() => Interlocked.Increment(ref DisposeCount);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeAsyncCount);
            return default;
        }
    }

    [Fact]
    public async Task Orphan_instance_disposal_prefers_IDisposable_over_IAsyncDisposable()
    {
        using var store = new OpenGenericScopedLifetimeStore();
        var key = (typeof(IRequestHandler<,>), typeof(OrderHandler<int>), typeof(OrderRequest<int>), typeof(Guid));
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        DualDisposableProbe? orphan = null;

        var createTask = Task.Run(() => store.GetOrAdd(key, () =>
        {
            orphan = new DualDisposableProbe();
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return orphan;
        }));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        store.Dispose();
        release.Set();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => createTask);
        Assert.NotNull(orphan);
        Assert.Equal(1, Volatile.Read(ref orphan!.DisposeCount));
        Assert.Equal(0, Volatile.Read(ref orphan!.DisposeAsyncCount));
    }

    [Fact]
    public async Task User_thrown_RequestHandlerResolutionException_reaches_exception_handler()
    {
        var services = new ServiceCollection();
        services.AddTransient<IRequestHandler<UserResolutionRequest, int>, UserResolutionHandler>();
        services.AddTransient<IRequestExceptionHandler<UserResolutionRequest, int>, UserResolutionExceptionHandler>();
        using var provider = services.BuildServiceProvider();
        var mediator = new Mediator(provider);

        var result = await mediator.Send(new UserResolutionRequest());

        Assert.Equal(42, result);
    }

    private sealed class FailingDisposeEnumerable : IAsyncEnumerable<int>
    {
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => new FailingDisposeEnumerator();

        private sealed class FailingDisposeEnumerator : IAsyncEnumerator<int>
        {
            private bool _yielded;
            public int Current => 1;

            public ValueTask<bool> MoveNextAsync()
            {
                if (_yielded) return ValueTask.FromResult(false);
                _yielded = true;
                return ValueTask.FromResult(true);
            }

            public ValueTask DisposeAsync()
                => ValueTask.FromException(new InvalidOperationException("dispose-boom"));
        }
    }

    [Fact]
    public async Task TraceStreamAsync_rethrows_DisposeAsync_exception()
    {
        var items = new List<int>();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var item in SimpleMediatorDiagnostics.TraceStreamAsync<UserResolutionRequest, int>(
                               _ => new FailingDisposeEnumerable(),
                               CancellationToken.None))
            {
                items.Add(item);
            }
        });

        Assert.Equal("dispose-boom", ex.Message);
        Assert.Equal([1], items);
    }

    private interface IAnyKeyDep;
    private sealed class AnyKeyDep : IAnyKeyDep;

    private sealed class AnyKeyDependentHandler<T> : IRequestHandler<OrderRequest<T>, Guid>
    {
        public AnyKeyDependentHandler([FromKeyedServices("primary")] IAnyKeyDep dep) { }
        public Task<Guid> Handle(OrderRequest<T> request, CancellationToken cancellationToken)
            => Task.FromResult(Guid.NewGuid());
    }

    [Fact]
    public void Singleton_custom_handler_rejects_scoped_non_generic_AnyKey_dependency()
    {
        var services = new ServiceCollection();
        services.AddKeyedScoped<IAnyKeyDep, AnyKeyDep>(KeyedService.AnyKey);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            services.AddSimpleMediator(options =>
            {
                options.DefaultLifetime = ServiceLifetime.Singleton;
                options.RegisterAssembly(
                    typeof(AnyKeyDependentHandler<>).Assembly,
                    t => t == typeof(AnyKeyDependentHandler<>));
            }));

        Assert.Contains("Scoped", ex.Message, StringComparison.Ordinal);
    }

    private interface IAnyKeyGenericDep<T>;
    private sealed class AnyKeyGenericDep<T> : IAnyKeyGenericDep<T>;

    private sealed class AnyKeyGenericDependentHandler<T> : IRequestHandler<OrderRequest<T>, Guid>
    {
        public AnyKeyGenericDependentHandler([FromKeyedServices("primary")] IAnyKeyGenericDep<int> dep) { }
        public Task<Guid> Handle(OrderRequest<T> request, CancellationToken cancellationToken)
            => Task.FromResult(Guid.NewGuid());
    }

    [Fact]
    public void Singleton_custom_handler_prefers_explicit_key_over_AnyKey_fallback()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton(typeof(IAnyKeyGenericDep<>), "primary", typeof(AnyKeyGenericDep<>));
        services.AddKeyedScoped(typeof(IAnyKeyGenericDep<>), KeyedService.AnyKey, typeof(AnyKeyGenericDep<>));

        services.AddSimpleMediator(options =>
        {
            options.DefaultLifetime = ServiceLifetime.Singleton;
            options.RegisterAssembly(
                typeof(AnyKeyGenericDependentHandler<>).Assembly,
                t => t == typeof(AnyKeyGenericDependentHandler<>));
        });
    }

    [Fact]
    public void TrackOrDispose_disposes_instance_when_provider_is_disposed()
    {
        var services = new ServiceCollection();
        services.AddTransient<ScopedOpenGenericHandlerDisposer>();
        var provider = services.BuildServiceProvider();
        provider.Dispose();

        var probe = new DualDisposableProbe();
        Assert.Throws<ObjectDisposedException>(() =>
            OpenGenericHandlerDisposer.TrackOrDispose<ScopedOpenGenericHandlerDisposer>(provider, probe));
        Assert.Equal(1, Volatile.Read(ref probe.DisposeCount));
    }
}
