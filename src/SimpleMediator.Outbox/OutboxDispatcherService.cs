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
                    DateTimeOffset claimedAtUtc;
                    try
                    {
                        var scope = scopeFactory.CreateAsyncScope();
                        await using (scope.ConfigureAwait(false))
                        {
                            var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                            claimedAtUtc = _timeProvider.GetUtcNow();
                            messages = await store.ClaimBatchAsync(
                                _options.BatchSize,
                                claimedAtUtc,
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
                        shouldBackoff = !await DispatchBatchAsync(messages, claimedAtUtc, stoppingToken).ConfigureAwait(false);
                    }
                }
                else if (_options.MaxDegreeOfParallelism > 1 && _options.BatchSize > 1)
                {
                    var (anyDispatched, backoff) = await ClaimAndDispatchConcurrentlyAsync(stoppingToken).ConfigureAwait(false);
                    dispatchedAny = anyDispatched;
                    shouldBackoff = backoff;
                }
                else
                {
                    for (var dispatchedCount = 0; dispatchedCount < _options.BatchSize; dispatchedCount++)
                    {
                        IReadOnlyList<OutboxLease> messages;
                        DateTimeOffset claimedAtUtc;
                        try
                        {
                            var scope = scopeFactory.CreateAsyncScope();
                            await using (scope.ConfigureAwait(false))
                            {
                                var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                                claimedAtUtc = _timeProvider.GetUtcNow();
                                messages = await store.ClaimBatchAsync(
                                    1,
                                    claimedAtUtc,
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
                        if (!await DispatchBatchAsync(messages, claimedAtUtc, stoppingToken).ConfigureAwait(false))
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

    private async Task<(bool DispatchedAny, bool ShouldBackoff)> ClaimAndDispatchConcurrentlyAsync(CancellationToken stoppingToken)
    {
        var remainingBudget = _options.BatchSize;
        var dispatchedAny = 0;
        var shouldBackoff = 0;
        var stopClaiming = 0;
        var workerCount = Math.Min(_options.MaxDegreeOfParallelism, _options.BatchSize);
        var workers = new Task[workerCount];

        for (var w = 0; w < workerCount; w++)
        {
            workers[w] = RunClaimSlotAsync();
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return (Volatile.Read(ref dispatchedAny) != 0, Volatile.Read(ref shouldBackoff) != 0);

        async Task RunClaimSlotAsync()
        {
            while (Volatile.Read(ref stopClaiming) == 0 && Interlocked.Decrement(ref remainingBudget) >= 0)
            {
                IReadOnlyList<OutboxLease> messages;
                DateTimeOffset claimedAtUtc;
                try
                {
                    var scope = scopeFactory.CreateAsyncScope();
                    await using (scope.ConfigureAwait(false))
                    {
                        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                        claimedAtUtc = _timeProvider.GetUtcNow();
                        messages = await store.ClaimBatchAsync(
                            1,
                            claimedAtUtc,
                            _options.LeaseDuration,
                            stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    OutboxLog.ClaimBatchFailed(_logger, exception);
                    Volatile.Write(ref shouldBackoff, 1);
                    Volatile.Write(ref stopClaiming, 1);
                    return;
                }

                if (messages.Count == 0)
                {
                    Volatile.Write(ref stopClaiming, 1);
                    return;
                }

                Volatile.Write(ref dispatchedAny, 1);
                if (!await DispatchBatchAsync(messages, claimedAtUtc, stoppingToken).ConfigureAwait(false))
                {
                    Volatile.Write(ref shouldBackoff, 1);
                    Volatile.Write(ref stopClaiming, 1);
                    return;
                }
            }
        }
    }

    private async Task<bool> DispatchBatchAsync(
        IReadOnlyList<OutboxLease> messages,
        DateTimeOffset claimedAtUtc,
        CancellationToken stoppingToken)
    {
        if (messages.Count == 1)
        {
            stoppingToken.ThrowIfCancellationRequested();
            return await DispatchAsync(messages[0], claimedAtUtc, stoppingToken).ConfigureAwait(false);
        }

        // 0 = queued, 1 = dispatching, 2 = lease lost while queued
        var leaseStates = new int[messages.Count];
        var lastRenewedUtcTicks = new long[messages.Count];
        var initialTicks = claimedAtUtc.UtcTicks;
        for (var i = 0; i < messages.Count; i++)
        {
            lastRenewedUtcTicks[i] = initialTicks;
        }

        var leaseGates = Enumerable.Range(0, messages.Count)
            .Select(static _ => new SemaphoreSlim(1, 1))
            .ToArray();
        using var queueHeartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var queueHeartbeat = RenewQueuedLeasesAsync(messages, leaseStates, lastRenewedUtcTicks, leaseGates, queueHeartbeatStop.Token);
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
                    DateTimeOffset leaseLastRenewedAtUtc = claimedAtUtc;
                    try
                    {
                        if (Volatile.Read(ref leaseStates[i]) == 0)
                        {
                            Volatile.Write(ref leaseStates[i], 1);
                            leaseLastRenewedAtUtc = new DateTimeOffset(Volatile.Read(ref lastRenewedUtcTicks[i]), TimeSpan.Zero);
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

                    if (!await DispatchAsync(messages[i], leaseLastRenewedAtUtc, stoppingToken).ConfigureAwait(false))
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
                        DateTimeOffset leaseLastRenewedAtUtc = claimedAtUtc;
                        try
                        {
                            if (Volatile.Read(ref leaseStates[index]) == 0)
                            {
                                Volatile.Write(ref leaseStates[index], 1);
                                leaseLastRenewedAtUtc = new DateTimeOffset(Volatile.Read(ref lastRenewedUtcTicks[index]), TimeSpan.Zero);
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

                        if (!await DispatchAsync(messages[index], leaseLastRenewedAtUtc, ct).ConfigureAwait(false))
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
        long[] lastRenewedUtcTicks,
        SemaphoreSlim[] leaseGates,
        CancellationToken heartbeatToken)
    {
        while (true)
        {
            try
            {
                // Base the delay on each lease's last renewal time rather than "now + interval":
                // this accounts both for time already spent in ClaimBatchAsync before the queue
                // heartbeat starts and for renewal latency, keeping the renewal cadence from
                // stretching past the lease duration.
                DateTimeOffset? nextRenewalAtUtc = null;
                for (var i = 0; i < messages.Count; i++)
                {
                    if (Volatile.Read(ref leaseStates[i]) != 0)
                    {
                        continue;
                    }

                    var renewedAt = new DateTimeOffset(Volatile.Read(ref lastRenewedUtcTicks[i]), TimeSpan.Zero);
                    var candidate = renewedAt + _options.LeaseRenewalInterval;
                    if (nextRenewalAtUtc is null || candidate < nextRenewalAtUtc.Value)
                    {
                        nextRenewalAtUtc = candidate;
                    }
                }

                if (nextRenewalAtUtc is null)
                {
                    return;
                }

                var delay = nextRenewalAtUtc.Value - _timeProvider.GetUtcNow();
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _timeProvider, heartbeatToken).ConfigureAwait(false);
                }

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
                            var renewAtUtc = _timeProvider.GetUtcNow();
                            var renewed = await store.RenewLeaseAsync(
                                lease,
                                renewAtUtc,
                                _options.LeaseDuration,
                                heartbeatToken).ConfigureAwait(false);
                            if (renewed)
                            {
                                Volatile.Write(ref lastRenewedUtcTicks[i], renewAtUtc.UtcTicks);
                            }
                            else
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
                if (heartbeatToken.IsCancellationRequested)
                {
                    return;
                }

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

    private async Task<bool> DispatchAsync(
        OutboxLease lease,
        DateTimeOffset lastRenewedAtUtc,
        CancellationToken stoppingToken)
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
                await DispatchLeasedMessageAsync(lease, lastRenewedAtUtc, store, serializer, publisher, stoppingToken).ConfigureAwait(false);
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
        DateTimeOffset lastRenewedAtUtc,
        IOutboxStore store,
        IOutboxSerializer serializer,
        IPublisher publisher,
        CancellationToken stoppingToken)
    {
        Exception? dispatchFailure = null;
        var leaseLost = false;
        var canceledByLeaseLoss = false;

        // A single heartbeat covers deserialization, publication and finalization. Keeping it alive
        // through MarkProcessed/MarkFailed closes the window in which the lease could expire between
        // publish completion and finalization. When the lease is lost while a handler is running,
        // the dispatch token is canceled so the handler can observe it.
        using var dispatchCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
#pragma warning disable CA2025 // heartbeat is awaited in the finally block before the token sources are disposed.
        var heartbeat = RenewLeaseUntilStoppedAsync(lease, lastRenewedAtUtc, heartbeatStop.Token, dispatchCancellation);
#pragma warning restore CA2025

        try
        {
            try
            {
                // Do not even deserialize/publish after shutdown was requested; a canceled token
                // must not be handed to a handler that would then perform work during shutdown.
                stoppingToken.ThrowIfCancellationRequested();

                var dispatchable = serializer.Deserialize(lease.Message)
                    ?? throw new InvalidOperationException("The outbox serializer returned null.");

                stoppingToken.ThrowIfCancellationRequested();

                // A slow (or blocking) deserializer can outlive the lease. The heartbeat cancels
                // dispatchCancellation when the lease is lost, and completing with false also
                // reports that another worker may own the message. Do not publish in either case.
                if (heartbeat.IsCompleted)
                {
                    leaseLost = !await heartbeat.ConfigureAwait(false);
                    if (leaseLost)
                    {
                        return;
                    }
                }

                if (dispatchCancellation.Token.IsCancellationRequested)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    leaseLost = true;
                    return;
                }

                var publishTask = dispatchable.PublishAsync(publisher, dispatchCancellation.Token)
                    ?? throw new InvalidOperationException("The outbox dispatchable returned a null Task.");

                // Avoid Task.WhenAny when the notification handler completes synchronously (the
                // common case for in-process handlers).
                if (!publishTask.IsCompleted)
                {
                    if (await Task.WhenAny(publishTask, heartbeat).ConfigureAwait(false) == heartbeat
                        && !await heartbeat.ConfigureAwait(false))
                    {
                        leaseLost = true;
                        canceledByLeaseLoss = true;
                        await dispatchCancellation.CancelAsync().ConfigureAwait(false);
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
                if ((dispatchCancellation.IsCancellationRequested && !stoppingToken.IsCancellationRequested) ||
                    (heartbeat.IsCompleted && !await heartbeat.ConfigureAwait(false)))
                {
                    leaseLost = true;
                    canceledByLeaseLoss = true;
                }

                if (canceledByLeaseLoss && exception is OperationCanceledException)
                {
                    return;
                }

                dispatchFailure = exception;
            }

            if (dispatchFailure is null)
            {
                // Verify shutdown was not requested and we still own the lease before marking success.
                // The heartbeat remains active until this check, so a lost lease is visible here.
                if (stoppingToken.IsCancellationRequested ||
                    dispatchCancellation.Token.IsCancellationRequested ||
                    leaseLost ||
                    (heartbeat.IsCompleted && !await heartbeat.ConfigureAwait(false)))
                {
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

                return;
            }

            OutboxLog.DispatchFailed(_logger, dispatchFailure, lease.Message.Id);

            // Attempt to record the failure even when lease ownership was lost during a transient
            // renewal failure: MarkFailedAsync rejects a stale lease, but a lease that is still valid
            // must count the attempt and apply the retry delay instead of being silently re-queued.
            await ReleaseFailedLeaseAsync(store, lease, dispatchFailure).ConfigureAwait(false);
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }
    }

    private async Task<bool> RenewLeaseUntilStoppedAsync(
        OutboxLease lease,
        DateTimeOffset lastRenewedAtUtc,
        CancellationToken heartbeatToken,
        CancellationTokenSource? leaseLostCancellation = null)
    {
        var nextDelay = (_options.LeaseRenewalInterval - (_timeProvider.GetUtcNow() - lastRenewedAtUtc));
        while (true)
        {
            try
            {
                if (nextDelay > TimeSpan.Zero)
                {
                    await Task.Delay(nextDelay, _timeProvider, heartbeatToken).ConfigureAwait(false);
                }

                var renewAtUtc = _timeProvider.GetUtcNow();
                var scope = scopeFactory.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                    var renewed = await store.RenewLeaseAsync(
                        lease,
                        renewAtUtc,
                        _options.LeaseDuration,
                        heartbeatToken).ConfigureAwait(false);
                    if (renewed)
                    {
                        lastRenewedAtUtc = renewAtUtc;
                        // Schedule from the moment the renewal *started* and subtract the renewal
                        // latency; otherwise the effective cadence is interval + latency and can
                        // approach the lease duration.
                        nextDelay = _options.LeaseRenewalInterval - (_timeProvider.GetUtcNow() - lastRenewedAtUtc);
                        if (nextDelay < TimeSpan.Zero)
                        {
                            nextDelay = TimeSpan.Zero;
                        }

                        continue;
                    }
                }

                OutboxLog.LeaseLost(_logger, lease.Message.Id);
                if (leaseLostCancellation is not null)
                {
                    await leaseLostCancellation.CancelAsync().ConfigureAwait(false);
                }

                return false;
            }
            catch (OperationCanceledException) when (heartbeatToken.IsCancellationRequested)
            {
                return true;
            }
            catch (Exception exception)
            {
                // Database drivers (for example SqlClient or Npgsql) often surface token cancellation
                // of an in-flight command as a DbException rather than OperationCanceledException.
                // When our own cleanup cancelled heartbeatToken after publishTask completed, the lease
                // was not lost and MarkProcessedAsync must still run.
                if (heartbeatToken.IsCancellationRequested)
                {
                    return true;
                }

                OutboxLog.LeaseRenewalFailed(_logger, exception, lease.Message.Id);

                var remaining = (lastRenewedAtUtc + _options.LeaseDuration) - _timeProvider.GetUtcNow();
                if (remaining > TimeSpan.FromMilliseconds(50))
                {
                    var halfRemaining = TimeSpan.FromTicks(remaining.Ticks / 2);
                    nextDelay = halfRemaining < _options.LeaseRenewalInterval
                        ? halfRemaining
                        : _options.LeaseRenewalInterval;
                    continue;
                }

                if (leaseLostCancellation is not null)
                {
                    await leaseLostCancellation.CancelAsync().ConfigureAwait(false);
                }

                return false;
            }
        }
    }

    private async Task ReleaseFailedLeaseAsync(IOutboxStore store, OutboxLease lease, Exception exception)
    {
        TimeSpan delay;
        try
        {
            delay = _options.RetryDelayProvider is { } provider
                ? provider(lease, exception)
                : _options.RetryDelay;
        }
        catch (Exception delayProviderException)
        {
            OutboxLog.RetryDelayProviderFailed(_logger, delayProviderException, lease.Message.Id);
            delay = _options.RetryDelay;
        }

        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var retryAtUtc = DateTimeOffset.MaxValue - nowUtc <= delay
            ? DateTimeOffset.MaxValue
            : nowUtc.Add(delay);

        try
        {
            var released = await store.MarkFailedAsync(
                lease,
                retryAtUtc,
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
