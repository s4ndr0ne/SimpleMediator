namespace SimpleMediator.Outbox;

/// <summary>Options for the hosted outbox dispatcher.</summary>
public sealed class OutboxOptions
{
    /// <summary>Maximum messages dispatched per polling cycle. Each is claimed immediately before
    /// dispatch. Defaults to 32.</summary>
    public int BatchSize { get; set; } = 32;

    /// <summary>Delay between polls when no messages are available or a poll fails. Defaults to 5 seconds.</summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Lease duration for claimed messages. Defaults to 1 minute.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Interval between lease renewals while a message is being dispatched. Defaults to 20 seconds.</summary>
    public TimeSpan LeaseRenewalInterval { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Delay before retrying a message whose publication failed. Defaults to 10 seconds.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Optional callback that computes the delay before retrying a failed message (for example,
    /// exponential backoff with jitter). When <see langword="null"/>, <see cref="RetryDelay"/> is used.
    /// </summary>
    public Func<OutboxLease, Exception, TimeSpan>? RetryDelayProvider { get; set; }

    /// <summary>
    /// When <see langword="true"/> (the default), <see cref="IOutboxPublisher.EnqueueAsync{TNotification}"/>
    /// pulses <see cref="IOutboxSignal"/> immediately after <see cref="IOutboxStore.EnqueueAsync"/> completes.
    /// Set to <see langword="false"/> when <c>EnqueueAsync</c> runs inside an uncommitted database transaction
    /// and pulse <see cref="IOutboxSignal"/> after committing the transaction instead.
    /// </summary>
    public bool PulseOnEnqueue { get; set; } = true;

    /// <summary>
    /// When <see langword="false"/> (the default), the worker claims one message immediately before dispatching it,
    /// up to <see cref="BatchSize"/> per cycle. When <see langword="true"/>, the worker claims up to <see cref="BatchSize"/>
    /// messages in a single store call per cycle to minimize database round-trips.
    /// </summary>
    public bool ClaimFullBatch { get; set; }

    /// <summary>
    /// Maximum number of claimed messages dispatched concurrently within a batch when <see cref="ClaimFullBatch"/>
    /// is enabled (or across concurrent claim slots). Defaults to 1 (sequential).
    /// </summary>
    public int MaxDegreeOfParallelism { get; set; } = 1;
}
