using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SimpleMediator.Interfaces;

namespace SimpleMediator.Outbox;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1812", Justification = "Created by the package's hosted-service registration.")]
internal sealed class OutboxDispatcherService(
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxOptions> options,
    ILogger<OutboxDispatcherService>? logger = null,
    TimeProvider? timeProvider = null,
    IOutboxSignal? signal = null) : BackgroundService
{
    private readonly OutboxOptions _options = options.Value;
    private readonly ILogger<OutboxDispatcherService> _logger = logger ?? NullLogger<OutboxDispatcherService>.Instance;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly IOutboxSignal _signal = signal ?? new OutboxSignal();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var dispatchedAny = false;
                var shouldBackoff = false;

                if (_options.ClaimFullBatch)
                {
                    IReadOnlyList<OutboxLease> messages;
                    try
                    {
                        var scope = scopeFactory.CreateAsyncScope();
                        await using (scope.ConfigureAwait(false))
                        {
                            var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                            messages = await store.ClaimBatchAsync(
                                _options.BatchSize,
                                _timeProvider.GetUtcNow(),
                                _options.LeaseDuration,
                                stoppingToken).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        OutboxLog.ClaimBatchFailed(_logger, exception);
                        await DelayBackoffAsync(stoppingToken).ConfigureAwait(false);
                        continue;
                    }

                    if (messages.Count > 0)
                    {
                        dispatchedAny = true;
                        shouldBackoff = !await DispatchBatchAsync(messages, stoppingToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    for (var dispatchedCount = 0; dispatchedCount < _options.BatchSize; dispatchedCount++)
                    {
                        IReadOnlyList<OutboxLease> messages;
                        try
                        {
                            var scope = scopeFactory.CreateAsyncScope();
                            await using (scope.ConfigureAwait(false))
                            {
                                var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                                messages = await store.ClaimBatchAsync(
                                    1,
                                    _timeProvider.GetUtcNow(),
                                    _options.LeaseDuration,
                                    stoppingToken).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception exception)
                        {
                            OutboxLog.ClaimBatchFailed(_logger, exception);
                            shouldBackoff = true;
                            break;
                        }

                        if (messages.Count == 0)
                        {
                            break;
                        }

                        dispatchedAny = true;
                        if (!await DispatchBatchAsync(messages, stoppingToken).ConfigureAwait(false))
                        {
                            shouldBackoff = true;
                            break;
                        }
                    }
                }

                if (shouldBackoff)
                {
                    await DelayBackoffAsync(stoppingToken).ConfigureAwait(false);
                    continue;
                }

                if (!dispatchedAny)
                {
                    await DelayOrWaitSignalAsync(stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
    }

    private async Task<bool> DispatchBatchAsync(IReadOnlyList<OutboxLease> messages, CancellationToken stoppingToken)
    {
        if (messages.Count == 1)
        {
            stoppingToken.ThrowIfCancellationRequested();
            return await DispatchAsync(messages[0], stoppingToken).ConfigureAwait(false);
        }

        // 0 = queued, 1 = dispatching, 2 = lease lost while queued
        var leaseStates = new int[messages.Count];
        var leaseGates = Enumerable.Range(0, messages.Count)
            .Select(static _ => new SemaphoreSlim(1, 1))
            .ToArray();
        using var queueHeartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var queueHeartbeat = RenewQueuedLeasesAsync(messages, leaseStates, leaseGates, queueHeartbeatStop.Token);
        var setupFailed = 0;

        try
        {
            var parallelism = _options.MaxDegreeOfParallelism;
            if (parallelism <= 1)
            {
                for (var i = 0; i < messages.Count; i++)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    await leaseGates[i].WaitAsync(stoppingToken).ConfigureAwait(false);
                    var shouldDispatch = false;
                    try
                    {
                        if (Volatile.Read(ref leaseStates[i]) == 0)
                        {
                            Volatile.Write(ref leaseStates[i], 1);
                            shouldDispatch = true;
                        }
                    }
                    finally
                    {
                        leaseGates[i].Release();
                    }

                    if (!shouldDispatch)
                    {
                        continue;
                    }

                    if (!await DispatchAsync(messages[i], stoppingToken).ConfigureAwait(false))
                    {
                        Volatile.Write(ref setupFailed, 1);
                    }
                }
            }
            else
            {
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = stoppingToken,
                };

                await Parallel.ForEachAsync(
                    Enumerable.Range(0, messages.Count),
                    parallelOptions,
                    async (index, ct) =>
                    {
                        await leaseGates[index].WaitAsync(ct).ConfigureAwait(false);
                        var shouldDispatch = false;
                        try
                        {
                            if (Volatile.Read(ref leaseStates[index]) == 0)
                            {
                                Volatile.Write(ref leaseStates[index], 1);
                                shouldDispatch = true;
                            }
                        }
                        finally
                        {
                            leaseGates[index].Release();
                        }

                        if (!shouldDispatch)
                        {
                            return;
                        }

                        if (!await DispatchAsync(messages[index], ct).ConfigureAwait(false))
                        {
                            Volatile.Write(ref setupFailed, 1);
                        }
                    }).ConfigureAwait(false);
            }
        }
        finally
        {
            await queueHeartbeatStop.CancelAsync().ConfigureAwait(false);
            try
            {
                await queueHeartbeat.ConfigureAwait(false);
            }
            finally
            {
                foreach (var leaseGate in leaseGates)
                {
                    leaseGate.Dispose();
                }
            }
        }

        return Volatile.Read(ref setupFailed) == 0;
    }

    private async Task RenewQueuedLeasesAsync(
        IReadOnlyList<OutboxLease> messages,
        int[] leaseStates,
        SemaphoreSlim[] leaseGates,
        CancellationToken heartbeatToken)
    {
        while (true)
        {
            try
            {
                await Task.Delay(_options.LeaseRenewalInterval, _timeProvider, heartbeatToken).ConfigureAwait(false);

                var hasQueued = false;
                for (var i = 0; i < messages.Count; i++)
                {
                    if (Volatile.Read(ref leaseStates[i]) == 0)
                    {
                        hasQueued = true;
                        break;
                    }
                }

                if (!hasQueued)
                {
                    return;
                }

                var scope = scopeFactory.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                    for (var i = 0; i < messages.Count; i++)
                    {
                        await leaseGates[i].WaitAsync(heartbeatToken).ConfigureAwait(false);
                        try
                        {
                            if (Volatile.Read(ref leaseStates[i]) != 0)
                            {
                                continue;
                            }

                            var lease = messages[i];
                            var renewed = await store.RenewLeaseAsync(
                                lease,
                                _timeProvider.GetUtcNow(),
                                _options.LeaseDuration,
                                heartbeatToken).ConfigureAwait(false);
                            if (!renewed)
                            {
                                Volatile.Write(ref leaseStates[i], 2);
                                OutboxLog.LeaseLost(_logger, lease.Message.Id);
                            }
                        }
                        finally
                        {
                            leaseGates[i].Release();
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (heartbeatToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                for (var i = 0; i < messages.Count; i++)
                {
                    await leaseGates[i].WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        if (Volatile.Read(ref leaseStates[i]) == 0)
                        {
                            Volatile.Write(ref leaseStates[i], 2);
                            OutboxLog.LeaseRenewalFailed(_logger, exception, messages[i].Message.Id);
                        }
                    }
                    finally
                    {
                        leaseGates[i].Release();
                    }
                }

                return;
            }
        }
    }

    private Task<bool> DelayOrWaitSignalAsync(CancellationToken stoppingToken)
        => _signal.WaitAsync(_options.PollingInterval, _timeProvider, stoppingToken);

    private Task DelayBackoffAsync(CancellationToken stoppingToken)
        => Task.Delay(_options.PollingInterval, _timeProvider, stoppingToken);

    private async Task<bool> DispatchAsync(OutboxLease lease, CancellationToken stoppingToken)
    {
        IOutboxStore? store = null;
        var dispatched = false;
        try
        {
            var scope = scopeFactory.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var services = scope.ServiceProvider;
                IOutboxSerializer? serializer = null;
                IPublisher? publisher = null;
                try
                {
                    store = services.GetRequiredService<IOutboxStore>();
                    serializer = services.GetRequiredService<IOutboxSerializer>();
                    publisher = services.GetRequiredService<IPublisher>();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    OutboxLog.DispatchSetupFailed(_logger, exception, lease.Message.Id);
                    if (store is null)
                    {
                        return false;
                    }

                    await ReleaseFailedLeaseAsync(store, lease, exception).ConfigureAwait(false);
                    return true;
                }

                dispatched = true;
                await DispatchLeasedMessageAsync(lease, store, serializer, publisher, stoppingToken).ConfigureAwait(false);
                return true;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (dispatched)
            {
                OutboxLog.DispatchFailed(_logger, exception, lease.Message.Id);
                return true;
            }

            OutboxLog.DispatchSetupFailed(_logger, exception, lease.Message.Id);
            return false;
        }
    }

    private async Task DispatchLeasedMessageAsync(
        OutboxLease lease,
        IOutboxStore store,
        IOutboxSerializer serializer,
        IPublisher publisher,
        CancellationToken stoppingToken)
    {
        var ownsLease = true;
        Exception? dispatchFailure = null;

        try
        {
            var dispatchable = serializer.Deserialize(lease.Message)
                ?? throw new InvalidOperationException("The outbox serializer returned null.");

            using var dispatchCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var publishTask = dispatchable.PublishAsync(publisher, dispatchCancellation.Token);

            // Avoid allocating a second linked CancellationTokenSource, the heartbeat timer, and
            // Task.WhenAny when the notification handler completes synchronously (the common case
            // for in-process handlers).
            if (!publishTask.IsCompleted)
            {
                using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var heartbeat = RenewLeaseUntilStoppedAsync(lease, heartbeatStop.Token);
                try
                {
                    if (await Task.WhenAny(publishTask, heartbeat).ConfigureAwait(false) == heartbeat
                        && !await heartbeat.ConfigureAwait(false))
                    {
                        await dispatchCancellation.CancelAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await heartbeatStop.CancelAsync().ConfigureAwait(false);
                    ownsLease = await heartbeat.ConfigureAwait(false);
                }
            }

            await publishTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            dispatchFailure = exception;
        }

        if (!ownsLease)
        {
            return;
        }

        if (dispatchFailure is not null)
        {
            OutboxLog.DispatchFailed(_logger, dispatchFailure, lease.Message.Id);
            await ReleaseFailedLeaseAsync(store, lease, dispatchFailure).ConfigureAwait(false);
            return;
        }

        try
        {
            if (!await store.MarkProcessedAsync(lease, _timeProvider.GetUtcNow(), CancellationToken.None).ConfigureAwait(false))
            {
                OutboxLog.LeaseLost(_logger, lease.Message.Id);
            }
        }
        catch (Exception exception)
        {
            OutboxLog.MarkProcessedFailed(_logger, exception, lease.Message.Id);
            await ReleaseFailedLeaseAsync(store, lease, exception).ConfigureAwait(false);
        }
    }

    private async Task<bool> RenewLeaseUntilStoppedAsync(
        OutboxLease lease,
        CancellationToken heartbeatToken)
    {
        while (true)
        {
            try
            {
                await Task.Delay(_options.LeaseRenewalInterval, _timeProvider, heartbeatToken).ConfigureAwait(false);
                var scope = scopeFactory.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                    var renewed = await store.RenewLeaseAsync(
                        lease,
                        _timeProvider.GetUtcNow(),
                        _options.LeaseDuration,
                        heartbeatToken).ConfigureAwait(false);
                    if (renewed)
                    {
                        continue;
                    }
                }

                OutboxLog.LeaseLost(_logger, lease.Message.Id);
                return false;
            }
            catch (OperationCanceledException) when (heartbeatToken.IsCancellationRequested)
            {
                return true;
            }
            catch (Exception exception)
            {
                OutboxLog.LeaseRenewalFailed(_logger, exception, lease.Message.Id);
                return false;
            }
        }
    }

    private async Task ReleaseFailedLeaseAsync(IOutboxStore store, OutboxLease lease, Exception exception)
    {
        try
        {
            var released = await store.MarkFailedAsync(
                lease,
                _timeProvider.GetUtcNow().Add(_options.RetryDelay),
                exception.ToString(),
                CancellationToken.None).ConfigureAwait(false);
            if (!released)
            {
                OutboxLog.LeaseLost(_logger, lease.Message.Id);
            }
        }
        catch (Exception markFailedException)
        {
            OutboxLog.MarkFailedFailed(_logger, markFailedException, lease.Message.Id);
        }
    }
}
