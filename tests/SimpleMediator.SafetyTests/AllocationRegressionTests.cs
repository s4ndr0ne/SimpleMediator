using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Interfaces;

namespace SimpleMediator.SafetyTests;

/// <summary>
/// Guards the documented allocation behaviour of the dispatch fast path.
/// </summary>
/// <remarks>
/// Until 4.4.0 the telemetry branch of <c>RequestHandlerWrapperImpl.Handle</c>,
/// <c>NotificationHandlerWrapperImpl.HandleTyped</c> and <c>StreamRequestHandlerWrapperImpl.Handle</c>
/// captured dispatch state in a lambda. That made the compiler hoist every local of those methods
/// into a display class that was allocated unconditionally at method entry — 56 bytes per dispatch,
/// with telemetry disabled (the default). These assertions use the per-thread allocation counter:
/// averaging over <see cref="MeasuredIterations"/> calls hides a single stray allocation, while a
/// per-call regression (56 bytes/call) cannot hide.
/// </remarks>
public class AllocationRegressionTests
{
    private const int WarmupIterations = 5_000;
    private const int MeasuredIterations = 10_000;

    private sealed class Ping : IRequest<int>
    {
    }

    private sealed class PingHandler : IRequestHandler<Ping, int>
    {
        public Task<int> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult(1);
    }

    private sealed class PingValueTask : IRequest<int>
    {
    }

    private sealed class PingValueTaskHandler : IValueTaskRequestHandler<PingValueTask, int>
    {
        public ValueTask<int> Handle(PingValueTask request, CancellationToken cancellationToken) => new(1);
    }

    private sealed class Pinged : INotification
    {
    }

    private sealed class PingedHandler : INotificationHandler<Pinged>
    {
        public Task Handle(Pinged notification, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static long AllocatedBytesPerCall(Action action)
    {
        for (var index = 0; index < WarmupIterations; index++)
        {
            action();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < MeasuredIterations; index++)
        {
            action();
        }

        return (GC.GetAllocatedBytesForCurrentThread() - before) / MeasuredIterations;
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRequestHandler<Ping, int>, PingHandler>();
        services.AddSingleton<IValueTaskRequestHandler<PingValueTask, int>, PingValueTaskHandler>();
        services.AddSingleton<INotificationHandler<Pinged>, PingedHandler>();
        services.AddSimpleMediator(options => options.RequireScopedMediator = false);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Send_AfterTheFastPathIsEngaged_AllocatesNothing()
    {
        await using var provider = BuildProvider();
        var mediator = provider.GetRequiredService<IMediator>();
        var request = new Ping();

        // The first dispatch probes the container (handler, pre/post handlers, behaviors) and
        // engages the fast path; the measured calls must not allocate at all.
        await mediator.Send(request);

        Assert.Equal(0, AllocatedBytesPerCall(() => mediator.Send(request).GetAwaiter().GetResult()));
    }

    [Fact]
    public async Task SendValueTask_OnTheValueTaskFastPath_AllocatesNothing()
    {
        await using var provider = BuildProvider();
        var mediator = provider.GetRequiredService<IMediator>();
        var request = new PingValueTask();

        await mediator.SendValueTask(request);

        Assert.Equal(0, AllocatedBytesPerCall(() => mediator.SendValueTask(request).GetAwaiter().GetResult()));
    }

    [Fact]
    public async Task Publish_WithSynchronousHandlers_AllocatesNothing()
    {
        await using var provider = BuildProvider();
        var mediator = provider.GetRequiredService<IMediator>();
        var notification = new Pinged();

        await mediator.Publish(notification);

        Assert.Equal(0, AllocatedBytesPerCall(() => mediator.Publish(notification).GetAwaiter().GetResult()));
    }
}
