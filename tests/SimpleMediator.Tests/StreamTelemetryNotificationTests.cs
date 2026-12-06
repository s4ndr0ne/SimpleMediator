using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Core;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Tests;

public sealed class StreamTelemetryNotificationTests
{
    public sealed record CountStreamRequest(int Count) : IStreamRequest<int>;

    public sealed class CountStreamHandler : IStreamRequestHandler<CountStreamRequest, int>
    {
        public async IAsyncEnumerable<int> Handle(
            CountStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var i = 1; i <= request.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return i;
            }
        }
    }

    public sealed class DoublingStreamBehavior : IStreamPipelineBehavior<CountStreamRequest, int>
    {
        public int Order => 1;

        public async IAsyncEnumerable<int> Handle(
            CountStreamRequest request,
            StreamHandlerDelegate<int> next,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var item in next().WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return item * 2;
            }
        }
    }

    public sealed class OffsetStreamBehavior<TRequest, TResponse> : IStreamPipelineBehavior<TRequest, TResponse>
        where TRequest : IStreamRequest<TResponse>
    {
        public int Order => 2;

        public async IAsyncEnumerable<TResponse> Handle(
            TRequest request,
            StreamHandlerDelegate<TResponse> next,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var item in next().WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (item is int i && (object)(i + 10) is TResponse mapped)
                {
                    yield return mapped;
                }
                else
                {
                    yield return item;
                }
            }
        }
    }

    [Fact]
    public async Task CreateStream_dispatches_through_stream_behaviors_in_order()
    {
        var services = new ServiceCollection();
        services.AddSimpleMediator(options =>
        {
            options.RegisterAssembly(typeof(StreamTelemetryNotificationTests).Assembly,
                type => type == typeof(CountStreamHandler));
            options.AddStreamBehavior(typeof(DoublingStreamBehavior));
            options.AddStreamBehavior(typeof(OffsetStreamBehavior<,>));
        });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var items = new List<int>();
        await foreach (var item in sender.CreateStream(new CountStreamRequest(3)))
        {
            items.Add(item);
        }

        // Order 1 (Doubling) wraps Order 2 (Offset +10):
        // Handler yields 1, 2, 3 -> Offset yields 11, 12, 13 -> Doubling yields 22, 24, 26
        Assert.Equal([22, 24, 26], items);
    }

    [Fact]
    public void CreateStream_without_handler_throws_RequestHandlerResolutionException()
    {
        var services = new ServiceCollection();
        services.AddSimpleMediator();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        Assert.Throws<RequestHandlerResolutionException>(
            () => sender.CreateStream(new CountStreamRequest(1)));
    }

    public sealed record AuditedNotification(string Message) : INotification;

    public sealed class NotificationLog
    {
        public List<string> Entries { get; } = [];
    }

    public sealed class AuditedNotificationHandler(NotificationLog log) : INotificationHandler<AuditedNotification>
    {
        public Task Handle(AuditedNotification notification, CancellationToken cancellationToken)
        {
            log.Entries.Add("handler:" + notification.Message);
            return Task.CompletedTask;
        }
    }

    public sealed class OuterNotificationBehavior<TNotification>(NotificationLog log) : INotificationBehavior<TNotification>
        where TNotification : INotification
    {
        public int Order => 1;

        public async Task Handle(TNotification notification, NotificationHandlerDelegate next, CancellationToken cancellationToken)
        {
            log.Entries.Add("outer:before");
            await next(cancellationToken).ConfigureAwait(false);
            log.Entries.Add("outer:after");
        }
    }

    public sealed class InnerNotificationBehavior(NotificationLog log) : INotificationBehavior<AuditedNotification>
    {
        public int Order => 2;

        public async Task Handle(AuditedNotification notification, NotificationHandlerDelegate next, CancellationToken cancellationToken)
        {
            log.Entries.Add("inner:before");
            await next(cancellationToken).ConfigureAwait(false);
            log.Entries.Add("inner:after");
        }
    }

    public sealed class CustomReverseNotificationPublisher(NotificationLog log) : INotificationPublisher
    {
        public async Task Publish<TNotification>(
            IEnumerable<INotificationHandler<TNotification>> handlers,
            TNotification notification,
            CancellationToken cancellationToken)
            where TNotification : INotification
        {
            log.Entries.Add("custom-publisher");
            foreach (var handler in handlers.Reverse())
            {
                await handler.Handle(notification, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    [Fact]
    public async Task Publish_invokes_notification_behaviors_and_custom_notification_publisher()
    {
        var services = new ServiceCollection();
        services.AddSingleton<NotificationLog>();
        services.AddSingleton<INotificationPublisher, CustomReverseNotificationPublisher>();
        services.AddSimpleMediator(options =>
        {
            options.RegisterAssembly(typeof(StreamTelemetryNotificationTests).Assembly,
                type => type == typeof(AuditedNotificationHandler));
            options.AddNotificationBehavior(typeof(OuterNotificationBehavior<>));
            options.AddNotificationBehavior(typeof(InnerNotificationBehavior));
        });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();

        await publisher.Publish(new AuditedNotification("hello"));

        var log = provider.GetRequiredService<NotificationLog>();
        Assert.Equal(
            [
                "outer:before",
                "inner:before",
                "custom-publisher",
                "handler:hello",
                "inner:after",
                "outer:after",
            ],
            log.Entries);
    }

    public sealed record TelemetryPing(string Text) : IRequest<string>;

    public sealed class TelemetryPingHandler : IRequestHandler<TelemetryPing, string>
    {
        public Task<string> Handle(TelemetryPing request, CancellationToken cancellationToken)
            => Task.FromResult(request.Text.ToUpperInvariant());
    }

    [Fact]
    public async Task EnableTelemetry_emits_Activity_for_Send_and_Publish()
    {
        var startedActivities = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SimpleMediatorDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                lock (startedActivities)
                {
                    startedActivities.Add(activity.OperationName);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var services = new ServiceCollection();
        services.AddSingleton<NotificationLog>();
        services.AddSimpleMediator(options =>
        {
            options.EnableTelemetry = true;
            options.RegisterAssembly(typeof(StreamTelemetryNotificationTests).Assembly,
                type => type == typeof(TelemetryPingHandler) || type == typeof(AuditedNotificationHandler));
        });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        var result = await mediator.Send(new TelemetryPing("abc"));
        await mediator.Publish(new AuditedNotification("evt"));

        Assert.Equal("ABC", result);
        lock (startedActivities)
        {
            Assert.Contains(nameof(TelemetryPing), startedActivities);
            Assert.Contains(nameof(AuditedNotification), startedActivities);
        }
    }

    public sealed record SyncThrowingTelemetryRequest : IRequest<string>;

    public sealed class SyncThrowingTelemetryHandler : IRequestHandler<SyncThrowingTelemetryRequest, string>
    {
        public Task<string> Handle(SyncThrowingTelemetryRequest request, CancellationToken cancellationToken)
            => throw new OperationCanceledException("sync cancel");
    }

    [Fact]
    public async Task EnableTelemetry_records_Activity_when_handler_throws_synchronously()
    {
        var stoppedActivities = new List<(string Name, ActivityStatusCode Status)>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SimpleMediatorDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (stoppedActivities)
                {
                    stoppedActivities.Add((activity.OperationName, activity.Status));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var services = new ServiceCollection();
        services.AddSimpleMediator(options =>
        {
            options.EnableTelemetry = true;
            options.RegisterAssembly(typeof(StreamTelemetryNotificationTests).Assembly,
                type => type == typeof(SyncThrowingTelemetryHandler));
        });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => mediator.Send(new SyncThrowingTelemetryRequest()));

        lock (stoppedActivities)
        {
            Assert.Contains((nameof(SyncThrowingTelemetryRequest), ActivityStatusCode.Error), stoppedActivities);
        }
    }

    public sealed record StructHandlerRequest(string Value) : IRequest<string>;

    public readonly struct StructRequestHandler : IRequestHandler<StructHandlerRequest, string>
    {
        public StructRequestHandler()
        {
        }

        public Task<string> Handle(StructHandlerRequest request, CancellationToken cancellationToken)
            => Task.FromResult("struct:" + request.Value);
    }

    public sealed record MultiCtorRequest(string Value) : IRequest<string>;

    public sealed class MultiCtorDependency
    {
        public string Prefix => "dep:";
    }

    public sealed class MultiCtorRequestHandler : IRequestHandler<MultiCtorRequest, string>
    {
        private readonly string _prefix;

        public MultiCtorRequestHandler() => _prefix = "default:";

        public MultiCtorRequestHandler(MultiCtorDependency dependency) => _prefix = dependency.Prefix;

        public Task<string> Handle(MultiCtorRequest request, CancellationToken cancellationToken)
            => Task.FromResult(_prefix + request.Value);
    }

    [Fact]
    public async Task AddSimpleMediator_accepts_struct_and_multi_constructor_handlers()
    {
        var services = new ServiceCollection();
        services.AddSingleton<MultiCtorDependency>();
        services.AddSimpleMediator(options =>
        {
            options.RegisterAssembly(
                typeof(StreamTelemetryNotificationTests).Assembly,
                type => type == typeof(StructRequestHandler) || type == typeof(MultiCtorRequestHandler));
        });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

        Assert.Equal("struct:hi", await mediator.Send(new StructHandlerRequest("hi")));
        Assert.Equal("dep:hi", await mediator.Send(new MultiCtorRequest("hi")));
    }

    public sealed record CustomOpenEcho<T>(T Value) : IRequest<T>;

    public readonly struct CustomOpenStructHandler<T> : IRequestHandler<CustomOpenEcho<T>, T>
    {
        public CustomOpenStructHandler() { }

        public Task<T> Handle(CustomOpenEcho<T> request, CancellationToken cancellationToken)
            => Task.FromResult(request.Value);
    }

    public sealed class CustomOpenMultiCtorHandler<T> : IRequestHandler<CustomOpenEcho<T>, T>
    {
        private readonly string _tag;

        public CustomOpenMultiCtorHandler() => _tag = "none:";

        public CustomOpenMultiCtorHandler(MultiCtorDependency dep) => _tag = dep.Prefix;

        public Task<T> Handle(CustomOpenEcho<T> request, CancellationToken cancellationToken)
            => Task.FromResult(request.Value is string s && (object)(_tag + s) is T res ? res : request.Value);
    }

    [Fact]
    public async Task Custom_open_generic_struct_and_multi_constructor_handlers_activate_cleanly()
    {
        var structServices = new ServiceCollection();
        structServices.AddSimpleMediator(options =>
        {
            options.ValidateOnBuild = true;
            options.RegisterAssembly(typeof(StreamTelemetryNotificationTests).Assembly,
                type => type == typeof(CustomOpenStructHandler<>));
        });
        using (var sp = structServices.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            Assert.Equal(42, await sender.Send(new CustomOpenEcho<int>(42)));
        }

        var multiCtorServices = new ServiceCollection();
        multiCtorServices.AddSingleton<MultiCtorDependency>();
        multiCtorServices.AddSimpleMediator(options =>
        {
            options.ValidateOnBuild = true;
            options.RegisterAssembly(typeof(StreamTelemetryNotificationTests).Assembly,
                type => type == typeof(CustomOpenMultiCtorHandler<>));
        });
        using (var sp = multiCtorServices.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            Assert.Equal("dep:ok", await sender.Send(new CustomOpenEcho<string>("ok")));
        }
    }

    public sealed class PlusOneTelemetryPingBehavior : IPipelineBehavior<StructHandlerRequest, string>
    {
        public async Task<string> Handle(StructHandlerRequest request, RequestHandlerDelegate<string> next, CancellationToken cancellationToken)
            => await next(cancellationToken) + "!";
    }

    [Fact]
    public async Task Multiple_providers_built_from_cloned_descriptors_keep_isolated_wrapper_probe_states()
    {
        var services = new ServiceCollection();
        services.AddTransient(typeof(IRequestHandler<StructHandlerRequest, string>), typeof(StructRequestHandler));
        services.AddSimpleMediator();

        using (var providerA = services.BuildServiceProvider())
        using (var scopeA = providerA.CreateScope())
        {
            Assert.Equal("struct:a", await scopeA.ServiceProvider.GetRequiredService<ISender>().Send(new StructHandlerRequest("a")));
        }

        IServiceCollection cloned = new ServiceCollection();
        foreach (var descriptor in services)
        {
            cloned.Add(descriptor);
        }

        cloned.AddTransient<IPipelineBehavior<StructHandlerRequest, string>, PlusOneTelemetryPingBehavior>();

        using (var providerB = cloned.BuildServiceProvider())
        using (var scopeB = providerB.CreateScope())
        {
            Assert.Equal("struct:a!", await scopeB.ServiceProvider.GetRequiredService<ISender>().Send(new StructHandlerRequest("a")));
        }
    }

    public sealed class TokenObservingStreamBehavior : IStreamPipelineBehavior<CountStreamRequest, int>
    {
        public bool ObservedCanBeCanceled { get; private set; }

        public async IAsyncEnumerable<int> Handle(
            CountStreamRequest request,
            StreamHandlerDelegate<int> next,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            ObservedCanBeCanceled = cancellationToken.CanBeCanceled;
            await foreach (var item in next().WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
    }

    public sealed record TokenStreamRequest : IStreamRequest<int>;

    public sealed class TokenStreamHandler : IStreamRequestHandler<TokenStreamRequest, int>
    {
        public bool ObservedCanBeCanceled { get; private set; }

        public async IAsyncEnumerable<int> Handle(
            TokenStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            ObservedCanBeCanceled = cancellationToken.CanBeCanceled;
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return 1;
        }
    }

    [Fact]
    public async Task CreateStream_defers_handler_invocation_and_passes_WithCancellation_token_to_the_handler()
    {
        // Regression: with no behaviors and no CreateStream token, the fast path invoked Handle()
        // immediately with the non-cancellable token, so a handler that uses its parameter never
        // saw a later WithCancellation(ct). Handle must be deferred until enumeration and must
        // receive the effective (enumerator) token.
        var handler = new TokenStreamHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IStreamRequestHandler<TokenStreamRequest, int>>(handler);
        services.AddSimpleMediator();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        using var cts = new CancellationTokenSource();
        var enumerator = sender.CreateStream(new TokenStreamRequest()).GetAsyncEnumerator(cts.Token);
        await using (enumerator)
        {
            Assert.False(handler.ObservedCanBeCanceled, "Handle must not run until the stream is enumerated.");

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
            Assert.True(handler.ObservedCanBeCanceled, "The handler must observe the WithCancellation token.");
        }
    }

    [Fact]
    public async Task CreateStream_propagates_WithCancellation_token_to_behaviors_and_emits_telemetry()
    {
        var stoppedStreams = new List<(string Name, ActivityStatusCode Status)>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SimpleMediatorDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (stoppedStreams)
                {
                    stoppedStreams.Add((activity.OperationName, activity.Status));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var behavior = new TokenObservingStreamBehavior();
        var services = new ServiceCollection();
        services.AddSingleton<IStreamPipelineBehavior<CountStreamRequest, int>>(behavior);
        services.AddSimpleMediator(options =>
        {
            options.EnableTelemetry = true;
            options.RegisterAssembly(typeof(StreamTelemetryNotificationTests).Assembly,
                type => type == typeof(CountStreamHandler));
        });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        using var cts = new CancellationTokenSource();
        var results = new List<int>();
        await foreach (var item in sender.CreateStream(new CountStreamRequest(2)).WithCancellation(cts.Token))
        {
            results.Add(item);
        }

        Assert.Equal([1, 2], results);
        Assert.True(behavior.ObservedCanBeCanceled);
        lock (stoppedStreams)
        {
            Assert.Contains((nameof(CountStreamRequest), ActivityStatusCode.Ok), stoppedStreams);
        }
    }
}
